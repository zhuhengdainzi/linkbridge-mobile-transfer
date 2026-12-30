"""Static structural regression for the WPF chat view. WPF compiler separately validates the XAML."""
from pathlib import Path
from xml.etree import ElementTree as ET
root = Path(__file__).resolve().parents[1]
ns = {"w": "http://schemas.microsoft.com/winfx/2006/xaml/presentation"}
x = "{http://schemas.microsoft.com/winfx/2006/xaml}"
tree = ET.parse(root / "desktop/LinkBridge.Windows/MainWindow.xaml")
boxes = tree.findall(".//w:DataTemplate//w:TextBox", ns)
assert len(boxes) == 1
box = boxes[0]
assert box.attrib["IsReadOnly"] == "True"
assert box.attrib["Text"] == "{Binding Content, Mode=OneWay}"
assert box.attrib["TextWrapping"] == "Wrap"
assert not any(button.get("Click") == "CopyText" for button in tree.findall(".//w:Button", ns))
assert any(button.get("Click") == "SaveFile" for button in tree.findall(".//w:Button", ns))
triggers = tree.findall(".//w:DataTemplate.Triggers/w:DataTrigger", ns)
outgoing = next(t for t in triggers if t.get("Binding") == "{Binding IsOutgoing}")
assert any(s.get("Property") == "Background" and s.get("Value") == "#95EC69" for s in outgoing)
assert any(s.get("Property") == "HorizontalAlignment" and s.get("Value") == "Right" for s in outgoing)
print("Windows selectable chat and directional bubble structural checks passed.")
# Original shell palette; only the chat area uses green.
assert tree.getroot().get("Background") == "#EEF3F9"
assert tree.getroot().get("Foreground") == "#18334C"
assert any(b.get("Background") == "#173B68" for b in tree.findall(".//w:Border", ns))
assert any(b.get("Background") == "#EDF5FF" for b in tree.findall(".//w:Border", ns))
assert any(b.get("Background") == "#E2ECF7" for b in tree.findall(".//w:Border", ns))
history = next(b for b in tree.findall(".//w:ListView", ns) if b.get(x+"Name") == "History")
assert history.get("Background") == "#ECECEC"
print("Original shell palette and chat-only green palette verified.")

assert any(b.get("Click")=="OpenMedia" for b in tree.findall(".//w:Button",ns))
assert any(b.get("Click")=="ToggleAttachmentPanel" for b in tree.findall(".//w:Button",ns))
assert len([b for b in tree.findall(".//w:Button",ns) if b.get("Click")=="AttachmentAction"])==8
print("Media preview, file cards and attachment panel present.")

assert any(b.get("Value")=="{Binding ProgressValue, Mode=OneWay}" for b in tree.findall(".//w:ProgressBar",ns))
assert any(t.get("Binding")=="{Binding HasProgress}" for t in triggers)
print("File-local progress bar and progress visibility verified.")
assert tree.getroot().get("AllowDrop") == "True"
assert tree.getroot().get("PreviewDrop") == "OnFileDrop"
assert all(any(b.get("Click")==handler for b in tree.findall(".//w:Button",ns)) for handler in ["DeleteRecord","ClearRecords","ShowAbout"])
about=ET.parse(root/"desktop/LinkBridge.Windows/AboutWindow.xaml")
assert "zhuhengdianzi@gmail.com" in ET.tostring(about.getroot(),encoding="unicode")
print("Window drag/drop, chat deletion and branded About controls verified.")

assert any(m.get('Click')=='OpenFileLocation' and m.get('Header')=='打开文件所在位置' for m in tree.findall('.//w:MenuItem',ns))
print('PASS: file context menu opens file location.')

assert any(x.get('{http://schemas.microsoft.com/winfx/2006/xaml}Name')=='Phones' for x in tree.findall('.//w:ListBox',ns))
assert all(any(b.get('Click')==handler for b in tree.findall('.//w:Button',ns)) for handler in ['RenamePhone','SendGroup'])
print('PASS: independent phone selector, nicknames and explicit group send entry.')

assert all(any(b.get('Click')==handler for b in tree.findall('.//w:Button',ns)) for handler in ['CreateGroup','ManageGroup','CategorizePhone'])
assert tree.findall('.//w:ListBox.GroupStyle',ns)
print('PASS: grouped avatar contact list and persistent group management controls.')

assert any(b.get("PreviewKeyDown")=="OnChatPreviewKeyDown" for b in tree.findall(".//w:Border",ns))
paste=ET.parse(root/"desktop/LinkBridge.Windows/PasteConfirmationWindow.xaml")
assert any(b.get("Click")=="Confirm" for b in paste.findall(".//w:Button",ns))
assert any(b.get("IsCancel")=="True" for b in paste.findall(".//w:Button",ns))
viewer=ET.parse(root/"desktop/LinkBridge.Windows/ImageViewerWindow.xaml")
assert viewer.findall(".//w:ScrollViewer[@PreviewMouseWheel='OnWheel']",ns)
assert all(any(b.get("Click")==handler for b in viewer.findall(".//w:Button",ns)) for handler in ["PreviousClick","NextClick","FitClick","ActualClick","ZoomIn","ZoomOut","SaveOriginal","OpenOriginal","CloseClick"])
print("PASS: chat file paste confirmation and dedicated original-image viewer controls.")

assert any(b.get("Click")=="RestoreArchivedChats" for b in tree.findall(".//w:Button",ns))
cs=(root/"desktop/LinkBridge.Windows/MainWindow.xaml.cs").read_text()
assert 'Add("移出会话列表（归档）",ArchivePhone)' in cs
assert 'MessageBoxResult.No)!=MessageBoxResult.Yes' in cs and 'service.Phones.Archive(phone.Id)' in cs
assert 'phones.Where(p=>!p.Archived)' in cs
assert 'if (known.Add(next.Item.Id)) {rows.Insert(i, MakeRow(store,next.Item,next.Progress,next.Pending));follow=true;}' in cs
assert 'ReferenceEquals(CurrentStore,store)' in cs and 'ScrollToEnd()' in cs
media=(root/"desktop/LinkBridge.Windows/MediaPreviewService.cs").read_text()
assert 'Key.F11' in media and 'Key.Escape' in media and 'ToggleFullscreen' in media
print("PASS: offline archive and restore controls, new-row-only scroll, fullscreen preview structural checks.")

toast=next(b for b in tree.findall(".//w:Border",ns) if b.get(x+"Name")=="ConnectionToast")
assert toast.get("HorizontalAlignment")=="Center" and toast.get("VerticalAlignment")=="Center"
assert toast.get("IsHitTestVisible")=="False" and toast.get("Focusable")=="False" and toast.get("Visibility")=="Collapsed"
assert any(b.get(x+"Name")=="ChatConnectionStatus" for b in tree.findall(".//w:TextBlock",ns))
assert "new(){Interval=ConnectionNoticeTracker.DisplayDuration}" in cs and "connectionToastTimer.Tick+=(_,_)=>HideConnectionToast()" in cs
assert "presenceNotices.Observe" in cs and "OfflineAvailabilityFor(entry.Id)" in cs
print("PASS: persistent checked connection state and centered, non-interactive five-second notice.")
