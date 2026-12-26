import 'link_service.dart';

class FileTransferProgress {
  final String label;
  final int transferred,total;
  final bool failed,complete;
  const FileTransferProgress(this.label,this.transferred,this.total,{this.failed=false,this.complete=false});
  double? get fraction => total<=0 ? (complete ? 1 : null) : (transferred/total).clamp(0.0,1.0).toDouble();
  String get percent => fraction==null ? '' : ' ${(fraction!*100).toStringAsFixed(0)}%';
}
class PendingFile {
  final TransferItem item;
  final String path;
  PendingFile(this.item,this.path);
}
