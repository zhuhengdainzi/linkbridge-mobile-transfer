package com.linkbridge.linkbridge

import android.content.Intent
import android.content.ClipData
import android.net.Uri
import android.os.Bundle
import android.provider.OpenableColumns
import android.webkit.MimeTypeMap
import androidx.core.content.FileProvider
import io.flutter.embedding.android.FlutterActivity
import io.flutter.embedding.engine.FlutterEngine
import io.flutter.plugin.common.MethodChannel
import java.io.File
import java.util.UUID

class AttachmentFileProvider : FileProvider()

class MainActivity : FlutterActivity() {
    private var channel: MethodChannel? = null
    private val queued = mutableListOf<Map<String,String>>()
    private val maxBytes = 512L * 1024 * 1024
    override fun configureFlutterEngine(flutterEngine: FlutterEngine) {
        super.configureFlutterEngine(flutterEngine)
        channel=MethodChannel(flutterEngine.dartExecutor.binaryMessenger,"linkbridge/share")
        channel?.setMethodCallHandler { call,result ->
            if(call.method=="take"){val paths=queued.toList();queued.clear();result.success(paths)}
            else if(call.method=="shareText"){
                val text=call.argument<String>("text")
                try {
                    if(text.isNullOrEmpty())result.success(false)
                    else{
                        val send=Intent(Intent.ACTION_SEND).setType("text/plain").putExtra(Intent.EXTRA_TEXT,text)
                        startActivity(Intent.createChooser(send,"转发到其他应用"))
                        result.success(true)
                    }
                }catch(_:Exception){result.success(false)}
            }
            else if(call.method=="open" || call.method=="shareFile"){
                val share=call.method=="shareFile"
                val path=call.argument<String>("path")
                if(path==null) result.success(false) else Thread {
                    var opened:Intent?=null
                    try{
                        val source=File(path).canonicalFile
                        val root=File(getDir("flutter",MODE_PRIVATE),"LinkBridge").canonicalPath+File.separator
                        if(source.path.startsWith(root)&&source.isFile&&source.length()<=maxBytes){
                            val base=File(cacheDir,"LinkBridge/open")
                            base.listFiles()?.filter { it.isDirectory && System.currentTimeMillis()-it.lastModified()>7L*24*60*60*1000 }?.forEach { it.deleteRecursively() }
                            val folder=File(base,UUID.randomUUID().toString());folder.mkdirs()
                            val copy=try { source.copyTo(File(folder,source.name)) } catch(e:Exception) { folder.deleteRecursively();throw e }
                            val uri=FileProvider.getUriForFile(this,packageName+".attachment",copy)
                            val mime=MimeTypeMap.getSingleton().getMimeTypeFromExtension(copy.extension.lowercase())?:"*/*"
                            opened=if(share) {
                                val send=Intent(Intent.ACTION_SEND).setType(mime)
                                    .putExtra(Intent.EXTRA_STREAM,uri)
                                    .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                                send.clipData=ClipData.newUri(contentResolver,copy.name,uri)
                                Intent.createChooser(send,"转发到其他应用")
                            } else Intent(Intent.ACTION_VIEW).setDataAndType(uri,mime).addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
                        }
                    }catch(_:Exception){}
                    runOnUiThread {
                        try { val action=opened;if(action!=null){startActivity(action);result.success(true)} else result.success(false) }
                        catch(_:Exception){result.success(false)}
                    }
                }.start()
            } else result.notImplemented()
        }
    }
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if(savedInstanceState==null) importIntent(intent)
    }
    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        importIntent(intent)
    }
    @Suppress("DEPRECATION")
    private fun importIntent(intent:Intent?) {
        if(intent==null || (intent.action!=Intent.ACTION_SEND && intent.action!=Intent.ACTION_SEND_MULTIPLE))return
        val uris=linkedSetOf<Uri>()
        if(intent.action==Intent.ACTION_SEND)intent.getParcelableExtra<Uri>(Intent.EXTRA_STREAM)?.let{uris.add(it)}
        else intent.getParcelableArrayListExtra<Uri>(Intent.EXTRA_STREAM)?.let{uris.addAll(it)}
        val clip=intent.clipData
        if(clip!=null) for(i in 0 until clip.itemCount) clip.getItemAt(i).uri?.let{uris.add(it)}
        if(uris.isEmpty())return
        Thread {
            val output=mutableListOf<Map<String,String>>()
            var total=0L
            for(uri in uris.take(20)){
                if(uri.scheme!="content")continue
                var dir:File?=null
                try {
                    var name="shared-file"
                    contentResolver.query(uri,arrayOf(OpenableColumns.DISPLAY_NAME),null,null,null)?.use {c ->
                        if(c.moveToFirst())name=c.getString(0)?:name
                    }
                    name=name.replace(Regex("[\\\\/:*?\"<>|\\p{Cntrl}]"),"_").trim().take(200)
                    if(name.isBlank()||name=="."||name=="..")name="shared-file"
                    val folder=File(cacheDir,"LinkBridge/imports/"+UUID.randomUUID());folder.mkdirs();dir=folder
                    val target=File(folder,name)
                    val stream=contentResolver.openInputStream(uri)?:throw IllegalArgumentException("no stream")
                    stream.use { input -> target.outputStream().use { out ->
                        val buf=ByteArray(65536);var count: Int
                        while(input.read(buf).also{count=it}!=-1){
                            total+=count
                            if(total>maxBytes)throw IllegalArgumentException("shared batch exceeds 512 MB")
                            out.write(buf,0,count)
                        }
                    }}
                    output.add(mapOf("path" to target.absolutePath,"name" to name))
                } catch(_:Exception){dir?.deleteRecursively()}
            }
            runOnUiThread {
                queued.addAll(output)
                if(output.size < uris.size)queued.add(mapOf("error" to "部分文件未能导入（不支持的文件或超过 512 MB）。"))
                channel?.invokeMethod("ready",null)
            }
        }.start()
    }
}
