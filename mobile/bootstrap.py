"""Generate standard Flutter platforms before building, then apply permissions."""
import pathlib, subprocess, xml.etree.ElementTree as ET, plistlib
root=pathlib.Path(__file__).resolve().parent
subprocess.run(['flutter','create','--no-pub','--platforms=android,ios','--org=com.linkbridge','--project-name=linkbridge','.'],cwd=root,check=True)
manifest=root/'android/app/src/main/AndroidManifest.xml'
ET.register_namespace('android','http://schemas.android.com/apk/res/android')
a='{http://schemas.android.com/apk/res/android}'
tree=ET.parse(manifest); el=tree.getroot()
for permission in ('android.permission.INTERNET', 'android.permission.CAMERA', 'android.permission.RECORD_AUDIO', 'android.permission.ACCESS_FINE_LOCATION', 'android.permission.ACCESS_COARSE_LOCATION'):
    if not any(p.get(a+'name')==permission for p in el.findall('uses-permission')):
        el.insert(0,ET.Element('uses-permission',{a+'name':permission}))
tree.write(manifest,encoding='utf-8',xml_declaration=True)
plist=root/'ios/Runner/Info.plist'
with plist.open('rb') as f: data=plistlib.load(f)
data['NSLocalNetworkUsageDescription']='连接同一网络中的已配对电脑，安全传输文字和文件。'
data['CFBundleDisplayName']='LinkBridge'
data['NSCameraUsageDescription']='扫描配对二维码或拍摄需要发送的照片。'
data['NSPhotoLibraryUsageDescription']='选择你想发送到已配对电脑的照片和视频。'
data['NSMicrophoneUsageDescription']='仅在你主动录制语音或视频时使用麦克风。'
data['NSLocationWhenInUseUsageDescription']='仅在你主动选择分享位置时获取当前位置。'
with plist.open('wb') as f: plistlib.dump(data,f,sort_keys=False)
generated=root/'test/widget_test.dart'
if generated.exists() and 'MyApp' in generated.read_text(): generated.unlink()

# Branded launcher icons, generated from one master and sized in advance.
import json, shutil
for density,size in {'mdpi':48,'hdpi':72,'xhdpi':96,'xxhdpi':144,'xxxhdpi':192}.items():
    target=root/'android/app/src/main/res'/f'mipmap-{density}'/'ic_launcher.png'
    shutil.copyfile(root/'assets/icons'/f'icon-{size}.png',target)
catalog=root/'ios/Runner/Assets.xcassets/AppIcon.appiconset'
for item in json.loads((catalog/'Contents.json').read_text())['images']:
    if 'filename' not in item: continue
    size=round(float(item['size'].split('x')[0])*float(item.get('scale','1x').rstrip('x')))
    shutil.copyfile(root/'assets/icons'/f'icon-{size}.png',catalog/item['filename'])

# Register user-invoked native document sharing/receiving without any broad storage permission.
tree=ET.parse(manifest)
app=tree.getroot().find('application')
app.set(a+'label','LinkBridge')
activity=app.find('activity')
for action in ('android.intent.action.SEND','android.intent.action.SEND_MULTIPLE'):
    if any(element.get(a+'name')==action for element in activity.findall('intent-filter/action')):continue
    node=ET.SubElement(activity,'intent-filter')
    ET.SubElement(node,'action',{a+'name':action})
    ET.SubElement(node,'category',{a+'name':'android.intent.category.DEFAULT'})
    ET.SubElement(node,'data',{a+'mimeType':'*/*'})
if not any(provider.get(a+'name')=='.AttachmentFileProvider' for provider in app.findall('provider')):
    provider=ET.SubElement(app,'provider',{a+'name':'.AttachmentFileProvider',a+'authorities':'${applicationId}.attachment',a+'exported':'false',a+'grantUriPermissions':'true'})
    ET.SubElement(provider,'meta-data',{a+'name':'android.support.FILE_PROVIDER_PATHS',a+'resource':'@xml/linkbridge_open_paths'})
xml_dir=root/'android/app/src/main/res/xml'
xml_dir.mkdir(exist_ok=True)
(xml_dir/'linkbridge_open_paths.xml').write_text('<paths><cache-path name="preview" path="LinkBridge/open/" /></paths>')
tree.write(manifest,encoding='utf-8',xml_declaration=True)
shutil.copyfile(root/'native/MainActivity.kt',root/'android/app/src/main/kotlin/com/linkbridge/linkbridge/MainActivity.kt')
shutil.copyfile(root/'native/AppDelegate.swift',root/'ios/Runner/AppDelegate.swift')
shutil.copyfile(root/'native/SceneDelegate.swift',root/'ios/Runner/SceneDelegate.swift')
with plist.open('rb') as f: data=plistlib.load(f)
data['CFBundleDocumentTypes']=[{'CFBundleTypeName':'LinkBridge 文件','CFBundleTypeRole':'Viewer','LSHandlerRank':'Alternate','LSItemContentTypes':['public.data','public.content']}]
data['LSSupportsOpeningDocumentsInPlace']=False
with plist.open('wb') as f: plistlib.dump(data,f,sort_keys=False)
