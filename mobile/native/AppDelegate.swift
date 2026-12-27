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
            if call.method=="shareFile" || call.method=="shareText" {
                let arguments=call.arguments as? [String:Any]
                if call.method=="shareFile" {
                    guard let path=arguments?["path"] as? String,let url=self?.verifiedAttachment(path) else { result(false);return }
                    result(self?.share(url) ?? false)
                } else {
                    guard let text=arguments?["text"] as? String,!text.isEmpty else { result(false); return }
                    result(self?.share(text) ?? false)
                }
                return
            }
            guard call.method == "take" else { result(FlutterMethodNotImplemented); return }
            let data=self?.entries ?? []
            self?.entries.removeAll()
            result(data)
        }
    }
    private func verifiedAttachment(_ path: String) -> URL? {
        let url=URL(fileURLWithPath:path).resolvingSymlinksInPath()
        let base=FileManager.default.urls(for:.documentDirectory,in:.userDomainMask)[0]
          .appendingPathComponent("LinkBridge",isDirectory:true).resolvingSymlinksInPath().path+"/"
        guard url.path.hasPrefix(base),let values=try? url.resourceValues(forKeys:[.isRegularFileKey,.fileSizeKey]),
              values.isRegularFile==true,let size=values.fileSize,size<=512*1024*1024 else { return nil }
        return url
    }
    private func currentController() -> UIViewController? {
        let windows=UIApplication.shared.connectedScenes.compactMap{$0 as? UIWindowScene}.flatMap{$0.windows}
        guard var controller=windows.first(where:{$0.isKeyWindow})?.rootViewController else { return nil }
        while let next=controller.presentedViewController { controller=next }
        return controller
    }
    private func share(_ item: Any) -> Bool {
        guard let controller=currentController(),controller.viewIfLoaded?.window != nil,
              !controller.isBeingDismissed,!controller.isBeingPresented else { return false }
        let activity=UIActivityViewController(activityItems:[item],applicationActivities:nil)
        if let popover=activity.popoverPresentationController {
            popover.sourceView=controller.view
            popover.sourceRect=CGRect(x:controller.view.bounds.midX,y:controller.view.bounds.midY,width:1,height:1)
        }
        controller.present(activity,animated:true)
        return true
    }
    func open(_ path: String?) -> Bool {
        guard let path=path,let url=verifiedAttachment(path),let controller=currentController() else { return false }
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
