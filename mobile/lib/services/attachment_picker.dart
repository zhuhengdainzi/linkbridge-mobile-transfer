import 'dart:io';
import 'package:file_picker/file_picker.dart';
import 'package:image_picker/image_picker.dart';

enum AttachmentSource { camera, photos, files }

class OutgoingAttachment {
  final File file;
  final String name;
  const OutgoingAttachment(this.file, this.name);
}

/// Camera/photos use system pickers; files retain the original name and path.
class AttachmentPicker {
  final ImagePicker _images;
  AttachmentPicker({ImagePicker? images}) : _images = images ?? ImagePicker();

  Future<List<OutgoingAttachment>> pick(AttachmentSource source) async {
    if (source == AttachmentSource.files) {
      final picked = await FilePicker.platform.pickFiles(
        withData: false, allowMultiple: true,
      );
      if (picked == null) return [];
      return picked.files.map((file) {
        if (file.path == null) throw const FileSystemException('无法读取文件路径');
        return OutgoingAttachment(File(file.path!), file.name);
      }).toList();
    }
    if (source == AttachmentSource.camera) {
      final picked = await _images.pickImage(source: ImageSource.camera);
      return picked == null ? [] : [OutgoingAttachment(File(picked.path), picked.name)];
    }
    final picked = await _images.pickMultiImage();
    return picked.map((image) => OutgoingAttachment(File(image.path), image.name)).toList();
  }
}
