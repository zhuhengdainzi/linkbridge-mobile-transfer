import Flutter
import UIKit

class SceneDelegate: FlutterSceneDelegate {
    override func scene(_ scene: UIScene, willConnectTo session: UISceneSession, options connectionOptions: UIScene.ConnectionOptions) {
        super.scene(scene,willConnectTo:session,options:connectionOptions)
        for context in connectionOptions.urlContexts where context.url.isFileURL { DocumentInbox.shared.accept(context.url) }
    }
    override func scene(_ scene: UIScene, openURLContexts URLContexts: Set<UIOpenURLContext>) {
        for context in URLContexts where context.url.isFileURL { DocumentInbox.shared.accept(context.url) }
        let others=Set(URLContexts.filter{ !$0.url.isFileURL })
        if !others.isEmpty { super.scene(scene,openURLContexts:others) }
    }
}
