import 'link_service.dart';

/// UI-facing state of a single transfer. Bytes reaching 100% is not a
/// receipt: [complete] is set only after the transport verifies the result.
/// [waiting] represents a queued transfer or verification phase.
class FileTransferProgress {
  final String label;
  final int transferred,total;
  final bool failed,complete,waiting;
  const FileTransferProgress(this.label,this.transferred,this.total,{
    this.failed=false,this.complete=false,this.waiting=false});
  double? get fraction => complete ? 1 : (total<=0 ? null : (transferred/total).clamp(0.0,1.0).toDouble());
  String get percent => fraction==null ? '' : ' ${(fraction!*100).toStringAsFixed(0)}%';
  bool get inFlight => !failed&&!complete&&!waiting;
  String get displayLabel => inFlight ? label+percent : label;
}
class PendingFile {
  final TransferItem item;
  final String path;
  PendingFile(this.item,this.path);
}
