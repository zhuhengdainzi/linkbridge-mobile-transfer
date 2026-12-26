import 'dart:convert';
import 'dart:io';
import 'package:geolocator/geolocator.dart';
import 'package:path_provider/path_provider.dart';
import 'attachment_picker.dart';

class ChatExtras {
  static Future<Position> currentPosition() async {
    if (!await Geolocator.isLocationServiceEnabled()) throw const FormatException('请先开启手机定位');
    var permission=await Geolocator.checkPermission();
    if(permission==LocationPermission.denied) permission=await Geolocator.requestPermission();
    if(permission==LocationPermission.denied||permission==LocationPermission.deniedForever) throw const FormatException('未授权定位');
    return Geolocator.getCurrentPosition(locationSettings:const LocationSettings(accuracy:LocationAccuracy.high,timeLimit:Duration(seconds:15)));
  }
  static Future<OutgoingAttachment> _write(String name,String text) async {
    final dir=await (await getTemporaryDirectory()).createTemp('linkbridge-card-');
    final file=await File('${dir.path}/$name').writeAsString(text);
    return OutgoingAttachment(file,name);
  }
  static Future<OutgoingAttachment> location(double latitude,double longitude) {
    if(!latitude.isFinite||!longitude.isFinite||latitude.abs()>90||longitude.abs()>180) throw const FormatException('坐标无效');
    return _write('位置.geojson',jsonEncode({'type':'Feature','geometry':{'type':'Point','coordinates':[longitude,latitude]},'properties':{'name':'分享的位置'}}));
  }
  static String vcardEscape(String value)=>value.replaceAll(r'\',r'\\').replaceAll(';',r'\;').replaceAll(',',r'\,').replaceAll('\r\n',r'\n').replaceAll('\n',r'\n').replaceAll('\r',r'\n');
  static Future<OutgoingAttachment> contact(String name,String phone,String email) {
    name=name.trim();
    if(name.isEmpty||name.length>100||phone.length>100||email.length>200) throw const FormatException('请输入有效的姓名和联系方式');
    final safe=name.replaceAll(RegExp(r'[\\/:*?"<>|\x00-\x1f]'),'_');
    return _write('$safe.vcf','BEGIN:VCARD\r\nVERSION:3.0\r\nFN:${vcardEscape(name)}\r\nN:${vcardEscape(name)};;;;\r\nTEL;TYPE=CELL:${vcardEscape(phone)}\r\nEMAIL:${vcardEscape(email)}\r\nEND:VCARD\r\n');
  }
}
