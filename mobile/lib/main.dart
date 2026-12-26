import 'dart:async';
import 'dart:io';
import 'dart:convert';
import 'dart:typed_data';
import 'services/chat_extras.dart';
import 'services/media_preview.dart';
import 'widgets/chat_message.dart';
import 'widgets/attachment_panel.dart';
import 'widgets/media_viewer.dart';
import 'widgets/voice_record_dialog.dart';
import 'services/attachment_picker.dart';
import 'package:flutter/material.dart';
import 'package:flutter_secure_storage/flutter_secure_storage.dart';
import 'services/link_service.dart';
import 'services/pairing.dart';
import 'services/connection_router.dart';
import 'scan_page.dart';
import 'services/transfer_actions.dart';
import 'services/update_service.dart';
import 'services/update_download_service.dart';
import 'package:url_launcher/url_launcher.dart';

void main() => runApp(const LinkBridgeApp());

class LinkBridgeApp extends StatelessWidget {
  const LinkBridgeApp({super.key, this.autoCheckUpdates = true});
  final bool autoCheckUpdates;
  @override
  Widget build(BuildContext context) => MaterialApp(
        debugShowCheckedModeBanner: false,
        title: 'LinkBridge',
        theme: ThemeData(colorScheme: ColorScheme.fromSeed(seedColor: const Color(0xFF2766D2)), useMaterial3: true, scaffoldBackgroundColor: const Color(0xFFEEF3F9), inputDecorationTheme: const InputDecorationTheme(filled: true, fillColor: Color(0xFFF4F7FB), border: OutlineInputBorder(borderSide: BorderSide.none, borderRadius: BorderRadius.all(Radius.circular(14))))),
        home: TransferPage(autoCheckUpdates: autoCheckUpdates),
      );
}

class TransferPage extends StatefulWidget {
  const TransferPage({super.key, this.autoCheckUpdates = true});
  final bool autoCheckUpdates;
  @override
  State<TransferPage> createState() => _TransferPageState();
}

class _TransferPageState extends State<TransferPage> with WidgetsBindingObserver {
  final _message = TextEditingController();
  final _inputFocus = FocusNode();
  final _attachments = AttachmentPicker();
  final _storage = const FlutterSecureStorage();
  LinkService? _service;
  Pairing? _remembered;
  bool _connecting = false, _storageDirty = false;
  DateTime _lastHealth = DateTime.fromMillisecondsSinceEpoch(0);
  String _deviceName = '';
  Timer? _timer;
  bool _busy = false, _refreshing = false, _checkingUpdate = false;
  UpdateInfo? _availableUpdate;
  double? _updateProgress;
  String _status = '尚未连接电脑';
  String? _connectionError;
  bool get _connected => _service != null && !_status.startsWith('连接中断');
  String get _route => _service == null ? '' : _service!.isRelayed ? '异地中转' : Pairing.isOverlay(_service!.pairing.uri.host) ? '外网组网' : '局域网直连';
  List<TransferItem> _items = [];
  double? _progress;
  bool _panelOpen=false, _emojiOpen=false;
  final Set<String> _favorites={};
  final Map<String,Future<Uint8List?>> _previewCache={};

  @override
  void initState() {
    super.initState();
    WidgetsBinding.instance.addObserver(this);
    _restore();
    _inputFocus.addListener(() { if(_inputFocus.hasFocus&&mounted&&(_panelOpen||_emojiOpen)) setState((){_panelOpen=false;_emojiOpen=false;}); });
    _restoreFavorites();
    _timer = Timer.periodic(const Duration(seconds: 3), (_) => _refresh());
    if (widget.autoCheckUpdates) WidgetsBinding.instance.addPostFrameCallback((_) {
      if (mounted) _checkUpdate(false);
    });
  }

  @override
  void didChangeAppLifecycleState(AppLifecycleState state) {
    if (state == AppLifecycleState.resumed) _refresh();
  }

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
      if (!manual && _busy) return;
      final download = await showDialog<bool>(
        context: context,
        builder: (context) => AlertDialog(
          title: Text('发现新版本 ${update.version}'),
          content: Text('当前版本 ${UpdateService.currentVersion} · ${(update.size / 1048576).toStringAsFixed(1)} MB\n${Platform.isIOS ? 'App 内下载 IPA，保存到文件后仍需 Sideloadly 签名安装。' : 'App 内下载 APK，保存到文件后由系统确认安装。若签名不同，需要先卸载旧版。'}'),
          actions: [
            TextButton(onPressed: () => Navigator.pop(context, false), child: const Text('稍后')),
            FilledButton(onPressed: () => Navigator.pop(context, true), child: const Text('立即更新')),
          ],
        ),
      );
      if (download == true && mounted) {
        await _downloadUpdate(update);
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

  Future<void> _restore() async {
    try {
      final saved = await _storage.read(key: 'pairing');
      if (saved != null && mounted) {
        _remembered = Pairing.parse(saved);
        setState(() => _status = '已配对 · 正在自动连接');
        await _refresh();
      }
    } catch (_) {
      if (mounted) setState(() => _status = '请重新配对电脑');
    }
  }

  Future<void> _persist(Pairing pairing) async {
    final changed = _remembered?.encoded != pairing.encoded || _storageDirty;
    _remembered = pairing;
    if (changed) {
      try { await _storage.write(key: 'pairing', value: pairing.encoded); _storageDirty = false; }
      catch (_) { _storageDirty = true; }
    }
  }

  Future<void> _connect(String value) async {
    if (_connecting) return;
    final pairing = Pairing.parse(value);
    await _connectPeer(pairing, clearHistory: true);
    await _refresh();
  }

  Future<void> _connectPeer(Pairing pairing, {bool clearHistory = false}) async {
    if (_connecting) return;
    _connecting = true;
    try {
      final peer = await ConnectionRouter.connect(pairing);
      if (!mounted) { peer.service.close(); return; }
      _service?.close();
      _service = peer.service;
      _deviceName = peer.name;
      _lastHealth = DateTime.now();
      await _persist(peer.pairing);
      if (mounted) setState(() {
        if (clearHistory) { _items = []; _previewCache.clear(); }
        _status = '已连接 · $_deviceName';
        _connectionError = null;
      });
    } finally {
      _connecting = false;
    }
  }

  Future<void> _scan() async {
    final value = await Navigator.of(context).push<String>(
      MaterialPageRoute(builder: (_) => const ScanPage()),
    );
    if (value == null || !mounted) return;
    await _task(() => _connect(value), requireConnection: false);
  }

  String _friendlyError(Object e) {
    if (e is HandshakeException) return '加密连接失败。请确认两端版本和电脑身份，必要时重新扫码。';
    if (e is SocketException || e is TimeoutException) return _networkHelp;
    return '操作失败：$e';
  }

  String get _networkHelp => '无法访问电脑。确认电脑保持开机、LinkBridge 正在运行且两端能上网；App 将自动重连。';

  String get _remoteHint {
    if (_remembered == null) return '';
    return '已记住电脑 · 局域网优先，异地自动中转，无需额外 VPN。';
  }

  Future<void> _pair() async {
    final controller = TextEditingController();
    final value = await showDialog<String>(
      context: context,
      builder: (dialog) => AlertDialog(
        title: const Text('配对电脑'),
        content: Column(mainAxisSize: MainAxisSize.min, crossAxisAlignment: CrossAxisAlignment.start, children: [
          const Text('在电脑端复制配对链接，再粘贴到这里。只有分享给可信设备才能保护数据。'),
          const SizedBox(height: 12),
          TextField(controller: controller, maxLines: 4, obscureText: false, decoration: const InputDecoration(border: OutlineInputBorder(), labelText: '配对链接')),
        ]),
        actions: [
          TextButton(onPressed: () => Navigator.pop(dialog), child: const Text('取消')),
          FilledButton(onPressed: () => Navigator.pop(dialog, controller.text), child: const Text('连接')),
        ],
      ),
    );
    controller.dispose();
    if (value == null || !mounted) return;
    await _task(() => _connect(value), requireConnection: false);
  }

  Future<void> _refresh({bool forceHealth = false}) async {
    if (_refreshing || _connecting || _busy || !mounted) return;
    _refreshing = true;
    LinkService? service = _service;
    try {
      if (service == null && _remembered != null) {
        setState(() => _status = '已配对 · 正在自动连接');
        await _connectPeer(_remembered!);
        service = _service;
      }
      if (service == null || !mounted) return;
      // Bound disconnected Wi-Fi polling so the next retry reaches the mesh quickly.
      final data = await service.items().timeout(const Duration(seconds: 6));
      if (mounted && identical(service, _service)) {
        setState(() {
          _items = data;
          _status = '已连接 · $_deviceName';
          _connectionError = null;
        });
      }
      if (mounted && identical(service, _service) &&
          (forceHealth || DateTime.now().difference(_lastHealth) > const Duration(seconds: 15))) {
        final info = await service.healthDetails().timeout(const Duration(seconds: 5));
        _lastHealth = DateTime.now();
        // When Wi-Fi returns, prefer direct transfer instead of consuming quota.
        // Keep the working relay until another authenticated route succeeds.
        if (service.isRelayed && mounted && identical(service, _service) && _remembered != null) {
          try {
            final direct = await ConnectionRouter.connect(_remembered!, allowRelay:false);
            if (mounted && !_busy && identical(service, _service)) {
              _service = direct.service; _deviceName = direct.name; service.close();
              service = direct.service;
              await _persist(direct.pairing);
              if (mounted) setState(() => _status = '已连接 · $_deviceName');
            } else { direct.service.close(); }
          } catch (_) { /* The working relay remains in use. */ }
        }
        if (mounted && identical(service, _service) && _remembered != null) {
          final updated = _remembered!.withAddresses(info.addresses);
          final changed = updated.encoded != _remembered!.encoded;
          await _persist(updated);
          if (changed && mounted) setState(() {});
        }
      }
    } catch (e) {
      if (mounted && !_busy && identical(service, _service)) {
        _service?.close();
        _service = null;
        setState(() {
          _status = '连接中断，正在自动重连…';
          _connectionError = _friendlyError(e);
        });
      }
    } finally {
      _refreshing = false;
    }
  }

  Future<void> _task(Future<void> Function() action, {bool requireConnection = true}) async {
    if (_busy || _connecting) return;
    if (requireConnection && _service == null) {
      if (_remembered == null) { await _scan(); }
      else { await _refresh(); }
      if (_service == null) return;
    }
    setState(() { _busy = true; _progress = null; });
    try { await action(); }
    catch (e) {
      if (mounted) {
        final message = _friendlyError(e);
        if (!requireConnection) setState(() => _connectionError = message);
        ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(message)));
      }
    } finally {
      if (mounted) {
        setState(() { _busy = false; _progress = null; });
        if (requireConnection) await _refresh();
      }
    }
  }

  void _showProgress(int count, int total) {
    if (mounted) setState(() => _progress = total == 0 ? 1 : (count / total).clamp(0.0, 1.0).toDouble());
  }

  Future<void> _sendText() async {
    _inputFocus.unfocus();
    await _task(() async {
      await _service!.sendText(_message.text);
      _message.clear();
    });
  }

  Future<void> _restoreFavorites() async {
    try {
      final saved=await _storage.read(key:'favorites-v1');
      if(saved!=null&&mounted)setState(()=>_favorites.addAll((jsonDecode(saved) as List).whereType<String>()));
    }catch(_){}
  }
  Future<void> _toggleFavorite(TransferItem item) async {
    setState((){if(!_favorites.add(item.id))_favorites.remove(item.id);});
    try{await _storage.write(key:'favorites-v1',value:jsonEncode(_favorites.toList()));}catch(_){}
  }
  Future<Uint8List?>? _preview(TransferItem item) {
    final hash=item.previewSha256;
    if(hash==null||_service==null)return null;
    final key='${item.id}:$hash';
    if(_previewCache.length>200)_previewCache.clear();
    return _previewCache.putIfAbsent(key,() async {
      try{return await _service!.receivePreview(item);}catch(_){
        _previewCache.remove(key);return null;
      }
    });
  }
  Future<void> _sendAttachments(List<OutgoingAttachment> picked) async {
    if(picked.isEmpty)return;
    await _task(() async {
      for(final a in picked) {
        final service=_service!;
        final item=await service.sendFile(a.file,a.name,_showProgress);
        final thumb=await MediaPreview.generate(a.file,a.name);
        if(thumb!=null) {
          try {await service.sendPreview(item,thumb.bytes,thumb.duration);} catch(_) { /* Original file still delivered. */ }
        }
      }
    });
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
          final name=TextEditingController(),phone=TextEditingController(),email=TextEditingController();
          try {
            final send=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(title:const Text('发送个人名片'),
              content:SingleChildScrollView(child:Column(mainAxisSize:MainAxisSize.min,children:[
                TextField(controller:name,decoration:const InputDecoration(labelText:'姓名')),
                const SizedBox(height:8),TextField(controller:phone,keyboardType:TextInputType.phone,decoration:const InputDecoration(labelText:'电话')),
                const SizedBox(height:8),TextField(controller:email,keyboardType:TextInputType.emailAddress,decoration:const InputDecoration(labelText:'邮箱')),
              ])),actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('取消')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('发送'))]));
            if(send==true&&mounted)await _sendAttachments([await ChatExtras.contact(name.text,phone.text,email.text)]);
          } finally {name.dispose();phone.dispose();email.dispose();}
          break;
        case ChatAction.favorites:
          final favorites=_items.where((i)=>_favorites.contains(i.id)).toList();
          final chosen=await showModalBottomSheet<TransferItem>(context:context,isScrollControlled:true,builder:(ctx)=>SafeArea(child:SizedBox(height:MediaQuery.sizeOf(ctx).height*.55,child:Column(children:[
            const Padding(padding:EdgeInsets.all(16),child:Text('收藏 · 点击重发',style:TextStyle(fontSize:18,fontWeight:FontWeight.bold))),
            Expanded(child:favorites.isEmpty?const Center(child:Text('长按消息可收藏')):ListView.builder(itemCount:favorites.length,itemBuilder:(_,i)=>ListTile(title:Text(favorites[i].kind=='file'?favorites[i].name:favorites[i].text,maxLines:2,overflow:TextOverflow.ellipsis),onTap:()=>Navigator.pop(ctx,favorites[i]))))
          ]))));
          if(chosen!=null&&mounted) {
            if(chosen.kind!='file'){await _task(()=>_service!.sendText(chosen.text));}
            else {await _task(() async{final f=await _service!.receiveFile(chosen,_showProgress);final result=await _service!.sendFile(f,chosen.name,_showProgress);final thumbnail=await _service!.receivePreview(chosen);if(thumbnail!=null)await _service!.sendPreview(result,thumbnail,chosen.durationSeconds);});}
          }break;
      }
    }catch(e){if(mounted)ScaffoldMessenger.of(context).showSnackBar(SnackBar(content:Text(_friendlyError(e))));}
  }
  Future<void> _messageMenu(TransferItem item) async {
    final action=await showModalBottomSheet<String>(context:context,builder:(ctx)=>SafeArea(child:Column(mainAxisSize:MainAxisSize.min,children:[
      ListTile(leading:Icon(_favorites.contains(item.id)?Icons.star:Icons.star_border),title:Text(_favorites.contains(item.id)?'取消收藏':'收藏'),onTap:()=>Navigator.pop(ctx,'favorite')),
      if(item.kind=='file')ListTile(leading:const Icon(Icons.download),title:const Text('保存原文件'),onTap:()=>Navigator.pop(ctx,'save'))
      else ListTile(leading:const Icon(Icons.copy),title:const Text('复制文字'),onTap:()=>Navigator.pop(ctx,'copy')),
    ])));
    if(!mounted||action==null)return;
    if(action=='favorite')await _toggleFavorite(item);
    if(action=='copy')await TransferActions.copyText(item.text);
    if(action=='save')await _openFile(item,saveOnly:true);
  }
  Future<void> _openFile(TransferItem item,{bool saveOnly=false}) => _task(() async {
    final file = await _service!.receiveFile(item, _showProgress);
    if (!mounted) return;
    final kind=MediaPreview.kind(item.name);
    if(!saveOnly&&(kind==ChatMediaKind.image||kind==ChatMediaKind.video||kind==ChatMediaKind.audio)){
      await Navigator.of(context).push(MaterialPageRoute(builder:(_)=>MediaViewer(file:file,name:item.name,kind:kind)));
      return;
    }
    if(!saveOnly&&kind==ChatMediaKind.location&&item.size<=4096){
      final data=jsonDecode(await file.readAsString()) as Map;
      final coordinates=(data['geometry'] as Map)['coordinates'] as List;
      final lon=(coordinates[0] as num).toDouble();final lat=(coordinates[1] as num).toDouble();
      if(!lat.isFinite||!lon.isFinite||lat.abs()>90||lon.abs()>180)throw const FormatException('无效的位置文件');
      if(!mounted)return;
      final open=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(title:const Text('分享的位置'),content:Text('$lat, $lon'),
        actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('保存文件')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('在地图中打开'))]));
      if(open==true){await launchUrl(Uri.https('maps.google.com','/maps',{'q':'$lat,$lon'}),mode:LaunchMode.externalApplication);return;}
      if(open==null)return;
    }
    if(!saveOnly&&kind==ChatMediaKind.contact&&item.size<=8192){
      final card=await file.readAsString();if(!mounted)return;
      final save=await showDialog<bool>(context:context,builder:(ctx)=>AlertDialog(title:const Text('个人名片'),content:SelectableText(card),
        actions:[TextButton(onPressed:()=>Navigator.pop(ctx,false),child:const Text('关闭')),FilledButton(onPressed:()=>Navigator.pop(ctx,true),child:const Text('保存名片'))]));
      if(save!=true)return;
    }
    final saved = await TransferActions.saveToFolder(file.path);
    if (!mounted) return;
    ScaffoldMessenger.of(context).showSnackBar(SnackBar(content: Text(saved ? '文件已保存到你选择的文件夹' : '已取消保存')));
  });

  @override
  void dispose() {
    WidgetsBinding.instance.removeObserver(this);
    _timer?.cancel();
    _inputFocus.dispose();
    _service?.close();
    _message.dispose();
    super.dispose();
  }

  @override
  Widget build(BuildContext context) => Scaffold(
    appBar: AppBar(
      backgroundColor: const Color(0xFF173B68), foregroundColor: Colors.white,
      title: const Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
        Text('LinkBridge', style: TextStyle(fontWeight: FontWeight.bold, fontSize: 23)),
        Text('手机 ↔ 电脑', style: TextStyle(fontSize: 12, color: Color(0xFFC3D9F4))),
      ]),
      actions: [
        IconButton(onPressed: _busy ? null : _scan, icon: const Icon(Icons.qr_code_scanner), tooltip: '扫码连接'),
        IconButton(onPressed: () => _refresh(forceHealth: true), icon: const Icon(Icons.refresh), tooltip: '刷新'),
        IconButton(onPressed: _checkingUpdate ? null : () => _checkUpdate(true), icon: Icon(_availableUpdate == null ? Icons.system_update_alt : Icons.new_releases), tooltip: '检查更新'),
      ],
    ),
    body: SafeArea(child: Column(children: [
      if(!_connected) Padding(padding: const EdgeInsets.fromLTRB(16, 16, 16, 8), child: Card(
        elevation: 0, margin: EdgeInsets.zero, color: Colors.white,
        shape: RoundedRectangleBorder(borderRadius: BorderRadius.circular(20)),
        child: Padding(padding: const EdgeInsets.all(18), child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
          Row(children: [
            Container(padding: const EdgeInsets.all(12), decoration: BoxDecoration(color: const Color(0xFFE5EEFF), borderRadius: BorderRadius.circular(14)),
              child: Icon(_connected ? Icons.devices : Icons.link_off, color: const Color(0xFF2766D2))),
            const SizedBox(width: 12),
            Expanded(child: Column(crossAxisAlignment: CrossAxisAlignment.start, children: [
              Text(_status, style: const TextStyle(fontSize: 17, fontWeight: FontWeight.bold)),
              const SizedBox(height: 3),
              Text(_connected ? '$_route · HTTPS 加密' : _remembered != null ? '已记住电脑，在线后自动连接' : '扫码即可建立安全连接', style: const TextStyle(fontSize: 12, color: Color(0xFF64748B))),
            ])),
            Container(width: 9, height: 9, decoration: BoxDecoration(color: _connected ? const Color(0xFF22A06B) : const Color(0xFFFFAE48), shape: BoxShape.circle)),
          ]),
          if (_remembered != null) Padding(padding: const EdgeInsets.only(top: 8), child: Text(_remoteHint, style: const TextStyle(fontSize: 11, color: Color(0xFF64748B)))),
          if (_connectionError != null) Padding(padding: const EdgeInsets.only(top: 12), child: Text(_connectionError!, style: const TextStyle(color: Color(0xFFB33A39), fontSize: 12))),
          const SizedBox(height: 14),
          Row(children: [
            Expanded(child: FilledButton.icon(onPressed: _busy ? null : _scan, icon: const Icon(Icons.qr_code_scanner), label: const Text('扫码连接'))),
            const SizedBox(width: 10),
            OutlinedButton(onPressed: _busy ? null : _pair, child: const Text('手动配对')),
          ]),
        ])),
      )),
      if (_updateProgress != null) Padding(padding: const EdgeInsets.fromLTRB(16, 4, 16, 6), child: Column(children: [
        Text('正在下载新版 ${(_updateProgress! * 100).toStringAsFixed(0)}%'),
        LinearProgressIndicator(value: _updateProgress),
      ])),
      if (_availableUpdate != null && _updateProgress == null) TextButton.icon(onPressed: _checkingUpdate ? null : () => _checkUpdate(true), icon: const Icon(Icons.system_update_alt), label: Text('发现新版本 ${_availableUpdate!.version} · 下载新版')),
      if (_busy || _connecting) LinearProgressIndicator(value: _progress),
      if(_connected) Container(color:Colors.white,padding:const EdgeInsets.symmetric(horizontal:16,vertical:7),child:Row(children:[
        const Icon(Icons.circle,size:8,color:Color(0xFF23A36D)),const SizedBox(width:7),
        Expanded(child:Text('$_deviceName · $_route · 已加密',style:const TextStyle(fontSize:12,color:Color(0xFF626262)),overflow:TextOverflow.ellipsis)),
        TextButton(onPressed:_busy?null:_pair,child:const Text('配对设置',style:TextStyle(fontSize:12)))
      ])),
      Expanded(child: Container(color: const Color(0xFFECECEC),child:_items.isEmpty
        ? Center(child:Column(mainAxisSize:MainAxisSize.min,children:[
          Icon(Icons.swap_horiz_rounded,size:42,color:Colors.grey.shade500),const SizedBox(height:12),
          Text(_connected?'还没有传输记录':'连接后开始互传',style:const TextStyle(color:Color(0xFF777777))),
        ]))
        : ListView.builder(reverse:true,keyboardDismissBehavior:ScrollViewKeyboardDismissBehavior.onDrag,
            padding:const EdgeInsets.fromLTRB(12,8,12,10),itemCount:_items.length,itemBuilder:(context,index){
              final x=_items[index];
              final stamp=index==_items.length-1||x.time.difference(_items[index+1].time).abs()>const Duration(minutes:5);
              final t=x.time.toLocal();
              return Column(children:[
                if(stamp)Padding(padding:const EdgeInsets.symmetric(vertical:9),child:Text('${t.month}/${t.day}  ${t.hour.toString().padLeft(2,'0')}:${t.minute.toString().padLeft(2,'0')}',style:const TextStyle(color:Color(0xFF929292),fontSize:11))),
                ChatMessage(key:ValueKey(x.id),item:x,preview:_preview(x),favorite:_favorites.contains(x.id),onOpen:()=>_openFile(x),onMenu:()=>_messageMenu(x))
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
