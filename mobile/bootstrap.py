"""Generate standard Flutter platforms before building, then apply permissions."""
import pathlib, subprocess, xml.etree.ElementTree as ET, plistlib
root=pathlib.Path(__file__).resolve().parent
subprocess.run(['flutter','create','--no-pub','--platforms=android,ios','--org=com.linkbridge','--project-name=linkbridge','.'],cwd=root,check=True)
manifest=root/'android/app/src/main/AndroidManifest.xml'
ET.register_namespace('android','http://schemas.android.com/apk/res/android')
a='{http://schemas.android.com/apk/res/android}'
tree=ET.parse(manifest); el=tree.getroot()
if not any(p.get(a+'name')=='android.permission.INTERNET' for p in el.findall('uses-permission')):
    el.insert(0,ET.Element('uses-permission',{a+'name':'android.permission.INTERNET'}))
tree.write(manifest,encoding='utf-8',xml_declaration=True)
plist=root/'ios/Runner/Info.plist'
with plist.open('rb') as f: data=plistlib.load(f)
data['NSLocalNetworkUsageDescription']='连接同一网络中的已配对电脑，安全传输文字和文件。'
data['CFBundleDisplayName']='LinkBridge'
with plist.open('wb') as f: plistlib.dump(data,f,sort_keys=False)
generated=root/'test/widget_test.dart'
if generated.exists() and 'MyApp' in generated.read_text(): generated.unlink()
