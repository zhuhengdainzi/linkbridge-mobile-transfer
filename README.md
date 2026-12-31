# LinkBridge 0.1.0 — 手机与 Windows 双向传输
第一版验证目标：Windows 电脑端与 iPhone/Android 手机双向发送文本、JSON 和文件。局域网使用电脑局域网 IP，外网使用用户自己的 Tailscale 组网 IP。无需专门购买公网服务器。电脑必须保持开机运行，手机端前台定期刷新。

## 如何使用
1. Windows x64 运行 LinkBridge.Windows.exe。若 Windows 防火墙提示，仅允许你信任的局域网或 Tailscale 网络，不要启用公网路由器端口映射。
2. 同一 Wi-Fi 选电脑 IPv4 地址，外网请先在电脑和手机各自安装官方 Tailscale 并登录同一可信 Tailnet；选电脑的 100.x 地址（找不到可手工输入）。Tailscale 是独立第三方服务，请遵守其个人计划条件。
3. 点“复制配对链接”，通过私密可信渠道交给手机，在 App 的“配对电脑”中粘贴。链接含访问密钥，不能公开；应用固定电脑 TLS 证书指纹验证身份，不接受不匹配证书。
4. 在手机/电脑输入文字并发送，或选择文件。电脑端可另存传来的文件；手机点下载后用系统分享面板存到“文件”等目标。第一版单个文件最大 512 MiB。
5. 发送到电脑的文件和历史存放在电脑当前用户本地应用数据目录的 LinkBridge/Transfers，电脑发出的文件也保存在这里，供配对手机下载。电脑端关闭后手机不能连接。

## 架构与安全边界
- LinkBridge.Core: Kestrel HTTPS, TransferStore 原子写入/文件 SHA-256 验证、鉴权、历史。
- LinkBridge.Host: Linux/Windows 控制台联调入口。
- LinkBridge.Windows: WPF 前端，独立服务管理、选择文件、显示历史。
- mobile/lib/services: Flutter 配对解析、TLS 证书固定、认证请求、流式文件传输和本地完整性验证。
- 配对链接复用于同一台电脑，拥有密钥的设备可以访问该电脑 App 历史和传输文件。仅用于本人可信设备，不向陌生网络开放，不支持多用户隔离。
- v0.1 不含 Bonjour 自动发现、二维码扫描、文件断点续传完整会话、后台接收、远程唤醒或消息送达回执。HTTPS 服务支持 Range 请求，但手机暂时从头下载。消息存储及手机轮询已完成。
- 电脑端 HTTPS 自签名证书、随机配对密钥在首次启动时生成，源码不包含实际密钥。若配对密钥泄露，停止服务后迁移旧数据再重建身份；无需在手机输入 Apple ID/Tailscale 密码到 LinkBridge。

## 构建
Windows：.NET 10 SDK，运行：
```
dotnet publish desktop/LinkBridge.Windows -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true
```
Flutter：固定 Flutter 3.50.4，进入 mobile 目录运行 `python bootstrap.py`，然后 `flutter pub get`、`flutter analyze`、`flutter test`、`flutter build apk --debug --target-platform android-arm64`。Mac 上运行 `flutter build ios --release --no-codesign`，未签名 IPA 需使用自己的 Apple ID/证书签名。
Linux 核心验证：构建 desktop/LinkBridge.Host 后运行 tests/smoke.py（需调整脚本中 dotnet 的路径或将 SDK 置于 .sdk/dotnet）。


## 0.2 Preview
- Windows starts with a real local TLS health check, using a named private key on Windows without installing a trusted root.
- Scan the QR code in the mobile app; choose the appropriate network address on Windows if needed. The code contains the existing private pairing key.
- iOS: allow Local Network and Camera; Android: allow Camera. Keep the PC running and allow private-network firewall access, never expose the port on the public internet.
- For TLS errors update BOTH apps to 0.2 and scan again. For socket timeouts check the network and firewall.
- GitHub Actions runs the HTTPS regression on a Windows runner. Physical iPhone/Android and actual external-network verification still required.


## 0.2.1
Mobile received files can be saved through the native system folder/file dialog. Both PC and mobile can copy sent or received text.


## 0.3.0 在线升级
Windows 和手机在启动时检查 GitHub Releases，发现版本号更高、三个平台原包均发布的版本后提示；也可手动检查。下载只打开该仓库对应平台的原始包地址，不自动执行未签名程序。不发送配对密钥或客户数据。Windows 关闭旧版后运行新 EXE；Android 确认系统安装（签名不同先卸载旧版）；iPhone 下载未签名 IPA 后使用本人 Apple ID/Sideloadly 重新签名安装。

Update manifest: the CI publishes update.json only when all platform packages have been built and verified, to avoid shared API rate limits. GitHub REST is a fallback.


## 0.3.1 自动跨网络重连
手机和电脑安装并连接同一可信 Tailscale Tailnet。第一次同 Wi-Fi 扫码时，二维码同时记住电脑局域网和 Tailscale 组网 IP；已配对的 App 在前台重连、无需重复扫码。连接后从已认证的健康接口定期学习电脑新增的私有/组网地址。无需开放公网端口。手机网络切换时，连接失败后依次尝试已知地址，匹配同一个证书指纹和配对密钥；不会将文本/文件发给其他电脑。电脑关机/软件退出、手机系统后台限制或 Tailscale 掉线时不能持续传输。


## 0.3.2 上传与跨网诊断
手机附件菜单支持拍照、系统相册（可多选）、文件（可多选）；点击输入框以外的区域或滚动记录收起键盘。Windows 发送文字采用纸飞机图标。连接卡片标明是否已记住组网地址；Windows 刷新网络后显示组网地址。断网后轮询最长等待 6 秒，再重试已知地址；App 回到前台立即尝试刷新。手机和电脑须连接同一可信 Tailscale Tailnet，且 Windows 允许该网络访问 17443，不开放公网端口。

## 0.3.3 Windows 聊天样式
Windows 传输记录改为微信式聊天气泡，电脑发出消息右侧浅绿色，手机发来左侧白色；鼠标直接拖选文字、Ctrl+C 或右键复制，无需复制按钮。文件消息单独显示“另存文件”入口。新增消息增量插入，保留已有消息选择。

## 0.3.4 在线升级及二维码启动诊断
点击立即更新后由 App 直接下载官方安装包，展示进度、执行大小与 SHA-256 校验；失败才显示可选择复制或打开浏览器的官方下载地址。Windows 下载成功可确认关闭旧服务再启动新版；手机下载成功可通过系统文件选择器保存 APK/IPA，iOS 仍需签名，不进行静默安装。若启动服务失败，状态栏保留真实错误，二维码区域显示原因，并可重试服务；不自动结束其他进程或更改防火墙。

## 0.3.5 网络地址及隔离网络验证
电脑端排除公网地址、198.18.0.0/15 测试/代理地址、链路本地地址，优先使用真实私有LAN与组网IPv4。CI 增加三 Linux 网络命名空间（电脑、手机、路由器）的真实 HTTPS 联调：同LAN配对成功后切断手机LAN，使用同一配对身份通过路由后的两个独立100.64/10测试网段互传文字和文件并验证字节。该测试模拟组网数据路径，不代替真实 Tailscale 服务、公网中继、实体 Windows/iPhone 防火墙或蜂窝网络测试。

## 0.3.6 内置异地中转（无需 VPN）
- 电脑首次点击“首次激活异地互传”，输入单独提供的私人激活码；手机仍只需扫码一次。升级可沿用已有配对。软件不需要 Tailscale。
- 同一网络优先原有的 HTTPS 直连，网络切换后自动使用 Cloudflare Workers 免费 WebSocket 中转；Wi-Fi 恢复后自动尝试直连。电脑必须开机且 LinkBridge 运行，两端需能访问互联网。
- 中转只配对已激活的设备房间，最多三个电脑身份。不会开放电脑的公网端口，不提供任意地址的通用代理，也不在云端保存文件。原有 TLS 证书指纹校验和授权密钥始终保留。
- 免费计划配额在整个账户共享；额度不足时仅中转不可用，局域网直连继续可用。激活码不要公开。iOS IPA 仍需自行签名安装。
- 测试：原局域网与隔离路由 HTTPS 回归；本地 Cloudflare workerd 上真实 .NET + Flutter 数据面收发、内容校验、断开重连；未知房间和错误 TLS 身份/密钥拒绝。

## 0.3.7 微信式媒体聊天区域
- 手机与 Windows 保留原连接和更新设置，聊天区域采用灰底、左右头像/气泡，文字可选中复制，发出的文字浅绿色，文件保持白色卡片。
- 输入栏旁的加号展开照片、拍摄、位置、收藏、名片、文件、音乐、语音；手机可拍照/录像、前台录音、明确确认后分享定位、填写独立名片，桌面可导入相机文件、选择音频、填写位置和名片。不读取通讯录或后台位置。
- 照片和视频由发送端生成有尺寸/字节上限的缩略图，使用原有加密传输通道，接收列表只获取小预览；视频卡片叠加播放和时长，点击先校验下载再在应用内播放，支持可用的系统解码器；图片可放大查看、文件可另存。旧版兼容保存原文件。
- 本地收藏可重发；音乐和语音为用户自选或录制的文件，不引入网络音乐内容。保留 0.3.6 内置中转及配对。

### 0.3.8 multi-computer conversations
- The mobile device directory remembers each pinned PC separately (including migration of the existing one-PC credential). Tap a PC to open its own chat; switch while that PC transfers, with isolated connection, draft, favorites, history and downloaded files.
- Foreground mobile sessions reconnect automatically. The selected conversation polls every 3 seconds; inactive remembered PCs every 15 seconds. Newly arriving PC files are fetched into the private per-device app cache; historical files are downloaded by tapping their card. OS suspension of the app is not an always-on push service.
- Upload/download status is shown inside the specific file card, with bytes, percentage, completion and retry on failure. Windows tracks pending imports/receives and outgoing stream bytes; it marks verified mobile receipt only after the authenticated digest acknowledgement. Original file bytes and thumbnail hashes are still verified.
- Pairing remains per-PC; no additional public service, paid plan or public endpoint is required. Free relay quota and existing device activation limits apply.

## 0.3.9
- 手机发送完成后在对应电脑的本地附件目录保存经 SHA-256 校验的副本。点击图片、视频、音频、普通文件时优先本地，完整文件缺失或损坏才下载。旧版未缓存的附件需要先联网取回一次。
- Windows 支持文件拖拽、可选资源管理器“发送到 LinkBridge”；安卓接收系统文件分享，iOS 声明文档打开导入（非 Share Extension，是否出现在第三方 App 菜单取决于来源 App）。导入后选择电脑再发送。
- 记录删除和清空需确认、电脑在线；仅同步删除当前会话的聊天记录，保留传输副本、源文件及另存文件；正在传输的记录不删除。
- 三端统一图标与关于页面。安装包使用版本化文件名，暂保留旧版更新器所需的无版本兼容别名；两种名称必须拥有相同 SHA-256 和字节数。

- Windows 文件卡片右键“打开文件所在位置”，资源管理器选中经过校验的原名副本；已有被编辑的副本不覆盖。

## 0.4.0
- Each upgraded phone has an independently derived credential per paired PC; the PC keeps separate conversations and transfer stores. A request never names another phone's store. Phone IDs are random and not hardware identifiers.
- Windows lists remembered phones with heartbeat-based online state, independent chats, per-phone remarks/drafts, and explicit multi-select group text/file sending. A 45-second timeout marks inactive phones offline. Large active requests remain online. Offline messages remain queued locally until the phone reconnects.
- Both ends must be upgraded for separate phone conversations. Old shared histories remain on Windows under the explicitly labelled legacy conversation, not silently copied to new phones. Original payloads are preserved. Old PCs ignore the new header; upgrade Windows first. Old clients access only the separate legacy store.
- Pinned TLS and existing encrypted relay remain unchanged. No new Cloudflare service or activation.

## 0.4.1 实时通知、微信式会话与真正群聊

- Windows 左侧头像会话列表支持搜索、联系人分组、备注、在线状态、群聊创建及成员管理。选中单独会话或群聊后发送文字、照片和文件；旧版单向群发仍保留。
- 群成员由 Windows 管理，手机在已配对电脑下发现群聊；电脑版和各手机均可在同一群内发送。消息及文件只存一份于电脑的群存储，接收人可见原发送者；私聊和各群互相隔离。新增成员可读取该群历史（建群/管理成员时明确提示），移除成员后新请求无法访问该群，已保存在成员设备本地的文件不会被远程撤回。手机客户端只可删除自己在群内发送的记录，不可清空其他成员的记录。
- 每台电脑/手机组合只维持一个经过证书指纹与配对密钥认证的 WebSocket 通知连接。消息变更、群成员调整触发同步，HTTPS 承载数据和文件，丢失通知可自动重连或通过轮询补偿。旧版电脑及中转资源繁忙时保留 3/15 秒轮询；通知正常时每 60 秒做安全同步。App 离开前台会释放通知连接，以符合 iOS 后台运行限制。
- 现有 Cloudflare Worker 不需要升级或购买额外服务；中转 TCP 池最多 6 条配对连接，等待连接不超过 3 条，最多 3 个异地实时通知保留剩余文件传输容量，其余手机客户端自动轮询补偿。实际 Cloudflare 免费额度、蜂窝网络及真机使用仍需观察，不承诺后台实时到达。
- 群文件显示按接收成员验证的进度；手机继续校验文件大小、SHA-256，并优先使用经过验证的本地缓存。Windows / Android / iOS 同时升级使用完整功能。

## 0.4.2 Windows 启动修复

修复 0.4.1 WPF 主窗口初始化时因菜单事件连接错误导致的闪退。保留联系人分组和群聊，新增实际主窗口与群聊渲染测试、发布版 EXE 正常启动及监听自检，启动失败会展示明确错误并保存本地诊断日志。手机协议保持兼容，无需重新配对。更新提示始终显示官方下载地址和 SHA-256，可复制、浏览器下载或交给外部下载器，亦可使用应用内完整性校验下载。


## 0.4.4 Windows 桌面快捷方式

首次正常启动新版时，在当前用户实际桌面目录创建或更新 LinkBridge.lnk（不需要管理员权限）。应用内下载新版通过大小与 SHA-256 校验后，自动将相同快捷方式改为新版独立 EXE；下载失败、快捷方式保存失败时保留原快捷方式。启动旧版不会覆盖仍存在的更新版快捷方式。若桌面同名快捷方式不是 LinkBridge，则保留，并提示用户。旧版 0.4.3 下载本版本时请先运行新版一次以启用功能。原配对、聊天及文件不变，手机协议保持兼容。

## 0.4.5 桌面路径兼容修复

改用 Windows Unicode IShellLinkW / IPersistFile，保留原子快捷方式更新与失败保护；发布门禁覆盖中文桌面、中文程序目录、空格、验证失败、禁止降级、失效修复和同名碰撞。0.4.4 的未完成预览包不作为正式更新提供。

## 0.5.0 Preview：离线私聊、传输与国内更新

- 局域网和现有实时加密中转继续工作。启用自建中转的电脑可注册独立的云端离线邮箱；旧配对不变，升级后的电脑需重新激活自建中转一次，并让各手机连接一次，以注册各自邮箱。未配置自建中转、选择免费 Cloudflare、或未注册的设备不具备云端离线传输能力。
- 私聊文件采用 1 MiB 分块和每块独立 AES-256-GCM 认证加密；端到端密钥与服务器访问令牌分离，每台手机使用自己的邮箱。服务器仅持久化密文及路由/份数/大小/时间/送达元数据，持久化 SQLite 和密文文件、限制容量和有效期。已收到文件需完成大小、SHA-256 校验和本地落盘才确认；重试使用同一消息 ID。电脑关机后，已提交云端的私聊仍可接收；未提交的本地待发送记录需电脑重新运行。手机应用前台同步，不承诺 iOS 后台即时通知。群聊暂保留原有电脑在线机制，不通过私聊邮箱绕过群成员权限。
- 自建服务器默认邮箱总容量为 2 GiB，保存 7 天；已确认接收的密文最多再保留 24 小时。用户可根据服务器容量调整，建议持续观察磁盘和公网流量。云端已提交消息与本地删除不是撤回；清理云端按确认/有效期处理。
- 手机传输进度显示在卡片内，图像/视频使用环形进度；位置消息有独立详情及系统地图入口。Windows 文件/剪贴板图片粘贴须明确确认接收会话，普通文字粘贴不受影响。图片原图查看器支持适应窗口、原始比例、缩放、平移和前后切换。
- 三端安装包仍由 GitHub Actions 构建；国内镜像仅复制三端通过验证的完整发布，严格校验版本、文件名、字节数及 SHA-256，原子更新清单。新版优先使用 https://hengnuoan.cn/linkbridge/updates/ ，GitHub 官方项目地址为备用。旧版首次切换下载源时可手动下载新版；iOS IPA 仍需用户签名。

## 0.5.1 Preview：连接稳定性、会话与视频体验

- 修复手机自建中转设置窗口销毁输入控制器过早引发的 Flutter 红屏问题。已在线的暂时性网络超时首次保留连接，连续第二次失败才标记离线；认证和证书错误不放宽。
- 手机与 Windows 当前会话新增消息自动滚动到底部，既有传输进度和其他会话不干扰；手机视频支持横屏全屏，Windows 视频支持全屏和 Esc 退出。
- Windows 可右键归档/恢复离线设备会话，保留聊天、配对与云端离线邮箱；原设备认证重连或收到新消息时重新显示。不会按设备名自动合并。
- 手机和电脑明确显示连接中、连接检测、在线及离线；当前会话确认掉线或恢复时，居中提示5秒后自动消失，不阻塞交互。云端暂存状态与设备在线状态分开。
- Android 使用长期固定发布证书构建 Release APK。早期 Debug APK 签名不同，首次迁移可能无法覆盖安装；先保留重要文件与记录，不要盲目卸载。后续同签名覆盖更新保留安装标识。
- iOS 仍提供未签名 IPA，三端真机实际通信须验证。

## 0.5.3 Preview：Windows 截图粘贴修复

- 修复部分 Windows 截图的位图透明度全为零，导致 Ctrl+V 发送后图片显示为黑色或空白的问题。保留原始 RGB、明确的透明 PNG 语义和正常文件/文字发送流程。
- 透明图片的聊天 JPEG 缩略图采用白底合成；顶栏显示真实软件版本。
- 三端版本统一为 0.5.3，Android 正式签名保持不变；移动端功能不变。
- Windows 发布门禁包含剪贴板像素回归与打包程序的实际 WPF 界面回归。

## 0.5.2 Preview：系统分享可靠性与媒体播放体验

- 修复系统分享选择电脑后，连接或同步期间发送提前退出的问题。等待连接同步结束；未能进入发送队列的文件保留在电脑列表中，明确显示待发送和重试提示。
- 修复冷启动时系统分享先于电脑列表加载造成选择窗口不弹出的竞态。已由发送队列接管的文件不再重复保留于分享列表。
- 移动端语音直接在聊天气泡播放，切换、停止、播放时间与进度显示；切换会话或后台时停止。
- 移动端照片黑底沉浸查看、双击与捏合缩放、点按显示控件，视频黑底播放、进度与横屏，保留本地分享与保存。
- 不改变配对凭据、消息传输协议和离线信箱，Windows 仅同步版本号。实际 iPhone/Android 媒体解码与外部应用转发仍需真机确认。
