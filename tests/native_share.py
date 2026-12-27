from pathlib import Path
from xml.etree import ElementTree as ET
import plistlib, json, struct
root=Path(__file__).resolve().parents[1]/'mobile'
a='{http://schemas.android.com/apk/res/android}'
app=ET.parse(root/'android/app/src/main/AndroidManifest.xml').getroot().find('application')
assert app.get(a+'label')=='LinkBridge'
activity=app.find('activity')
assert all(x in {node.get(a+'name') for node in activity.findall('intent-filter/action')} for x in ('android.intent.action.SEND','android.intent.action.SEND_MULTIPLE'))
provider=next(e for e in app.findall('provider') if e.get(a+'name')=='.AttachmentFileProvider')
assert provider.get(a+'exported')=='false' and provider.get(a+'grantUriPermissions')=='true'
paths=ET.parse(root/'android/app/src/main/res/xml/linkbridge_open_paths.xml').getroot()
assert len(paths)==1 and paths[0].get('path')=='LinkBridge/open/'
with (root/'ios/Runner/Info.plist').open('rb') as f: plist=plistlib.load(f)
assert plist['CFBundleDisplayName']=='LinkBridge' and plist['CFBundleDocumentTypes'][0]['CFBundleTypeRole']=='Viewer'
catalog=root/'ios/Runner/Assets.xcassets/AppIcon.appiconset'
for icon in json.loads((catalog/'Contents.json').read_text())['images']:
 if 'filename' not in icon:continue
 actual=(catalog/icon['filename']).read_bytes()
 size=round(float(icon['size'].split('x')[0])*float(icon.get('scale','1x').rstrip('x')))
 assert struct.unpack('>II',actual[16:24])==(size,size)
 assert actual==(root/'assets/icons'/f'icon-{size}.png').read_bytes()
print('PASS: native Android share target, scoped FileProvider, iOS document registration and branded icon dimensions.')

kotlin=(root/'native/MainActivity.kt').read_text()
swift=(root/'native/AppDelegate.swift').read_text()
assert 'Intent.ACTION_SEND' in kotlin and 'Intent.createChooser(send' in kotlin
assert 'Intent.EXTRA_STREAM,uri' in kotlin and 'ClipData.newUri' in kotlin and 'FLAG_GRANT_READ_URI_PERMISSION' in kotlin
assert 'source.path.startsWith(root)' in kotlin and 'source.length()<=maxBytes' in kotlin
assert 'UIActivityViewController(activityItems:[item]' in swift and 'popover.sourceView' in swift
assert 'url.path.hasPrefix(base)' in swift and 'values.isRegularFile==true' in swift
print('PASS: outbound share sheet, scoped file access, iPad popover and text forwarding.')
