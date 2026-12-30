import 'dart:async';
import 'dart:io';
import 'dart:convert';
import 'dart:typed_data';
import 'services/chat_extras.dart';
import 'services/location_card.dart';
import 'widgets/location_viewer.dart';
import 'services/device_directory.dart';
import 'services/phone_identity.dart';
import 'services/session_history.dart';
import 'services/offline_mailbox.dart';
import 'package:crypto/crypto.dart';
import 'services/local_attachment_store.dart';
import 'services/share_inbox.dart';
import 'services/transfer_progress.dart';
import 'services/media_preview.dart';
import 'widgets/chat_message.dart';
import 'widgets/attachment_panel.dart';
import 'widgets/media_viewer.dart';
import 'services/voice_playback.dart';
import 'widgets/input_dialogs.dart';
import 'widgets/connection_notice.dart';
import 'widgets/latest_message_list.dart';
import 'widgets/voice_record_dialog.dart';
import 'services/attachment_picker.dart';
import 'package:flutter/material.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'services/link_service.dart';
import 'services/pairing.dart';
import 'services/connection_router.dart';
import 'services/relay_tunnel.dart';
import 'services/relay_settings.dart';
import 'services/refresh_failure_budget.dart';
import 'services/peer_connection_status.dart';
import 'scan_page.dart';
import 'services/transfer_actions.dart';
import 'services/update_service.dart';
import 'services/update_download_service.dart';
import 'package:url_launcher/url_launcher.dart';

typedef PeerConnector = Future<ConnectedPeer> Function(Pairing pairing,
    {List<Uri>? relayOrigins,String? phoneCredential});

void main() => runApp(const LinkBridgeApp());

class LinkBridgeApp extends StatelessWidget {
  const LinkBridgeApp({super.key, this.autoCheckUpdates = true, this.autoConnect = true, this.directory,this.connector=ConnectionRouter.connect});
  final bool autoConnect;
  final DeviceDirectory? directory;
  final PeerConnector connector;
  final bool autoCheckUpdates;
  @override
  Widget build(BuildContext context) => MaterialApp(
        debugShowCheckedModeBanner: false,
        title: 'LinkBridge',
        theme: ThemeData(colorScheme: ColorScheme.fromSeed(seedColor: const Color(0xFF2766D2)), useMaterial3: true, scaffoldBackgroundColor: const Color(0xFFEEF3F9), inputDecorationTheme: const InputDecorationTheme(filled: true, fillColor: Color(0xFFF4F7FB), border: OutlineInputBorder(borderSide: BorderSide.none, borderRadius: BorderRadius.all(Radius.circular(14))))),
        home: TransferPage(autoCheckUpdates: autoCheckUpdates, autoConnect:autoConnect, directory:directory,connector:connector),
      );
}

/// Root device directory and chat router. Each remembered peer owns its own
/// mounted chat/session so switching screens never redirects a running transfer.
class TransferPage extends StatefulWidget {
  const TransferPage({super.key,this.autoCheckUpdates=true,this.autoConnect=true,this.directory,this.connector=ConnectionRouter.connect});
  final bool autoCheckUpdates,autoConnect;
  final DeviceDirectory? directory;
  final PeerConnector connector;
  @override State<TransferPage> createState()=>_TransferPageState();
}
class _PeerSummary {
  final String status,detail;
  final bool online,busy;
  final bool checking;
  final DateTime? last;
  final List<GroupInfo> groups;
  const _PeerSummary(this.status,this.detail,this.online,this.busy,this.last,[this.groups=const [],this.checking=false]);
}
class _TransferPageState extends State<TransferPage> with WidgetsBindingObserver {
  late final DeviceDirectory _directory;
  List<SavedComputer> _peers=[];
  final Map<String,_PeerSummary> _summaries={};
  final _connectionNotice=ConnectionNotice();
  final Map<String,GlobalKey<_DeviceChatPageState>> _chatKeys={};
  String? _selected;
  bool _loading=true,_checkingUpdate=false;
  RelaySettings _relaySettings=const RelaySettings();
  UpdateInfo? _availableUpdate;
  double? _updateProgress;
  final List<OutgoingAttachment> _shared=[];
  bool _choosingShare=false,_readingShared=false,_readShareAgain=false;
  bool _sharePromptPending=false,_sharePromptScheduled=false;

  @override void initState(){
    super.initState();
    _directory=widget.directory??DeviceDirectory();
    WidgetsBinding.instance.addObserver(this);
    ShareInbox.channel.setMethodCallHandler((call)async{if(call.method=='ready')await _readShared();});
    _restoreDirectory().then((_)=>_readShared());
    if(widget.autoCheckUpdates)WidgetsBinding.instance.addPostFrameCallback((_) {if(mounted)_checkUpdate(false);});
  }
  @override void didChangeAppLifecycleState(AppLifecycleState state){
    if(state==AppLifecycleState.resumed)unawaited(_readShared());
    else _connectionNotice.clear();
  }
  @override void dispose(){
    WidgetsBinding.instance.removeObserver(this);
    ShareInbox.channel.setMethodCallHandler(null);
    _connectionNotice.clear();
    super.dispose();
  }
  void _scheduleSharePrompt(){
    if(!mounted||_loading||_choosingShare||_sharePromptScheduled||
        !_sharePromptPending||_shared.isEmpty||_peers.isEmpty)return;
    _sharePromptScheduled=true;
    WidgetsBinding.instance.addPostFrameCallback((_){
      _sharePromptScheduled=false;
      if(mounted)unawaited(_chooseShare());
    });
    WidgetsBinding.instance.ensureVisualUpdate();
  }
  Future<void> _readShared() async {
    if(_readingShared){_readShareAgain=true;return;}
    _readingShared=true;
    try{
      do{
        _readShareAgain=false;
        final inbox=ShareInbox();
        final added=await inbox.take();
        if(!mounted)return;
        if(inbox.warning!=null)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(inbox.warning!)));
        if(added.isNotEmpty){
          // Native callbacks may arrive before the remembered computers have loaded.
          // Keep the request pending until the directory is ready.
          setState((){_shared.addAll(added);if(!_choosingShare)_selected=null;_sharePromptPending=true;});
        }
      }while(_readShareAgain&&mounted);
    }catch(_){
      if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('无法读取分享文件，请重新分享。')));
    }finally{
      _readingShared=false;
      _scheduleSharePrompt();
    }
  }
  Future<void> _chooseShare() async {
    if(_choosingShare||_loading||_shared.isEmpty||_peers.isEmpty)return;
    _choosingShare=true;_sharePromptPending=false;
    final batch=List<OutgoingAttachment>.of(_shared);
    try {
      final peer=await showDialog<SavedComputer>(context:context,builder:(ctx)=>SimpleDialog(
        title:Text('分享 ${batch.length} 个文件到电脑'),
        children:[for(final pc in _peers)SimpleDialogOption(onPressed:()=>Navigator.pop(ctx,pc),child:ListTile(leading:const Icon(Icons.computer),title:Text(pc.displayName),subtitle:const Text('选择后发送'))),
          SimpleDialogOption(onPressed:()=>Navigator.pop(ctx),child:const Text('稍后发送'))]));
      if(peer==null||!mounted)return;
      _open(peer.id);
      await WidgetsBinding.instance.endOfFrame;
      final chat=_chatKeys[peer.id]?.currentState;
      var accepted=0;
      if(chat!=null&&mounted&&chat._shareBusy){
        ScaffoldMessenger.of(context).showSnackBar(const SnackBar(
          content:Text('正在等待电脑连接或同步完成，分享文件将自动开始发送。')));
      }
      if(chat!=null&&mounted&&await chat._waitForImportedSlot()){
        if(chat._groupId!=null)await chat._selectConversation(null);
        if(mounted&&chat._groupId==null&&_selected==peer.id){
          await chat._sendImported(batch,(attachment){
            accepted++;
            if(mounted)setState(()=>_shared.remove(attachment));
          });
        }
      }
      if(mounted&&accepted<batch.length){
        // Failed-to-start transfers remain in the inbox. Do not silently leave
        // the user in an empty chat with the only retry control hidden.
        if(accepted==0&&_selected==peer.id)_back();
        ScaffoldMessenger.of(context).showSnackBar(SnackBar(
          content:Text('仍有 ${batch.length-accepted} 个分享文件未进入发送队列，已保留，可从电脑列表重试。')));
      }
    }finally{
      _choosingShare=false;
      _scheduleSharePrompt();
    }
  }
  Future<void> _restoreDirectory() async {
    try {
      try{_relaySettings=await RelaySettings.load(_directory.storage);}catch(_){
        if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('中转设置无法读取，暂用默认免费中转。')));
      }
      final records=await _directory.load();if(mounted)setState(()=>_peers=records);
    }
    catch(_){if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('无法读取已配对电脑，请重新扫码。')));}
    finally{if(mounted){setState(()=>_loading=false);_scheduleSharePrompt();}}
  }
  Future<void> _save() async{
    try{await _directory.save(List.of(_peers));}catch(_){if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('设备列表未能保存，请稍后重试。')));}
  }
  void _peerNotice(String id,String notice){
    if(!mounted||(_selected!=null&&_selected!=id)||ModalRoute.of(context)?.isCurrent!=true)return;
    final matches=_peers.where((p)=>p.id==id);
    if(matches.isEmpty)return;
    _connectionNotice.show(context,_selected==null?'${matches.first.displayName}：$notice':notice);
  }
  void _summary(String id,_PeerSummary summary){
    if(!mounted||!_peers.any((p)=>p.id==id))return;
    setState(()=>_summaries[id]=summary);
  }
  void _peerUpdated(String id,Pairing pairing,String name){
    if(!mounted)return;
    final index=_peers.indexWhere((p)=>p.id==id);
    if(index<0||pairing.pin!=id)return;
    final old=_peers[index];
    // Ignore a stale connection completion after credentials were replaced.
    if(old.pairing.key!=pairing.key)return;
    if(old.pairing.encoded==pairing.encoded&&old.name==name)return;
    setState(()=>_peers[index]=old.updated(pairing,name));unawaited(_save());
  }
  void _open(String id){_connectionNotice.clear();FocusManager.instance.primaryFocus?.unfocus();setState(()=>_selected=id);}
  Future<void> _openChat(String id,String? group) async {
    _open(id);
    await WidgetsBinding.instance.endOfFrame;
    final chat=_chatKeys[id]?.currentState;
    if(chat!=null&&mounted)await chat._selectConversation(group);
  }
  void _back(){_connectionNotice.clear();FocusManager.instance.primaryFocus?.unfocus();setState(()=>_selected=null);}
  Future<void> _add(String raw) async{
    try{
      final pairing=Pairing.parse(raw);
      if(!mounted)return;
      final index=_peers.indexWhere((p)=>p.id==pairing.pin);
      if(index>=0&&_summaries[pairing.pin]?.busy==true){
        _open(pairing.pin);return;
      }
      setState((){
        if(index>=0){
          final old=_peers[index];
          _peers[index]=old.updated(pairing,old.name);
          if(old.pairing.key!=pairing.key){
            _summaries.remove(pairing.pin);_chatKeys.remove(pairing.pin);
          }
        } else { _peers.add(SavedComputer(pairing,'电脑 ${pairing.uri.host}')); }
        _selected=pairing.pin;
      });
      await _save();
      if(mounted){_chatKeys[pairing.pin]?.currentState?._usePairing(pairing);_scheduleSharePrompt();}
    }catch(e){if(mounted)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text('配对失败：$e')));}
  }
  Future<void> _scan() async {
    final value=await Navigator.of(context).push<String>(MaterialPageRoute(builder:(_)=>const ScanPage()));
    if(value!=null&&mounted)await _add(value);
  }
  Future<void> _pair() async {
    final value=await showDialog<String>(context:context,builder:(_)=>const TextInputDialog(
      title:'手动配对电脑',confirmLabel:'连接',description:'请粘贴电脑端复制的完整配对链接。',
      fieldLabel:'配对链接',maxLines:4));
    if(value!=null&&mounted)await _add(value);
  }
  Future<void> _manage(SavedComputer peer) async{
    final action=await showModalBottomSheet<String>(context:context,builder:(ctx)=>SafeArea(child:Column(mainAxisSize:MainAxisSize.min,children:[
      ListTile(leading:const Icon(Icons.edit_outlined),title:const Text('修改电脑备注'),onTap:()=>Navigator.pop(ctx,'rename')),
      ListTile(leading:const Icon(Icons.link_off),title:const Text('取消配对'),onTap:()=>Navigator.pop(ctx,'forget')),
    ])));
    if(!mounted)return;
    if(action=='rename'){
      final reply=await showDialog<String>(context:context,builder:(_)=>TextInputDialog(
        title:'电脑备注',confirmLabel:'保存',initial:peer.alias??peer.name,maxLength:40,trim:true));
      if(reply!=null&&mounted){
        final i=_peers.indexWhere((p)=>p.id==peer.id);if(i<0)return;
        setState(()=>_peers[i]=SavedComputer(_peers[i].pairing,_peers[i].name,alias:reply));
        await _save();
      }
    }else if(action=='forget'){
      if(_summaries[peer.id]?.busy==true){ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('文件传输中，请完成后取消配对。')));return;}
      final ok=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(title:Text('取消配对 ${peer.displayName}？'),content:const Text('该电脑将从列表移除；电脑上的文件和历史不会删除。'),actions:[
        TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('取消')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('取消配对'))]));
      if(ok==true&&mounted&&_summaries[peer.id]?.busy!=true){
        _connectionNotice.clear();
        setState((){_peers.removeWhere((p)=>p.id==peer.id);_summaries.remove(peer.id);_chatKeys.remove(peer.id);if(_selected==peer.id)_selected=null;});
        await _save();
      }
    }
  }
  bool _configuringRelay=false;
  Future<void> _configureRelay() async {
    if(_configuringRelay)return;
    _configuringRelay=true;
    try{
      final updated=await showDialog<RelaySettings>(context:context,builder:(_)=>RelaySettingsDialog(initial:_relaySettings));
      if(updated==null||!mounted||updated==_relaySettings)return;
      await updated.save(_directory.storage);
      if(!mounted)return;
      setState(()=>_relaySettings=updated);
      await WidgetsBinding.instance.endOfFrame;
      if(mounted)_refreshAll();
    }catch(_){
      if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('中转设置保存失败，已保留原设置')));
    }finally{_configuringRelay=false;}
  }
  void _refreshAll(){for(final key in _chatKeys.values){unawaited(key.currentState?._refresh(forceHealth:true)??Future.value());}}
  List<SavedComputer> get _orderedPeers => List<SavedComputer>.of(_peers)..sort((a,b)=>(_summaries[b.id]?.last??DateTime.fromMillisecondsSinceEpoch(0)).compareTo(_summaries[a.id]?.last??DateTime.fromMillisecondsSinceEpoch(0)));
  Widget _directoryPage()=>Scaffold(
    appBar:AppBar(backgroundColor:const Color(0xFF173B68),foregroundColor:Colors.white,
      title:Row(children:[ClipRRect(borderRadius:BorderRadius.circular(7),child:Image.asset('assets/linkbridge.png',width:30,height:30)),const SizedBox(width:10),const Text('LinkBridge',style:TextStyle(fontWeight:FontWeight.bold))]),actions:[
        IconButton(onPressed:_about,icon:const Icon(Icons.info_outline),tooltip:'关于 LinkBridge'),
        IconButton(onPressed:_loading?null:_scan,icon:const Icon(Icons.qr_code_scanner),tooltip:'扫码连接'),
        IconButton(onPressed:_refreshAll,icon:const Icon(Icons.refresh),tooltip:'刷新设备'),
        IconButton(onPressed:_checkingUpdate?null:()=>_checkUpdate(true),icon:Icon(_availableUpdate==null?Icons.system_update_alt:Icons.new_releases),tooltip:'检查更新'),
      ]),
    body:SafeArea(child:Column(children:[
      Container(color:Colors.white,padding:const EdgeInsets.fromLTRB(18,16,18,12),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
        const Text('我的电脑',style:TextStyle(fontSize:23,fontWeight:FontWeight.w700)),
        const SizedBox(height:5),Text('${_peers.length} 台已配对 · 局域网优先 · 异地自动连接',style:const TextStyle(color:Color(0xFF64748B),fontSize:12)),
        TextButton.icon(onPressed:_loading?null:_configureRelay,icon:const Icon(Icons.cloud_outlined),label:Text('异地服务器：${_relaySettings.label}')),
        const SizedBox(height:4),Row(children:[
          Expanded(child:FilledButton.icon(onPressed:_loading?null:_scan,icon:const Icon(Icons.add),label:const Text('扫码添加电脑'))),
          const SizedBox(width:10),OutlinedButton(onPressed:_loading?null:_pair,child:const Text('手动配对')),
        ]),
      ])),
      if(_shared.isNotEmpty)ListTile(leading:const Icon(Icons.share,color:Color(0xFF2766D2)),title:Text('待发送分享文件（${_shared.length}）'),subtitle:Text(_peers.isEmpty?'请先添加电脑':'选择电脑直接发送'),onTap:_peers.isEmpty?null:_chooseShare,trailing:IconButton(tooltip:'取消分享',icon:const Icon(Icons.close),onPressed:()=>setState((){_shared.clear();_sharePromptPending=false;}))),
      if(_updateProgress!=null)Padding(padding:const EdgeInsets.all(12),child:Column(children:[Text('正在下载新版 ${(_updateProgress!*100).toStringAsFixed(0)}%'),LinearProgressIndicator(value:_updateProgress)])),
      if(_availableUpdate!=null&&_updateProgress==null)TextButton.icon(onPressed:()=>_checkUpdate(true),icon:const Icon(Icons.system_update_alt),label:Text('发现新版 ${_availableUpdate!.version}')),
      Expanded(child:_loading?const Center(child:CircularProgressIndicator()):_peers.isEmpty?const Center(child:Column(mainAxisSize:MainAxisSize.min,children:[
        Icon(Icons.devices_outlined,size:58,color:Color(0xFF90A4BA)),SizedBox(height:16),Text('还没有配对电脑',style:TextStyle(fontSize:18,fontWeight:FontWeight.bold)),SizedBox(height:8),Text('电脑打开 LinkBridge，扫码添加设备。',style:TextStyle(color:Color(0xFF64748B)))
      ])):ListView.separated(padding:const EdgeInsets.symmetric(vertical:8),itemCount:_peers.length,separatorBuilder:(_,__)=>const Divider(height:1,indent:80,color:Color(0xFFE5E9EF)),itemBuilder:(ctx,i){
        final peer=_orderedPeers[i];final summary=_summaries[peer.id];final online=summary?.online==true;
        final last=summary?.last?.toLocal();final time=last==null?'':'${last.hour.toString().padLeft(2,'0')}:${last.minute.toString().padLeft(2,'0')}';
        return Material(color:Colors.white,child:Column(children:[ListTile(contentPadding:const EdgeInsets.symmetric(horizontal:16,vertical:10),
          onTap:()=>_openChat(peer.id,null),onLongPress:()=>_manage(peer),
          leading:Stack(clipBehavior:Clip.none,children:[
            Container(width:54,height:54,decoration:BoxDecoration(color:const Color(0xFFE0ECF9),borderRadius:BorderRadius.circular(9)),child:const Icon(Icons.desktop_windows_rounded,color:Color(0xFF315A82),size:31)),
            Positioned(bottom:-1,right:-1,child:Container(width:13,height:13,decoration:BoxDecoration(color:online?const Color(0xFF23A36D):summary?.checking==true?const Color(0xFFEAA328):const Color(0xFF9099A5),shape:BoxShape.circle,border:Border.all(color:Colors.white,width:2))))
          ]),
          title:Text(peer.displayName,maxLines:1,overflow:TextOverflow.ellipsis,style:const TextStyle(fontSize:17,fontWeight:FontWeight.w600)),
          subtitle:Text('${summary?.status??'未连接'}${summary?.detail.isNotEmpty==true?' · ${summary!.detail}':''}',maxLines:1,overflow:TextOverflow.ellipsis),
          trailing:SizedBox(width:48,child:Column(mainAxisSize:MainAxisSize.min,children:[Text(time,style:const TextStyle(fontSize:11,color:Colors.grey)),if(summary?.busy==true)const Icon(Icons.swap_horiz,color:Color(0xFF159B57),size:18)else GestureDetector(onTap:()=>_manage(peer),child:const Padding(padding:EdgeInsets.symmetric(vertical:8,horizontal:6),child:Icon(Icons.more_horiz,size:19)))])),
        ),
        for(final g in summary?.groups??<GroupInfo>[]) ListTile(
          dense:true,contentPadding:const EdgeInsets.only(left:32,right:16),
          leading:const CircleAvatar(backgroundColor:Color(0xFFE1F1E8),child:Icon(Icons.groups,color:Color(0xFF438C74))),
          title:Text(g.name,maxLines:1,overflow:TextOverflow.ellipsis),subtitle:Text('${g.memberCount} 人 · ${peer.displayName}'),
          onTap:()=>_openChat(peer.id,g.id)),
        ]));
      })),
    ])),
  );
  @override Widget build(BuildContext context){
    final selected=_peers.indexWhere((p)=>p.id==_selected);
    return PopScope(canPop:selected<0,onPopInvokedWithResult:(didPop,result){if(!didPop&&selected>=0)_back();},child:IndexedStack(index:selected+1,children:[
      _directoryPage(),
      for(final peer in _peers)_DeviceChatPage(key:_chatKeys.putIfAbsent(peer.id,()=>GlobalKey<_DeviceChatPageState>()),record:peer,
        active:_selected==peer.id,autoConnect:widget.autoConnect,connector:widget.connector,relaySettings:_relaySettings,onBack:_back,onUpdated:_peerUpdated,onSummary:_summary,onNotice:_peerNotice),
    ]));
  }

  Future<void> _about() => showDialog<void>(context:context,builder:(ctx)=>AlertDialog(
    title:Row(children:[ClipRRect(borderRadius:BorderRadius.circular(12),child:Image.asset('assets/linkbridge.png',width:52,height:52)),const SizedBox(width:12),
      const Expanded(child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[Text('LinkBridge'),Text('版本 '+UpdateService.currentVersion,style:TextStyle(fontSize:13,color:Colors.grey))]))]),
    content:SingleChildScrollView(child:Column(crossAxisAlignment:CrossAxisAlignment.start,mainAxisSize:MainAxisSize.min,children:[
      const Text('手机与电脑的安全文件传输助手',style:TextStyle(fontWeight:FontWeight.w600)),
      const SizedBox(height:16),const Text('作者邮箱'),const SelectableText('zhuhengdianzi@gmail.com'),
      const SizedBox(height:16),const Text('主要功能',style:TextStyle(fontWeight:FontWeight.bold)),
      const SizedBox(height:8),const Text('• 扫码配对、记住多台电脑，独立聊天记录\n• 局域网直连与异地加密中转\n• 文字、文件、照片、视频、语音双向互传\n• 本地优先打开、文件进度与完整性校验\n• 系统文件分享导入、记录删除与在线更新'),
      const SizedBox(height:10),const Text('异地收发须电脑在线；自动收件需手机 App 在前台。',style:TextStyle(fontSize:12,color:Colors.grey))
    ])),actions:[TextButton(onPressed:()=>Navigator.pop(ctx),child:const Text('关闭'))]));

  Future<void> _checkUpdate(bool manual) async {
    if (_checkingUpdate) return;
    setState(() => _checkingUpdate = true);
    try {
      final update = await UpdateService().check();
      if (!mounted) return;
      setState(() => _availableUpdate = update);
      if (update == null) {
        if (manual) ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content: Text('已是最新版本 ' + UpdateService.currentVersion)));
        return;
      }
      if (!manual && _selected != null) return;
      final download = await showDialog<String>(
        context: context,
        builder: (dialog) => AlertDialog(
          title: Text('发现新版本 ${update.version}'),
          content: SingleChildScrollView(child:Column(mainAxisSize:MainAxisSize.min,crossAxisAlignment:CrossAxisAlignment.start,children:[
            Text('当前版本 ${UpdateService.currentVersion} · ${(update.size / 1048576).toStringAsFixed(1)} MB\n${Platform.isIOS ? '下载 IPA 后仍需签名安装。' : '下载 APK 后由系统确认安装。'}'),
            const SizedBox(height:12),
            const Text('官方下载地址（也可使用其他下载器）'),
            const SizedBox(height:5),
            SelectableText(update.download.toString()),
            const SizedBox(height:12),
            const Text('SHA-256 校验值'),
            SelectableText(update.sha256),
          ])),
          actions: [
            TextButton(onPressed: () => Navigator.pop(dialog), child: const Text('稍后')),
            TextButton(onPressed: () async {
              await TransferActions.copyText(update.download.toString());
              if(dialog.mounted)ScaffoldMessenger.of(dialog).showSnackBar(const SnackBar(content:Text('下载地址已复制')));
            }, child: const Text('复制地址')),
            TextButton(onPressed: () => Navigator.pop(dialog,'browser'), child: const Text('浏览器下载')),
            FilledButton(onPressed: () => Navigator.pop(dialog,'app'), child: const Text('应用内下载')),
          ],
        ),
      );
      if (download == 'app' && mounted) {
        await _downloadUpdate(update);
      } else if(download=='browser'&&mounted){
        try{
          if(await launchUrl(update.download,mode:LaunchMode.externalApplication))return;
        }catch(_){}
        await TransferActions.copyText(update.download.toString());
        if(mounted)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('无法打开浏览器，已复制下载地址')));
      }
    } catch (e) {
      if (manual && mounted) ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text('检查更新失败，请稍后重试：$e')));
    } finally {
      if (mounted) setState(() => _checkingUpdate = false);
    }
  }

  Future<void> _downloadUpdate(UpdateInfo update) async {
    setState(() => _updateProgress = 0);
    File downloaded;
    try {
      downloaded = await UpdateDownloadService().download(update, (progress) {
        if (mounted) setState(() => _updateProgress = progress);
      });
    } catch (e) {
      if (!mounted) return;
      setState(() => _updateProgress = null);
      if(e is FormatException){
        await showDialog<void>(context:context,builder:(dialog)=>AlertDialog(title:const Text('更新校验失败'),content:Text('安装包未通过安全校验，已停止更新并保留原版本。请稍后重新检查更新。\n$e'),actions:[TextButton(onPressed:()=>Navigator.pop(dialog),child:const Text('关闭'))]));
        return;
      }
      final action = await showDialog<String>(
        context: context,
        builder: (dialog) => AlertDialog(
          title: const Text('更新下载失败'),
          content: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
            Text('未保存不完整安装包。可复制官方地址到浏览器手动下载。\n$e'),
            const SizedBox(height: 12),
            SelectableText(update.download.toString()),
          ]),
          actions: [
            TextButton(onPressed: () => Navigator.pop(dialog), child: const Text('取消')),
            TextButton(onPressed: () => Navigator.pop(dialog, 'copy'), child: const Text('复制地址')),
            FilledButton(onPressed: () => Navigator.pop(dialog, 'browser'), child: const Text('浏览器下载')),
          ],
        ),
      );
      if (!mounted) return;
      if (action == 'copy') {
        await TransferActions.copyText(update.download.toString());
        if (mounted) ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content: Text('下载地址已复制')));
      } else if (action == 'browser') {
        if (!await launchUrl(update.download, mode: LaunchMode.externalApplication) && mounted) {
          await TransferActions.copyText(update.download.toString());
          if (mounted) ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content: Text('无法打开浏览器，已复制下载地址')));
        }
      }
      return;
    }
    if (!mounted) return;
    setState(() => _updateProgress = null);
    final save = await showDialog<bool>(
      context: context,
      builder: (dialog) => AlertDialog(
        title: const Text('安装包下载完成'),
        content: Text(Platform.isIOS
          ? '已通过完整性校验。请保存 IPA 到文件，再使用 Sideloadly 签名安装。'
          : '已通过完整性校验。请保存 APK 到下载文件夹，再打开并确认系统安装。'),
        actions: [
          TextButton(onPressed: () => Navigator.pop(dialog, false), child: const Text('稍后')),
          FilledButton(onPressed: () => Navigator.pop(dialog, true), child: const Text('保存安装包')),
        ],
      ),
    );
    if (save == true && mounted) {
      try {
        final saved = await TransferActions.saveToFolder(downloaded.path);
        if (mounted) ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(saved ? '安装包已保存' : '已取消保存，安装包仍在 App 中')));
      } catch (_) {
        if (mounted) ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content: Text('保存未完成，安装包仍在 App 中；可以重新点击更新保存。')));
      }
    }
  }

}

class _DeviceChatPage extends StatefulWidget {
  const _DeviceChatPage({super.key,required this.record,required this.active,required this.autoConnect,required this.connector,required this.relaySettings,required this.onBack,required this.onUpdated,required this.onSummary,required this.onNotice});
  final SavedComputer record;
  final bool active,autoConnect;
  final PeerConnector connector;
  final RelaySettings relaySettings;
  final VoidCallback onBack;
  final void Function(String,Pairing,String) onUpdated;
  final void Function(String,_PeerSummary) onSummary;
  final void Function(String,String) onNotice;
  @override State<_DeviceChatPage> createState()=>_DeviceChatPageState();
}
class _DeviceChatPageState extends State<_DeviceChatPage> with WidgetsBindingObserver {
  final _message=TextEditingController();
  final _voice=VoicePlayback();
  final _inputFocus=FocusNode();
  final _attachments=AttachmentPicker();
  final _storage=const FlutterSecureStorage();
  late SessionHistory _history;
  late LocalAttachmentStore _attachmentsOnDisk;
  late final MailboxJournal _mailboxJournal;
  final Map<String,MailboxJournalEntry> _mailboxEntries={};
  final Set<String> _textReceipts={};
  bool _cloudReady=false,_cloudSyncing=false;
  DateTime _nextCloudSync=DateTime.fromMillisecondsSinceEpoch(0),_nextDirectAttempt=DateTime.fromMillisecondsSinceEpoch(0);
  Uri? get _cloudOrigin=>_groupId==null?OfflineMailbox.customOrigin(widget.relaySettings):null;
  String? _groupId;
  List<GroupInfo> _groups=[];
  final Map<String,String> _drafts={};
  final Map<String,Map<String,PendingFile>> _pendingByConversation={};
  String get _conversationKey=>LinkService.conversationKey(widget.record.id,_groupId);
  String get _groupName{for(final g in _groups){if(g.id==_groupId)return g.name;}return "群聊";}
  LinkService? _service;
  RelaySettings? _appliedRelay;
  late Pairing _remembered;
  bool _connecting=false,_busy=false,_refreshing=false,_foreground=true;
  DateTime _lastHealth=DateTime.fromMillisecondsSinceEpoch(0),_lastRefresh=DateTime.fromMillisecondsSinceEpoch(0);
  late String _deviceName;
  String _phoneLabel='';
  Timer? _timer;
  bool _eventDirty = false;
  final _refreshFailures=RefreshFailureBudget();
  bool _historyStorageWarned=false;
  final _connection=PeerConnectionStatus();
  String? _connectionError,_mailboxError;
  bool get _connected=>_service!=null;
  String get _connectionLabel=>_connection.label(retrying:_connecting);
  bool get _checkingConnection=>_connection.phase==PeerConnectionPhase.connecting||_connection.phase==PeerConnectionPhase.checking||(_connection.phase==PeerConnectionPhase.offline&&_connecting);
  bool get _offlineCloudReady=>_cloudReady&&_groupId==null&&!_connection.online;
  void _changeConnection(PeerConnectionPhase phase,{String? error}) {
    if(!mounted)return;
    final notice=_connection.transition(phase);
    setState(()=>_connectionError=error);
    _notify();
    if(notice!=null&&_foreground)widget.onNotice(widget.record.id,notice);
  }
  String get _route=>_service==null?(_cloudReady&&_groupId==null?'云端离线信箱':''):_service!.isRelayed?(_service!.relay!.isFree?'免费中转':'自建中转'):Pairing.isOverlay(_service!.pairing.uri.host)?'外网组网':'局域网直连';
  List<TransferItem> _items=[];
  bool _panelOpen=false,_emojiOpen=false;
  final Set<String> _favorites={};
  final Map<String,Future<Uint8List?>> _previewCache={};
  final Map<String,FileTransferProgress> _progressById={};
  final Map<String,PendingFile> _pending={};
  int _pendingCounter=0;
  bool _hasSynced=false;
  int _historyRevision=0;
  String _historySignature="";
  final Set<String> _autoReceiveQueue={};
  final Set<String> _seenFiles={};
  static const _hiddenInterval=Duration(seconds:15);

  @override void initState(){
    super.initState();_remembered=widget.record.pairing;_deviceName=widget.record.name;_history=SessionHistory(widget.record.id);_attachmentsOnDisk=LocalAttachmentStore(widget.record.id);_mailboxJournal=MailboxJournal(widget.record.id);
    WidgetsBinding.instance.addObserver(this);
    _inputFocus.addListener((){if(_inputFocus.hasFocus&&mounted&&(_panelOpen||_emojiOpen))setState((){_panelOpen=false;_emojiOpen=false;});});
    _restoreFavorites();
    unawaited(_loadHistory());
    _timer=Timer.periodic(const Duration(seconds:3),(_){
      if(!widget.autoConnect||!_foreground)return;
      _ensureEvents();
      final interval=_service?.eventsHealthy==true?const Duration(seconds:60):(widget.active?const Duration(seconds:3):_hiddenInterval);
      if(_appliedRelay!=widget.relaySettings||_refreshFailures.awaitingRetry||_eventDirty||DateTime.now().difference(_lastRefresh)>=interval||(_cloudOrigin!=null&&DateTime.now().isAfter(_nextCloudSync)))unawaited(_refresh());
    });
    WidgetsBinding.instance.addPostFrameCallback((_) {if(mounted){_notify();if(widget.autoConnect)unawaited(_refresh());}});
  }
  @override void didUpdateWidget(covariant _DeviceChatPage oldWidget){
    super.didUpdateWidget(oldWidget);
    if(oldWidget.active&&!widget.active)unawaited(_voice.stop());
    if(oldWidget.relaySettings!=widget.relaySettings){_refreshFailures.reset();_cloudReady=false;_mailboxError=null;_nextCloudSync=DateTime.fromMillisecondsSinceEpoch(0);_nextDirectAttempt=DateTime.fromMillisecondsSinceEpoch(0);}
    if(!oldWidget.active&&widget.active&&widget.autoConnect)WidgetsBinding.instance.addPostFrameCallback((_) {if(mounted)unawaited(_refresh());});
  }
  @override void didChangeAppLifecycleState(AppLifecycleState state){
    _foreground=state==AppLifecycleState.resumed;
    if(_foreground&&widget.autoConnect){_ensureEvents();unawaited(_refresh());}
    else {_service?.stopEvents();unawaited(_voice.stop());}
  }
  void _ensureEvents(){
    final service=_service;
    if(!_foreground||service==null||!mounted||!widget.autoConnect)return;
    service.startEvents((){
      if(!mounted||!_foreground||!identical(service,_service))return;
      _eventDirty=true;
      if(!_refreshing&&!_busy&&!_connecting)unawaited(_refresh());
    });
  }
  Future<void> _loadHistory() async {
    final history=_history;
    final cached=await history.load();
    if(_groupId==null&&mounted&&identical(history,_history))await _loadMailboxJournal();
    if(mounted&&identical(history,_history)&&!_hasSynced&&(cached.isNotEmpty||_mailboxEntries.isNotEmpty)){setState(()=>_items=_mergeMailbox([...cached,..._items]));_seenFiles.addAll(cached.where((x)=>x.kind=='file').map((x)=>x.id));_historySignature=_signature(cached);_hasSynced=true;_notify();}
  }
  String _signature(List<TransferItem> records)=>records.take(100).map((x)=>"${x.id}:${x.previewSha256??''}").join("|");
  void _notify(){
    if(!mounted)return;
    final recent=_items.isEmpty?null:_items.first;
    widget.onSummary(widget.record.id,_PeerSummary(_connection.online?(_connectionLabel+' · '+_route):(_connectionLabel+(_offlineCloudReady?' · 云端可用':'')),
      _busy?'正在传输':recent==null?'':recent.kind=='file'?'[文件] ${recent.name}':recent.text,_connection.online,_busy,recent?.time,List<GroupInfo>.of(_groups),_checkingConnection));
  }
  Future<void> _persist(Pairing pairing) async {
    _remembered=pairing;
    widget.onUpdated(widget.record.id,pairing,_deviceName);
  }
  void _usePairing(Pairing pairing){
    if(_busy||_connecting||_refreshing||pairing.pin!=widget.record.id)return;
    _remembered=pairing;_service?.close();_service=null;_refreshFailures.reset();_cloudReady=false;_nextDirectAttempt=DateTime.fromMillisecondsSinceEpoch(0);
    _changeConnection(PeerConnectionPhase.disconnected);
    if(widget.autoConnect)unawaited(_refresh());
  }

  Future<void> _connectPeer(Pairing pairing, {bool clearHistory = false}) async {
    if (_connecting) return;
    _connecting = true;
    _changeConnection(_connection.phase==PeerConnectionPhase.offline?PeerConnectionPhase.offline:PeerConnectionPhase.connecting,error:_connectionError);
    try {
      final settings=widget.relaySettings;
      final credential=await PhoneIdentity.credential(pairing.pin);
      final peer = await widget.connector(pairing,phoneCredential:credential,relayOrigins:settings.origins);
      _phoneLabel=PhoneIdentity.shortId(credential);
      if (!mounted) { peer.service.close(); return; }
      _service?.close();
      _service = peer.service;
      _refreshFailures.reset();
      _appliedRelay=settings;
      _service!.groupId=_groupId;
      _deviceName = peer.name;
      _lastHealth = DateTime.now();
      await _persist(peer.pairing);
      if (mounted) setState(() {
        if (clearHistory) { _items = []; _previewCache.clear(); }
      });
      _changeConnection(PeerConnectionPhase.online);
    } finally {
      _connecting = false;
      if(mounted){setState((){});_notify();}
    }
  }

  void _resetConversation(String? group){
    unawaited(_voice.stop());
    final previous=_conversationKey;
    _drafts[previous]=_message.text;
    _pendingByConversation[previous]=Map.of(_pending);
    _groupId=group;_service?.groupId=group;
    _historyRevision++;_hasSynced=false;_historySignature="";
    _history=SessionHistory(_conversationKey);_attachmentsOnDisk=LocalAttachmentStore(_conversationKey);
    _items=[];_favorites.clear();_previewCache.clear();_progressById.clear();_pending.clear();_seenFiles.clear();_autoReceiveQueue.clear();
    _pending.addAll(_pendingByConversation[_conversationKey]??{});
    for(final p in _pending.values)_progressById[p.item.id]=FileTransferProgress('发送失败 · 点击重试',0,p.item.size,failed:true);
    _message.text=_drafts[_conversationKey]??'';
    _panelOpen=false;_emojiOpen=false;
    unawaited(_restoreFavorites());unawaited(_loadHistory());
  }
  Future<void> _chooseConversation() async {
    if(_busy||_connecting||_refreshing)return;
    final chosen=await showModalBottomSheet<String>(context:context,builder:(ctx)=>SafeArea(child:ListView(shrinkWrap:true,children:[
      const ListTile(title:Text('选择会话')),
      ListTile(leading:const Icon(Icons.computer),title:Text(widget.record.displayName),subtitle:const Text('与电脑私聊'),onTap:()=>Navigator.pop(ctx,'')),
      for(final g in _groups)ListTile(leading:const Icon(Icons.groups),title:Text(g.name),subtitle:Text('${g.memberCount} 人 · 群聊'),onTap:()=>Navigator.pop(ctx,g.id)),
    ])));
    if(chosen==null||!mounted)return;
    await _selectConversation(chosen.isEmpty?null:chosen);
  }
  Future<void> _selectConversation(String? id) async {
    if(!mounted||id==_groupId)return;
    // A running send must retain its original conversation.
    if(_busy){ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('传输中，请等待完成后再切换群聊。')));return;}
    if(_connecting||_refreshing){
      for(var i=0;i<30&&mounted&&(_connecting||_refreshing)&&!_busy;i++)await Future<void>.delayed(const Duration(milliseconds:200));
    }
    if(!mounted||_busy||_connecting||_refreshing)return;
    if(id!=null&&!_groups.any((g)=>g.id==id))return;
    setState(()=>_resetConversation(id));
    _inputFocus.unfocus();
    await _refresh();
  }
  List<TransferItem> _mergeMailbox(List<TransferItem> direct){
    if(_groupId!=null)return direct;
    final records=<String,TransferItem>{for(final e in _mailboxEntries.values)e.item.id:e.item};
    for(final item in direct){records[item.id]=item;}
    return records.values.toList()..sort((a,b)=>b.time.compareTo(a.time));
  }
  Future<void> _loadMailboxJournal() async{
    if(_groupId!=null)return;
    List<MailboxJournalEntry> entries;
    try{entries=await _mailboxJournal.load();}catch(_){return;}
    if(!mounted||_groupId!=null)return;
    _mailboxEntries.clear();
    for(final e in entries){_mailboxEntries[e.item.id]=e;}
    setState(()=>_items=_mergeMailbox(_items));
    for(final e in entries){_setMailboxProgress(e);}
  }
  void _setMailboxProgress(MailboxJournalEntry e){
    final item=e.item;
    switch(e.state){
      case 'queued':_fileProgress(item.id,'待发送 · 将自动重试',0,item.size,failed:true);break;
      case 'uploaded':_fileProgress(item.id,'云端待接收',item.size,item.size,waiting:true);break;
      case 'delivered':_fileProgress(item.id,'对方已接收',item.size,item.size,complete:true);break;
      case 'receiving':_fileProgress(item.id,'等待接收 · 点击重试',0,item.size,failed:true);break;
      case 'received':_fileProgress(item.id,'已接收',item.size,item.size,complete:true);break;
      case 'expired':_fileProgress(item.id,'云端暂存已过期 · 点击重试',0,item.size,failed:true);break;
    }
  }
  Future<void> _saveMailboxEntry(MailboxJournalEntry e)async{
    await _mailboxJournal.save(e);
    _mailboxEntries[e.item.id]=e;
    if(e.state=='received'||e.state=='delivered')_previewCache.removeWhere((k,_)=>k.startsWith('${e.item.id}:'));
    if(mounted&&_groupId==null){setState(()=>_items=_mergeMailbox([e.item,..._items.where((x)=>x.id!=e.item.id)]));_setMailboxProgress(e);}
  }
  Future<OfflineMailbox> _newMailbox(Uri origin) async=>OfflineMailbox(origin,_remembered,await PhoneIdentity.credential(_remembered.pin));
  Future<void> _deliverMailbox(MailboxJournalEntry entry,{OfflineMailbox? cloud,bool tryDirect=true}) async{
    final item=entry.item;
    if(entry.state=='delivered'||entry.state=='received'||entry.state=='receiving')return;
    final origin=_cloudOrigin;
    if(origin==null||origin.toString()!=entry.origin)throw const FormatException('待发送记录属于原自建服务器，请恢复原服务器设置');
    File? file;
    if(item.kind=='file'){
      file=await _attachmentsOnDisk.findVerified(item);
      if(file==null)throw const FormatException('本地待发送文件已丢失或损坏');
    }
    final direct=_service;
    if(tryDirect&&entry.state=='queued'&&direct!=null&&direct.supportsClientItemId&&direct.groupId==null){
      try{
        if(item.kind=='text'){await direct.sendText(item.text,itemId:item.id);}
        else{
          final sent=await direct.sendFile(file!,item.name,(n,t)=>_fileProgress(item.id,'发送中',n,t),itemId:item.id);
          if(sent.id!=item.id)throw const FormatException('电脑端未保留记录 ID');
          final thumb=await MediaPreview.generate(file,item.name);
          if(thumb!=null){try{await direct.sendPreview(sent,thumb.bytes,thumb.duration);}catch(_){}}
        }
        await _saveMailboxEntry(MailboxJournalEntry(item,'delivered',entry.origin));
        return;
      }catch(_){/* Stable ID allows safe cloud fallback and later PC deduplication. */}
    }
    final own=cloud==null;
    final mailbox=cloud??await _newMailbox(origin);
    try{
      if(entry.state=='uploaded'){
        final status=await mailbox.status(item.id);
        if(status?.acked==true)await _saveMailboxEntry(MailboxJournalEntry(item,'delivered',entry.origin));
        else if(status==null)await _saveMailboxEntry(MailboxJournalEntry(item,'expired',entry.origin));
        return;
      }
      if(entry.state=='expired')return;
      _fileProgress(item.id,'上传云端',0,item.size);
      await mailbox.upload(item,file,(n,t)=>_fileProgress(item.id,'上传云端',n,t,waiting:n==t));
      await _saveMailboxEntry(MailboxJournalEntry(item,'uploaded',entry.origin,committedAt:DateTime.now().toUtc()));
      _cloudReady=true;
    }catch(_){if(mounted)_setMailboxProgress(entry);rethrow;}
    finally{if(own)mailbox.close();}
  }
  Future<void> _refreshMailbox()async{
    final origin=_cloudOrigin;
    if(origin==null||_cloudSyncing||!mounted||_busy||DateTime.now().isBefore(_nextCloudSync))return;
    _cloudSyncing=true;
    _nextCloudSync=DateTime.now().add(const Duration(seconds:12));
    OfflineMailbox? cloud;
    try{
      await _loadMailboxJournal();
      cloud=await _newMailbox(origin);
      final list=await cloud.list();
      if(!mounted||_cloudOrigin!=origin)return;
      setState((){_cloudReady=true;_mailboxError=null;});_notify();
      // Receive complete authenticated payloads. Acknowledgement is strictly
      // after the verified local file and durable journal metadata exist.
      for(final manifest in list){
        if(!mounted||_cloudOrigin!=origin||!_foreground)break;
        try{
          final item=await cloud.metadata(manifest);
          final entry=MailboxJournalEntry(item,'receiving',origin.toString());
          await _saveMailboxEntry(entry);
          if(item.kind=='file'){
            _fileProgress(item.id,'云端接收中',0,item.size);
            await cloud.receive(manifest,item,_attachmentsOnDisk,(n,t)=>_fileProgress(item.id,'云端接收中',n,t,waiting:n==t));
          }
          await _saveMailboxEntry(MailboxJournalEntry(item,'received',entry.origin));
          await cloud.ack(item.id);
        }catch(_){final e=_mailboxEntries[manifest.id];if(e!=null)_setMailboxProgress(e);}
      }
      for(final entry in _mailboxEntries.values.toList()){
        if(!mounted||_cloudOrigin!=origin||!_foreground)break;
        if(entry.item.direction=='phone'&&entry.origin==origin.toString()&&
          (entry.state=='queued'||entry.state=='uploaded')){
          try{await _deliverMailbox(entry,cloud:cloud);}catch(_){}
        }
      }
    }catch(e){
      _cloudReady=false;
      if(mounted)setState(()=>_mailboxError=e is MailboxException?e.toString():'离线信箱暂不可用。待发送记录保留在手机中。');
      _nextCloudSync=DateTime.now().add(const Duration(seconds:30));
    }finally{cloud?.close();_cloudSyncing=false;if(mounted){setState((){});_notify();}}
  }
  Future<void> _cloudText(String text)async{
    if(text.trim().isEmpty||text.length>65536)throw const FormatException('文字不能为空或超过 65536 字符');
    final item=TransferItem.fromJson({'id':OfflineMailbox.freshId(),'kind':'text','direction':'phone','text':text,'name':'','size':0,'sha256':'','time':DateTime.now().toUtc().toIso8601String()});
    final entry=MailboxJournalEntry(item,'queued',_cloudOrigin!.toString());
    await _saveMailboxEntry(entry);
    if(_message.text==text)_message.clear();
    try{await _deliverMailbox(entry);}catch(e){if(mounted&&widget.active)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(e is MailboxException?e.toString():'消息已保存在手机待发送队列，稍后重试。')));}
  }
  bool get _useCloudSend=>_cloudOrigin!=null&&(_service==null||_service!.supportsClientItemId);
  Future<void> _cloudFile(OutgoingAttachment a,{VoidCallback? onAccepted})async{
    final size=await a.file.length();
    if(size>LocalAttachmentStore.maxBytes)throw const FormatException('文件上限 512 MB');
    final digest=(await sha256.bind(a.file.openRead()).first).toString();
    final item=TransferItem.fromJson({'id':OfflineMailbox.freshId(),'kind':'file','direction':'phone','text':'','name':a.name,'size':size,'sha256':digest,'time':DateTime.now().toUtc().toIso8601String()});
    await _attachmentsOnDisk.rememberSent(item,a.file);
    final entry=MailboxJournalEntry(item,'queued',_cloudOrigin!.toString());
    await _saveMailboxEntry(entry);
    onAccepted?.call();
    try{await _deliverMailbox(entry);}catch(e){if(mounted&&widget.active)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(e is MailboxException?e.toString():'文件已保存在手机待发送队列，稍后重试。')));}
  }
  Future<void> _retryMailbox(MailboxJournalEntry entry)=>_task(()async{
    if(entry.state=='receiving'){
      _nextCloudSync=DateTime.fromMillisecondsSinceEpoch(0);
      return;
    }
    if(entry.state=='expired'){
      // A new transmission after expiry is explicit. Keep the old ID to
      // prevent duplicate delivery if the PC still holds its original copy.
      entry=MailboxJournalEntry(entry.item,'queued',entry.origin);
      await _saveMailboxEntry(entry);
    }
    await _deliverMailbox(entry);
  },requireConnection:false);

  String _friendlyError(Object e) {
    if (e is MailboxException) return e.toString();
    if (e is RelayConnectionException) return e.failure.message;
    if (e is HandshakeException) return '加密连接失败。请确认两端版本和电脑身份，必要时重新扫码。';
    if (e is SocketException || e is TimeoutException) return _networkHelp;
    return '操作失败：$e';
  }

  void _reportHistoryStorageFailure(){
    if(!mounted||_historyStorageWarned)return;
    _historyStorageWarned=true;
    if(widget.active)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(
      content:Text('聊天记录本地缓存暂未保存，将在下次同步重试。电脑连接不受影响。')));
  }

  String get _networkHelp => '无法访问电脑。确认电脑保持开机、LinkBridge 正在运行且两端能上网；App 将自动重连。';

  Future<void> _refresh({bool forceHealth = false}) async {
    if (_refreshing || _connecting || _busy || !mounted || !widget.autoConnect) return;
    _lastRefresh=DateTime.now();
    _refreshing = true;
    _eventDirty = false;
    if(forceHealth)_nextDirectAttempt=DateTime.fromMillisecondsSinceEpoch(0);
    LinkService? service = _service;
    if(service?.isRelayed==true&&_appliedRelay!=widget.relaySettings){
      service!.close();_service=null;service=null;_refreshFailures.reset();
    }else if(service!=null){_appliedRelay=widget.relaySettings;}
    try {
      if (service == null) {
        if(_cloudOrigin!=null&&DateTime.now().isBefore(_nextDirectAttempt)){await _refreshMailbox();return;}
        await _connectPeer(_remembered);
        service = _service;
      }
      if (service == null || !mounted) return;
      // Bound disconnected Wi-Fi polling so the next retry reaches the mesh quickly.
      final available=await service.groups().timeout(const Duration(seconds:8));
      if(!mounted||!identical(service,_service))return;
      if(_groupId!=null&&!available.any((g)=>g.id==_groupId)){
        // Exit a revoked/dissolved group immediately; cached prior files stay local.
        _resetConversation(null);
        if(widget.active)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('群聊已解散或你已被移出群聊。')));
      }
      _groups=available;
      final revision = _historyRevision;
      if(_groupId==null&&!_busy)await _loadMailboxJournal();
      final data = await service.items().timeout(const Duration(seconds: 6));
      if (mounted && identical(service, _service) && revision==_historyRevision) {
        final watermark=_items.isEmpty?null:_items.first.time;
        setState(() {
          for(final item in data.where((x)=>x.kind=='file')){
            if(_hasSynced&&item.direction=='pc'&&!_seenFiles.contains(item.id)&&(watermark==null||!item.time.isBefore(watermark))){
              _autoReceiveQueue.add(item.id);
              _progressById[item.id]=FileTransferProgress('等待接收',0,item.size,waiting:true);
            }
            _seenFiles.add(item.id);
          }
          _hasSynced=true;
          _items = _mergeMailbox(data);
          final present={..._items.map((x)=>x.id),..._pending.keys};
          _progressById.removeWhere((id,_)=>!present.contains(id));
        });
        final signature=_signature(_items);
        if(signature!=_historySignature){
          try{
            await _history.saveVerified(_items);_historySignature=signature;_historyStorageWarned=false;
          }catch(_){_reportHistoryStorageFailure();}
        }
        if(_groupId==null&&!_busy){
          // Direct records have reached the authoritative PC. Reconcile only
          // those exact IDs; don't discard cloud-only messages after refresh.
          for(final item in data){
            final entry=_mailboxEntries[item.id];
            if(entry!=null&&entry.state!='receiving'&&_items.take(100).any((x)=>x.id==item.id)){
              try{
                await _mailboxJournal.remove(item.id);_mailboxEntries.remove(item.id);
              }catch(_){_reportHistoryStorageFailure();}
            }
          }
          if(service.supportsClientItemId){
            for(final item in _items.take(100).where((x)=>x.kind=='text'&&x.direction=='pc'&&!_textReceipts.contains(x.id)).take(10)){
              if(data.any((d)=>d.id==item.id)&&await service.confirmReceived(item))_textReceipts.add(item.id);
            }
          }
        }
        _notify();
      }
      if (mounted && identical(service, _service) &&
          (forceHealth || DateTime.now().difference(_lastHealth) > const Duration(seconds: 15))) {
        final info = await service.healthDetails().timeout(const Duration(seconds: 5));
        _lastHealth = DateTime.now();
        // When Wi-Fi returns, prefer direct transfer instead of consuming quota.
        // Keep the working relay until another authenticated route succeeds.
        if (service.isRelayed && mounted && identical(service, _service)) {
          try {
            final direct = await ConnectionRouter.connect(_remembered, allowRelay:false,phoneCredential:await PhoneIdentity.credential(_remembered.pin));
            if (mounted && !_busy && identical(service, _service)) {
              _service = direct.service; _service!.groupId=_groupId; _deviceName = direct.name; service.close();
              service = direct.service;
              await _persist(direct.pairing);
              if (mounted) setState(() {});
            } else { direct.service.close(); }
          } catch (_) { /* The working relay remains in use. */ }
        }
        if (mounted && identical(service, _service)) {
          final updated = _remembered.withAddresses(info.addresses);
          final changed = updated.encoded != _remembered.encoded;
          await _persist(updated);
          if (changed && mounted) setState(() {});
        }
      }
      if(mounted&&identical(service,_service)){_refreshFailures.reset();_changeConnection(PeerConnectionPhase.online);}
    } catch (e) {
      if (mounted && !_busy && identical(service, _service)) {
        // One temporary network error is not an offline transition. The timer
        // detects awaitingRetry and verifies again within its normal 3s tick,
        // rather than waiting the otherwise healthy event interval (60s).
        final retain=service!=null&&_connected&&!_refreshFailures.shouldDisconnect(e);
        if(!retain){
          _service?.close();
          _service = null;
          _refreshFailures.reset();
          if(_cloudOrigin!=null)_nextDirectAttempt=DateTime.now().add(const Duration(seconds:60));
          _changeConnection(PeerConnectionPhase.offline,error:service?.relay?.lastFailure?.message ?? _friendlyError(e));
        }else{
          _changeConnection(PeerConnectionPhase.checking,error:service.relay?.lastFailure?.message ?? _friendlyError(e));
        }
      }
    } finally {
      if(mounted&&_groupId==null)await _refreshMailbox();
      _refreshing = false;
      if(mounted){_ensureEvents();_notify();if(_foreground&&_connected&&_autoReceiveQueue.isNotEmpty)unawaited(_receiveQueued());else if(_foreground&&_eventDirty&&!_busy)unawaited(_refresh());}
    }
  }

  Future<void> _task(Future<void> Function() action, {bool requireConnection = true,bool allowMailbox=false}) async {
    if(!mounted||_busy)return;
    if(_cloudSyncing||(_refreshing&&_service!=null&&allowMailbox)||(_connecting&&requireConnection&&!(allowMailbox&&_useCloudSend))){if(widget.active)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('正在同步，请稍后重试。')));return;}
    if (requireConnection && _service == null && !(allowMailbox&&_useCloudSend)) {
      await _refresh();
      if (!mounted)return;
      if (_service == null) {if(mounted&&widget.active)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(_networkHelp)));return;}
    }
    setState(() { _busy = true; });_notify();
    try { await action(); }
    catch (e) {
      if (mounted) {
        final message = _friendlyError(e);
        if (!requireConnection) setState(() => _connectionError = message);
        if(widget.active)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(message)));
      }
    } finally {
      if (mounted) {
        setState(() { _busy = false; });_notify();
        if (requireConnection) await _refresh();
      }
    }
  }

  void _fileProgress(String id,String label,int sent,int total,{bool complete=false,bool failed=false,bool waiting=false}){
    if(!mounted)return;
    final previous=_progressById[id];
    if(previous!=null&&!complete&&!failed&&previous.waiting==waiting&&!previous.complete&&!previous.failed&&previous.label==label&&total>0&&((sent-previous.transferred).abs()/total)<0.005&&sent!=total)return;
    setState(()=>_progressById[id]=FileTransferProgress(label,sent,total,complete:complete,failed:failed,waiting:waiting));
  }
  Future<File> _receive(TransferItem item) async {
    final service=_service!;
    _fileProgress(item.id,'接收中',0,item.size);
    try{
      final file=await service.receiveFile(item,(sent,total)=>_fileProgress(item.id,sent==total?'正在校验':'接收中',sent,total,waiting:sent==total));
      _fileProgress(item.id,'已接收',item.size,item.size,complete:true);return file;
    }catch(_){_fileProgress(item.id,'接收失败 · 点击重试',0,item.size,failed:true);rethrow;}
  }
  /// Newly arriving desktop files are downloaded to this peer's private
  /// app cache while the app is foregrounded. Historical files remain tap-to-download.
  Future<void> _receiveQueued() async {
    if(!mounted||_busy||_refreshing||!_foreground||_service==null)return;
    if(_autoReceiveQueue.isEmpty)return;
    final id=_autoReceiveQueue.first;_autoReceiveQueue.remove(id);
    final found=_items.where((item)=>item.id==id);
    if(found.isEmpty){unawaited(_receiveQueued());return;}
    await _task(() async{await _receive(found.first);});
  }
  Future<void> _sendOne(OutgoingAttachment a,{PendingFile? retry,VoidCallback? onAccepted}) async {
    if(_useCloudSend&&retry==null){await _cloudFile(a,onAccepted:onAccepted);return;}
    final service=_service!;
    final pending=retry??PendingFile(TransferItem.pending('local-${DateTime.now().microsecondsSinceEpoch}-${_pendingCounter++}',a.name,await a.file.length()),a.file.path);
    if(!mounted)return;
    setState(()=>_pending[pending.item.id]=pending);
    onAccepted?.call();
    _fileProgress(pending.item.id,'准备文件',0,pending.item.size,waiting:true);
    try{
      final sent=await service.sendFile(a.file,a.name,(count,total)=>_fileProgress(pending.item.id,count==total?'等待校验':'发送中',count,total,waiting:count==total));
      if(mounted)setState((){_pending.remove(pending.item.id);_progressById.remove(pending.item.id);_previewCache.remove('${pending.item.id}:local');_items=[sent,..._items.where((x)=>x.id!=sent.id)];});
      _fileProgress(sent.id,'已发送',sent.size,sent.size,complete:true);
      try { await _attachmentsOnDisk.rememberSent(sent,a.file); }
      catch (_) {
        if(mounted&&widget.active)ScaffoldMessenger.of(context).showSnackBar(const SnackBar(content:Text('文件已发送，但手机本地缓存失败，下次会从电脑下载。')));
      }
      if(mounted){await _history.save(_items);_historySignature=_signature(_items);}
      if(!mounted)return;
      final thumb=await MediaPreview.generate(a.file,a.name);
      if(thumb!=null){try{await service.sendPreview(sent,thumb.bytes,thumb.duration);}catch(_){}}
    }catch(_){_fileProgress(pending.item.id,'发送失败 · 点击重试',0,pending.item.size,failed:true);rethrow;}
  }
  Future<void> _retry(PendingFile p)=>_task(()=>_sendOne(OutgoingAttachment(File(p.path),p.item.name),retry:p));
  Future<void> _sendText() async {
    _inputFocus.unfocus();
    await _task(() async {
      if(_useCloudSend){await _cloudText(_message.text);return;}
      await _service!.sendText(_message.text);
      _message.clear();
    },allowMailbox:true);
  }

  Future<void> _restoreFavorites() async {
    try {
      final scope=_conversationKey;
      var saved=await _storage.read(key:'favorites-v2-$scope');
      if(saved==null&&_groupId==null){
        final legacy=await _storage.read(key:'pairing');
        if(legacy!=null&&Pairing.parse(legacy).pin==widget.record.id){
          saved=await _storage.read(key:'favorites-v1');
          if(saved!=null)await _storage.write(key:'favorites-v2-$_conversationKey',value:saved);
        }
      }
      if(saved!=null&&mounted&&scope==_conversationKey)setState(()=>_favorites.addAll((jsonDecode(saved!) as List).whereType<String>()));
    }catch(_){}
  }
  Future<void> _toggleFavorite(TransferItem item) async {
    setState((){if(!_favorites.add(item.id))_favorites.remove(item.id);});
    try{await _storage.write(key:'favorites-v2-$_conversationKey',value:jsonEncode(_favorites.toList()));}catch(_){}
  }
  Future<Uint8List?>? _preview(TransferItem item) {
    if(!widget.active)return null;
    final pending=_pending[item.id];
    final media=MediaPreview.kind(item.name);
    if(pending!=null&&(media==ChatMediaKind.image||media==ChatMediaKind.video)){
      if(_previewCache.length>200)_previewCache.clear();
      return _previewCache.putIfAbsent('${item.id}:local',()async=>(await MediaPreview.generate(File(pending.path),item.name))?.bytes);
    }
    final hash=item.previewSha256;
    if(!widget.active||item.kind!='file'||!const [ChatMediaKind.image,ChatMediaKind.video].contains(MediaPreview.kind(item.name)))return null;
    final key='${item.id}:${hash??'local'}';
    if(_previewCache.length>200)_previewCache.clear();
    return _previewCache.putIfAbsent(key,() async {
      try{
        if(hash!=null&&_service!=null){final remote=await _service!.receivePreview(item);if(remote!=null)return remote;}
        final file=await _attachmentsOnDisk.findVerified(item);
        if(file!=null)return (await MediaPreview.generate(file,item.name))?.bytes;
        return null;
      }catch(_){
        _previewCache.remove(key);return null;
      }
    });
  }
  bool get _shareBusy=>_busy||_connecting||_refreshing||_cloudSyncing;
  Future<bool> _waitForImportedSlot() async{
    // Resuming and opening a remembered chat starts its normal reconnect and
    // cloud sync. An explicit share must not be dropped just because they run.
    for(var i=0;i<150&&mounted&&_foreground&&_shareBusy;i++){
      await Future<void>.delayed(const Duration(milliseconds:200));
    }
    return mounted&&_foreground&&!_shareBusy;
  }
  Future<void> _sendImported(List<OutgoingAttachment> items,void Function(OutgoingAttachment) done) async{
    if(!await _waitForImportedSlot()||!widget.active||_groupId!=null)return;
    await _task(()async{
      for(final item in items){
        if(!mounted||_groupId!=null)break;
        await _sendOne(item,onAccepted:()=>done(item));
      }
    },allowMailbox:true);
  }
  Future<void> _sendAttachments(List<OutgoingAttachment> picked) async {
    if(picked.isEmpty)return;
    await _task(() async {for(final a in picked){await _sendOne(a);}},allowMailbox:true);
  }
  Future<void> _pickAttachments(AttachmentSource source) async {
    try { final items=await _attachments.pick(source); if(mounted)await _sendAttachments(items); }
    catch(e){if(mounted)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(_friendlyError(e))));}
  }
  void _togglePanel() {
    _inputFocus.unfocus();
    setState((){_panelOpen=!_panelOpen;_emojiOpen=false;});
  }
  Future<void> _attachmentAction(ChatAction action) async {
    _inputFocus.unfocus();
    setState(()=>_panelOpen=false);
    try {
      switch(action) {
        case ChatAction.photos: await _pickAttachments(AttachmentSource.photos);break;
        case ChatAction.files: await _pickAttachments(AttachmentSource.files);break;
        case ChatAction.music: await _pickAttachments(AttachmentSource.music);break;
        case ChatAction.camera:
          final choice=await showModalBottomSheet<AttachmentSource>(context:context,builder:(ctx)=>SafeArea(child:Column(mainAxisSize:MainAxisSize.min,children:[
            ListTile(leading:const Icon(Icons.camera_alt_outlined),title:const Text('拍照'),onTap:()=>Navigator.pop(ctx,AttachmentSource.camera)),
            ListTile(leading:const Icon(Icons.videocam_outlined),title:const Text('录制视频'),onTap:()=>Navigator.pop(ctx,AttachmentSource.cameraVideo)),
          ])));
          if(choice!=null&&mounted)await _pickAttachments(choice);break;
        case ChatAction.voice:
          final attachment=await showDialog<OutgoingAttachment>(context:context,builder:(_)=>const VoiceRecordDialog(),barrierDismissible:false);
          if(attachment!=null&&mounted)await _sendAttachments([attachment]);break;
        case ChatAction.location:
          final permission=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(
            title:const Text('分享当前位置'),content:const Text('只在这次操作中获取位置，确认后发送给已配对电脑。'),
            actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('取消')),
              FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('获取位置'))]));
          if(permission!=true||!mounted)break;
          final position=await ChatExtras.currentPosition();
          if(!mounted)break;
          final send=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(title:const Text('确认发送位置'),
            content:Text('${position.latitude.toStringAsFixed(5)}, ${position.longitude.toStringAsFixed(5)}'),
            actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('取消')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('发送'))]));
          if(send==true&&mounted)await _sendAttachments([await ChatExtras.location(position.latitude,position.longitude)]);break;
        case ChatAction.contact:
          final contact=await showDialog<(String,String,String)>(context:context,builder:(_)=>const ContactDialog());
          if(contact!=null&&mounted){
            final file=await ChatExtras.contact(contact.$1,contact.$2,contact.$3);
            if(mounted)await _sendAttachments([file]);
          }
          break;
        case ChatAction.favorites:
          final favorites=_items.where((i)=>_favorites.contains(i.id)).toList();
          final chosen=await showModalBottomSheet<TransferItem>(context:context,isScrollControlled:true,builder:(ctx)=>SafeArea(child:SizedBox(height:MediaQuery.sizeOf(ctx).height*.55,child:Column(children:[
            const Padding(padding:EdgeInsets.all(16),child:Text('收藏 · 点击重发',style:TextStyle(fontSize:18,fontWeight:FontWeight.bold))),
            Expanded(child:favorites.isEmpty?const Center(child:Text('长按消息可收藏')):ListView.builder(itemCount:favorites.length,itemBuilder:(_,i)=>ListTile(title:Text(favorites[i].kind=='file'?favorites[i].name:favorites[i].text,maxLines:2,overflow:TextOverflow.ellipsis),onTap:()=>Navigator.pop(ctx,favorites[i]))))
          ]))));
          if(chosen!=null&&mounted) {
            if(chosen.kind!='file'){await _task(()=>_useCloudSend?_cloudText(chosen.text):_service!.sendText(chosen.text),allowMailbox:true);}
            else {await _task(() async{final f=await _resolveAttachment(chosen);await _sendOne(OutgoingAttachment(f,chosen.name));},allowMailbox:true);}
          }break;
      }
    }catch(e){if(mounted)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(_friendlyError(e))));}
  }
  Future<void> _messageMenu(TransferItem item) async {
    final action=await showModalBottomSheet<String>(context:context,builder:(ctx)=>SafeArea(child:Column(mainAxisSize:MainAxisSize.min,children:[
      if(_groupId==null&&const ['queued','expired'].contains(_mailboxEntries[item.id]?.state))ListTile(leading:const Icon(Icons.refresh),title:const Text('重试发送'),onTap:()=>Navigator.pop(ctx,'retry-cloud')),
      ListTile(leading:Icon(_favorites.contains(item.id)?Icons.star:Icons.star_border),title:Text(_favorites.contains(item.id)?'取消收藏':'收藏'),onTap:()=>Navigator.pop(ctx,'favorite')),
      if(item.kind=='file')ListTile(leading:const Icon(Icons.download),title:const Text('保存原文件'),onTap:()=>Navigator.pop(ctx,'save'))
      else ListTile(leading:const Icon(Icons.copy),title:const Text('复制文字'),onTap:()=>Navigator.pop(ctx,'copy')),
      ListTile(leading:const Icon(Icons.ios_share),title:const Text('转发到其他应用'),subtitle:const Text('微信、钉钉等'),onTap:()=>Navigator.pop(ctx,'share')),
      if(_groupId==null||item.direction=='phone')ListTile(leading:const Icon(Icons.delete_outline,color:Colors.red),title:const Text('删除记录',style:TextStyle(color:Colors.red)),onTap:()=>Navigator.pop(ctx,'delete')),
    ])));
    if(!mounted||action==null)return;
    if(action=='retry-cloud'){final entry=_mailboxEntries[item.id];if(entry!=null)await _retryMailbox(entry);return;}
    if(action=='favorite')await _toggleFavorite(item);
    if(action=='copy')await TransferActions.copyText(item.text);
    if(action=='save')await _openFile(item,saveOnly:true);
    if(action=='share')await _shareItem(item);
    if(action=='delete')await _deleteRecords(item);
  }
  Future<void> _deleteRecords([TransferItem? item]) async {
    if (_busy || !mounted) return;
    final all=item==null;
    if(_groupId!=null&&(all||item.direction!='phone'))return;
    final confirmed=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(
      title:Text(all?'清空当前会话记录？':'删除这条记录？'),
      content:Text(_groupId!=null?'这条你发送的群消息将在所有群成员的聊天记录中删除，已保存的文件不会删除。':'手机和这台电脑的聊天记录将同步删除。原文件、另存文件保留，其他电脑不受影响。请在电脑在线时操作。'),
      actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('取消')),
        FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:Text(all?'清空记录':'删除'))]));
    if(confirmed!=true||!mounted)return;
    await _task(() async {
      if(_groupId==null&&(all?_mailboxEntries.isNotEmpty:_mailboxEntries.containsKey(item.id)))throw const FormatException('请先等待云端记录同步到电脑，再删除或清空。');
      if(all){await _service!.clearRecords();}else{await _service!.deleteRecord(item.id);}
      _historyRevision++;
      if(!mounted)return;
      setState((){
        if(all){_items=[];_autoReceiveQueue.clear();_seenFiles.clear();_favorites.clear();_previewCache.clear();_progressById.clear();_pending.clear();}
        else{_items.removeWhere((x)=>x.id==item.id);_autoReceiveQueue.remove(item.id);_favorites.remove(item.id);_progressById.remove(item.id);_previewCache.removeWhere((key,_)=>key.startsWith('${item.id}:'));}
      });
      await _history.save(_items);_historySignature=_signature(_items);
      try{await _storage.write(key:'favorites-v2-$_conversationKey',value:jsonEncode(_favorites.toList()));}catch(_){}
    });
  }

  Future<File> _resolveAttachment(TransferItem item) => _attachmentsOnDisk.resolve(item,() async {
    if(_groupId==null&&_cloudOrigin!=null&&_mailboxEntries[item.id]?.state=='receiving'){
      final cloud=await _newMailbox(_cloudOrigin!);
      try{
        final list=await cloud.list();final matches=list.where((x)=>x.id==item.id);final manifest=matches.isEmpty?null:matches.first;
        if(manifest==null)throw const FormatException('云端暂存已失效');
        final validated=await cloud.metadata(manifest);
        final file=await cloud.receive(manifest,validated,_attachmentsOnDisk,(n,t)=>_fileProgress(item.id,'云端接收中',n,t,waiting:n==t));
        await _saveMailboxEntry(MailboxJournalEntry(validated,'received',_cloudOrigin!.toString()));
        await cloud.ack(item.id);return file;
      }finally{cloud.close();}
    }
    if (_service == null) {
      if (_connecting) throw const SocketException('正在连接电脑，请稍后重试');
      await _connectPeer(_remembered);
    }
    if (_service == null) throw SocketException(_networkHelp);
    return _receive(item);
  });

  Future<void> _shareItem(TransferItem item) => _task(() async {
    // Verify cached attachments first; only fetch from the paired computer on cache miss.
    final path=item.kind=='file'?(await _resolveAttachment(item)).path:null;
    if(!mounted||!widget.active)return;
    final opened=path==null?await TransferActions.shareText(item.text):await TransferActions.shareFile(path);
    if(!opened&&mounted&&widget.active)ScaffoldMessenger.of(context).showSnackBar(
      const SnackBar(content:Text('无法打开分享菜单，请保存原文件后从系统文件管理器分享。')));
  },requireConnection:false);

  Future<void> _openFile(TransferItem item,{bool saveOnly=false}) => _task(() async {
    final kind=MediaPreview.kind(item.name);
    if(!saveOnly&&kind==ChatMediaKind.audio&&await _voice.toggleIfCurrent(item.id))return;
    if(!saveOnly)await _voice.stop();
    final file = await _resolveAttachment(item);
    if (!mounted||!widget.active) return;
    if(!saveOnly&&kind==ChatMediaKind.audio){
      await _voice.play(item.id,file);
      return;
    }
    if(!saveOnly&&(kind==ChatMediaKind.image||kind==ChatMediaKind.video||kind==ChatMediaKind.audio)){
      await Navigator.of(context).push(MaterialPageRoute(builder:(_)=>MediaViewer(file:file,name:item.name,kind:kind)));
      return;
    }
    if(!saveOnly&&kind==ChatMediaKind.location&&item.size<=SharedLocation.maxBytes){
      final location=await SharedLocation.read(file);
      if(!mounted||!widget.active)return;
      await Navigator.of(context).push(MaterialPageRoute(builder:(_)=>LocationViewer(location:location,file:file)));
      return;
    }
    if(!saveOnly&&kind==ChatMediaKind.contact&&item.size<=8192){
      final card=await file.readAsString();if(!mounted)return;
      final save=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(title:const Text('个人名片'),content:SelectableText(card),
        actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('关闭')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('保存名片'))]));
      if(save!=true)return;
    }
    if (!saveOnly && kind==ChatMediaKind.file && await TransferActions.openLocalFile(file.path)) return;
    final saved = await TransferActions.saveToFolder(file.path);
    if (!mounted) return;
    ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(saved ? '文件已保存到你选择的文件夹' : '已取消保存')));
  },requireConnection:false);

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _timer?.cancel();
    _voice.dispose();
    _inputFocus.dispose();
    _service?.close();
    _message.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) {
    final visibleItems=[..._pending.values.map((p)=>p.item),..._items]..sort((a,b)=>b.time.compareTo(a.time));
    return Scaffold(
    appBar: AppBar(backgroundColor:const Color(0xFF173B68),foregroundColor:Colors.white,
      leading:IconButton(onPressed:widget.onBack,icon:const Icon(Icons.arrow_back),tooltip:'返回电脑列表'),
      title:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
        Text(_groupId==null?widget.record.displayName:_groupName,maxLines:1,overflow:TextOverflow.ellipsis,style:const TextStyle(fontWeight:FontWeight.bold,fontSize:19)),
        Row(children:[
          Icon(Icons.circle,size:9,color:_connection.online?const Color(0xFF6DE9A9):_checkingConnection?const Color(0xFFFFD07A):const Color(0xFFB7C1CD)),
          const SizedBox(width:5),
          Flexible(child:Text(_connection.online?'在线 · $_route · 手机 $_phoneLabel':_connectionLabel+(_offlineCloudReady?' · 云端可用':''),maxLines:1,overflow:TextOverflow.ellipsis,style:const TextStyle(fontSize:12,color:Color(0xFFC3D9F4)))),
        ])
      ]),actions:[IconButton(onPressed:()=>_refresh(forceHealth:true),icon:const Icon(Icons.refresh),tooltip:'重新连接'),IconButton(onPressed:_busy?null:_chooseConversation,icon:const Icon(Icons.groups_outlined),tooltip:'电脑私聊与群聊'),if(_groupId==null)IconButton(onPressed:_busy?null:()=>_deleteRecords(),icon:const Icon(Icons.delete_sweep_outlined),tooltip:'清空记录')]),
    body: SafeArea(child:Column(children:[
      if(!_connection.online)Container(color:const Color(0xFFFFF4DB),width:double.infinity,padding:const EdgeInsets.all(10),child:Column(crossAxisAlignment:CrossAxisAlignment.start,children:[
        Text(_checkingConnection?'$_connectionLabel…':_connectionError??'已记住这台电脑，电脑在线后将自动连接。',style:const TextStyle(fontSize:12)),
        if(_offlineCloudReady)const Text('云端信箱已验证可用，可加密暂存，电脑接收后确认。',style:TextStyle(fontSize:12)),
        if(_checkingConnection&&_connectionError!=null)Text(_connectionError!,style:const TextStyle(fontSize:12)),
        if(!_offlineCloudReady&&_groupId==null&&_mailboxError!=null)Text(_mailboxError!,style:const TextStyle(fontSize:12)),
        if(_groupId!=null&&!_checkingConnection)const Text('群聊暂不支持云端离线传输。',style:TextStyle(fontSize:12)),
      ])),
      Expanded(child: Container(color: const Color(0xFFECECEC),child:visibleItems.isEmpty
        ? Center(child:Column(mainAxisSize:MainAxisSize.min,children:[
          Icon(Icons.swap_horiz_rounded,size:42,color:Colors.grey.shade500),const SizedBox(height:12),
          Text(_connection.online?'还没有传输记录':_offlineCloudReady?'云端信箱可用':'连接后开始互传',style:const TextStyle(color:Color(0xFF777777))),
        ]))
        : LatestMessageList(items:visibleItems,active:widget.active,conversationKey:_conversationKey,itemBuilder:(context,index){
              final x=visibleItems[index];
              final stamp=index==visibleItems.length-1||x.time.difference(visibleItems[index+1].time).abs()>const Duration(minutes:5);
              final t=x.time.toLocal();
              return Column(key:ValueKey(x.id),children:[
                if(stamp)Padding(padding:const EdgeInsets.symmetric(vertical:9),child:Text('${t.month}/${t.day}  ${t.hour.toString().padLeft(2,'0')}:${t.minute.toString().padLeft(2,'0')}',style:const TextStyle(color:Color(0xFF929292),fontSize:11))),
                ChatMessage(key:ValueKey(x.id),item:x,voice:_voice,preview:_preview(x),favorite:_favorites.contains(x.id),progress:_progressById[x.id],onOpen:(){final queued=_groupId==null?_mailboxEntries[x.id]:null;if(queued!=null&&queued.item.direction=='phone'&&(queued.state=='queued'||queued.state=='expired')){unawaited(_retryMailbox(queued));return;}final pending=_pending[x.id];if(pending!=null){if(_progressById[x.id]?.failed==true)unawaited(_retry(pending));}else if(!_busy)unawaited(_openFile(x));},onMenu:(){if(!_pending.containsKey(x.id)&&!_busy)unawaited(_messageMenu(x));})
              ]);
            }))),
      Container(color:const Color(0xFFF5F5F5),padding:const EdgeInsets.symmetric(horizontal:8,vertical:8),child:Row(crossAxisAlignment:CrossAxisAlignment.end,children:[
        IconButton(onPressed:_busy?null:()=>_attachmentAction(ChatAction.voice),icon:const Icon(Icons.mic_none_rounded),tooltip:'语音消息'),
        Expanded(child:TextField(controller:_message,focusNode:_inputFocus,onChanged:(_)=>setState((){}),onTapOutside:(_)=>_inputFocus.unfocus(),maxLines:4,minLines:1,
          decoration:const InputDecoration(hintText:'输入文字',fillColor:Colors.white,isDense:true,contentPadding:EdgeInsets.symmetric(horizontal:12,vertical:11),border:OutlineInputBorder(borderSide:BorderSide.none,borderRadius:BorderRadius.all(Radius.circular(7)))))),
        IconButton(onPressed:(){_inputFocus.unfocus();setState((){_emojiOpen=!_emojiOpen;_panelOpen=false;});},icon:const Icon(Icons.emoji_emotions_outlined),tooltip:'表情'),
        if(_message.text.trim().isEmpty)IconButton(onPressed:_busy?null:_togglePanel,icon:Icon(_panelOpen?Icons.remove_circle_outline:Icons.add_circle_outline,size:29),tooltip:'添加附件')
        else IconButton.filled(onPressed:_busy?null:_sendText,icon:const Icon(Icons.send_rounded),tooltip:'发送文本',style:IconButton.styleFrom(backgroundColor:const Color(0xFF159B57))),
      ])),
      if(_panelOpen)AttachmentPanel(onAction:_attachmentAction),
      if(_emojiOpen)Container(color:const Color(0xFFF4F4F4),padding:const EdgeInsets.all(12),child:Wrap(children:[
        for(final emoji in ['😀','😊','😂','👍','❤️','🎉','🙏','👌','😄','🤔','✅','🌹','🔥','🤝','💪','😎'])
          InkWell(onTap:(){_message.text+=emoji;_message.selection=TextSelection.collapsed(offset:_message.text.length);setState((){});},child:Padding(padding:const EdgeInsets.all(10),child:Text(emoji,style:const TextStyle(fontSize:24))))
      ]))
    ])),
  );
  }
}
