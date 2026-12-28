import 'dart:convert';
import 'dart:io';
import 'package:url_launcher/url_launcher.dart';

/// Validated GeoJSON point. No geocoding, map tiles, or network requests are
/// made while decoding/viewing a local card. Only explicit navigation opens a
/// user's map app with the coordinates.
class SharedLocation {
  const SharedLocation._(this.latitude,this.longitude,this.name);
  static const maxBytes=4096;
  final double latitude,longitude;
  final String name;
  String get coordinates => '${latitude.toStringAsFixed(6)}, ${longitude.toStringAsFixed(6)}';
  String get _preciseCoordinates => '$latitude,$longitude';

  factory SharedLocation.parse(String text) {
    if(text.length>maxBytes||utf8.encode(text).length>maxBytes)throw const FormatException('位置文件过大');
    try {
      final raw=jsonDecode(text);
      if(raw is! Map||raw['type']!='Feature')throw const FormatException();
      final geometry=raw['geometry'];
      if(geometry is! Map||geometry['type']!='Point')throw const FormatException();
      final c=geometry['coordinates'];
      if(c is! List||c.length<2||c[0] is! num||c[1] is! num)throw const FormatException();
      final lon=(c[0] as num).toDouble(),lat=(c[1] as num).toDouble();
      if(!lat.isFinite||!lon.isFinite||lat.abs()>90||lon.abs()>180)throw const FormatException();
      final props=raw['properties'];
      final candidate=props is Map?props['name']:null;
      // Names are presentation-only; never interpreted as markup or URL.
      final clean=candidate is String?candidate.replaceAll(RegExp(r'[\x00-\x1f\x7f\u202a-\u202e\u2066-\u2069]'),' ').trim():'';
      final name=clean.isEmpty?'分享的位置':String.fromCharCodes(clean.runes.take(120));
      return SharedLocation._(lat,lon,name);
    } catch (_) {
      throw const FormatException('无效的位置文件，仅支持有效的 GeoJSON Point 坐标');
    }
  }

  static Future<SharedLocation> read(File file) async {
    // Bound the actual read even if a corrupt or replaced file disagrees with
    // its message metadata. A file growing after stat cannot exhaust memory.
    final input=await file.open();
    try {
      final bytes=await input.read(maxBytes+1);
      if(bytes.length>maxBytes)throw const FormatException('位置文件过大');
      return SharedLocation.parse(utf8.decode(bytes));
    } finally {await input.close();}
  }

  Uri appleMaps({bool directions=false})=>Uri.https('maps.apple.com','/',directions
    ?{'daddr':_preciseCoordinates}
    :{'ll':_preciseCoordinates,'q':name});
  Uri androidMap()=>Uri.parse('geo:0,0?q=${Uri.encodeComponent("$_preciseCoordinates($name)")}');
  Uri googleMaps({bool directions=false})=>Uri.https('www.google.com',directions?'/maps/dir/':'/maps/search/',
    directions?{'api':'1','destination':_preciseCoordinates}:{'api':'1','query':_preciseCoordinates});

  Future<bool> openMap({required bool directions}) async {
    final choices=Platform.isIOS?<Uri>[appleMaps(directions:directions),googleMaps(directions:directions)]:
      <Uri>[if(!directions&&Platform.isAndroid)androidMap(),googleMaps(directions:directions)];
    for(final uri in choices){
      try {if(await launchUrl(uri,mode:LaunchMode.externalApplication))return true;}
      catch(_) {/* Try the supported HTTPS fallback. */}
    }
    return false;
  }
}
