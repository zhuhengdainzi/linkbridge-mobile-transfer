class TransferItem {
  final String id, kind, direction, text, name, sha256;
  final int size;
  final DateTime time;
  final String? previewSha256;
  final int? durationSeconds;
  final String? senderId,senderName;
  TransferItem.pending(this.id,this.name,this.size)
      : kind='file',direction='phone',text='',sha256='',time=DateTime.now(),
        previewSha256=null,durationSeconds=null,senderId=null,senderName=null;
  Map<String,dynamic> toJson()=>{'id':id,'kind':kind,'direction':direction,'text':text,'name':name,'sha256':sha256,'size':size,'time':time.toIso8601String(),'previewSha256':previewSha256,'durationSeconds':durationSeconds,'senderId':senderId,'senderName':senderName};
  TransferItem.fromJson(Map<String, dynamic> j)
      : id = j['id'] as String,
        kind = j['kind'] as String,
        direction = j['direction'] as String,
        text = j['text'] as String,
        name = j['name'] as String,
        sha256 = j['sha256'] as String,
        size = j['size'] as int,
        time = DateTime.parse(j['time'] as String),
        previewSha256 = j['previewSha256'] as String?,
        durationSeconds = j['durationSeconds'] as int?,
        senderId=j['senderId'] as String?,senderName=j['senderName'] as String?;
}
