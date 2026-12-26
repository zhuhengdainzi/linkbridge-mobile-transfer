import Flutter
import UIKit

final class DocumentInbox: NSObject, UIDocumentInteractionControllerDelegate {
    static let shared = DocumentInbox()
    private var entries = [[String:String]]()
    private var channel: FlutterMethodChannel?
    private var document: UIDocumentInteractionController?
    private weak var presenting: UIViewController?
    func install(_ messenger: FlutterBinaryMessenger) {
        let bridge = FlutterMethodChannel(name: "linkbridge/share", binaryMessenger: messenger)
        channel=bridge
        bridge.setMethodCallHandler { [weak self] call,result in
            if call.method=="open" {
                let arguments=call.arguments as? [String:Any]
                result(self?.open(arguments?["path"] as? String) ?? false)
                return
            }
            guard call.method == "take" else { result(FlutterMethodNotImplemented); return }
            let data=self?.entries ?? []
            self?.entries.removeAll()
            result(data)
        }
    }
    func open(_ path: String?) -> Bool {
        guard let path=path else { return false }
        let url=URL(fileURLWithPath:path).resolvingSymlinksInPath()
        let base=FileManager.default.urls(for:.documentDirectory,in:.userDomainMask)[0]
          .appendingPathComponent("LinkBridge",isDirectory:true).resolvingSymlinksInPath().path+"/"
        guard url.path.hasPrefix(base),FileManager.default.fileExists(atPath:url.path) else { return false }
        let windows=UIApplication.shared.connectedScenes.compactMap{$0 as? UIWindowScene}.flatMap{$0.windows}
        guard var controller=windows.first(where:{$0.isKeyWindow})?.rootViewController else { return false }
        while let next=controller.presentedViewController { controller=next }
        presenting=controller
        let doc=UIDocumentInteractionController(url:url)
        doc.delegate=self
        document=doc
        if doc.presentPreview(animated:true) { return true }
        return doc.presentOpenInMenu(from:CGRect(x:controller.view.bounds.midX,y:controller.view.bounds.midY,width:1,height:1),in:controller.view,animated:true)
    }
    func documentInteractionControllerViewControllerForPreview(_ controller: UIDocumentInteractionController) -> UIViewController {
        return presenting ?? UIViewController()
    }
    func accept(_ url: URL) {
        guard url.isFileURL else { return }
        let granted = url.startAccessingSecurityScopedResource()
        defer { if granted { url.stopAccessingSecurityScopedResource() } }
        do {
            let values=try url.resourceValues(forKeys:[.isRegularFileKey,.fileSizeKey])
            guard values.isRegularFile==true, let size=values.fileSize, size<=512*1024*1024 else { return }
            let root=FileManager.default.urls(for:.cachesDirectory,in:.userDomainMask)[0]
              .appendingPathComponent("LinkBridge/imports/"+UUID().uuidString,isDirectory:true)
            try FileManager.default.createDirectory(at:root,withIntermediateDirectories:true)
            let name=String(url.lastPathComponent.prefix(200))
            guard !name.isEmpty && name != "." && name != ".." else { return }
            let destination=root.appendingPathComponent(name,isDirectory:false)
            try FileManager.default.copyItem(at:url,to:destination)
            entries.append(["path":destination.path,"name":name])
            channel?.invokeMethod("ready",arguments:nil)
        } catch { /* No data is sent on failed import. */ }
    }
}
@main
@objc class AppDelegate: FlutterAppDelegate, FlutterImplicitEngineDelegate {
  override func application(
    _ application: UIApplication,
    didFinishLaunchingWithOptions launchOptions: [UIApplication.LaunchOptionsKey: Any]?
  ) -> Bool {
    return super.application(application, didFinishLaunchingWithOptions: launchOptions)
  }
  func didInitializeImplicitFlutterEngine(_ engineBridge: FlutterImplicitEngineBridge) {
    GeneratedPluginRegistrant.register(with: engineBridge.pluginRegistry)
    DocumentInbox.shared.install(engineBridge.applicationRegistrar.messenger())
  }
  override func application(_ app: UIApplication, open url: URL, options: [UIApplication.OpenURLOptionsKey : Any] = [:]) -> Bool {
    if url.isFileURL { DocumentInbox.shared.accept(url); return true }
    return super.application(app,open:url,options:options)
  }
}
