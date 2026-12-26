# PuddingMobile

PuddingStudio 的 Flutter 客户端。业务功能遵循[移动端交付规范](../../Docs/12_features/2026-12-26-PuddingMobile-Flutter轻App设计与开发交付规范.md)第 1～6 节，设备身份和扫码登录遵循 [SM2 契约](../../Docs/12_features/2026-12-26-PuddingMobile-服务端功能-管理界面与SM2契约设计.md)第 1 节。实现索引见[代码地图](code_map.md)。

## 在 Windows 上运行

本次使用 Flutter 3.50.4、Dart 3.14.4、Android Studio JBR、Android SDK 35/36、Build Tools 36.0.0、NDK 28.2.13676358 和 CMake 3.22.1。请使用与 `pubspec.lock` 匹配的稳定版 SDK。国密库要求 Dart 3.7 及以上，当前锁定的全部依赖需要 Dart 3.14 及 Flutter 3.47 以上。将 Flutter 的 bin 目录加入当前终端 PATH。

```powershell
cd Source/PuddingMobileApp
flutter pub get
flutter analyze --fatal-infos
flutter test --reporter expanded
flutter build apk --debug
```

安装包生成在 `build/app/outputs/flutter-apk/app-debug.apk`。可用 `flutter run` 启动或用 `adb install -r build/app/outputs/flutter-apk/app-debug.apk` 装到测试设备。首次构建需要联网下载工具链和插件。Windows 跨盘构建关闭了 Kotlin 增量缓存。

若默认 Maven 和 Flutter 存储站点不可达，可在当前 PowerShell 会话中设置以下可选镜像，再执行上面的命令。环境变量留空时使用标准仓库。

```powershell
$env:PUDDING_MAVEN_MIRROR = 'https://maven.aliyun.com/repository'
$env:FLUTTER_STORAGE_BASE_URL = 'https://storage.flutter-io.cn'
```

## 本机 Live 联调（仅 Debug 包）

正式连接默认使用 `https://pudding.morenote.top` 和 WSS。开发模式默认关闭。只在隔离测试账号下开启，HTTP 和 WS 不加密。启动前先确认测试 Core 的实际端口，勿把生产数据目录交给另一个 Core。

1. 在连接页打开「开发模式」。Android 模拟器可填 `http://10.0.2.2:端口`。通过 USB 或模拟器端口转发时，例如 Core 监听 8080，可执行 `adb reverse tcp:8080 tcp:8080` 后填 `http://127.0.0.1:8080`。仅允许这两个主机和显式端口，其他网络地址均需 HTTPS。
2. 在**同一个测试 Core** 的网页上生成配对码。扫描或粘贴手动码，核对手机显示的开发地址、六位码与指纹，网页批准后进入「待我处理」。顶部应显示「开发模式」和「已连」。账号密码登录不具备设备身份，使用工作区备用连接，扫码授权和高危操作需先配对。
3. 测试 Core 默认在二维码中声明正式站点地址。只有已手动开启开发模式时，配对和网页登录才把该默认地址映射到所选本机端口。非默认服务器声明必须与本机连接地址一致。二维码不能自动打开开发模式或切换调试端口。网页登录先向绑定服务器核对登录编号、挑战和有效期。
4. 完成后在「我的」解除测试绑定。关闭并重启应用将恢复默认 HTTPS 地址，开发地址不会保存到历史列表。用过端口转发时执行 `adb reverse --remove tcp:8080`。

## 无后端验收

1. 首次启动默认进入 Live，地址预填 `https://pudding.morenote.top`。点击右上角「本地仿真模式（Mock）」进入示例工作区。顶部可切换 default 与 mobile-lab。
2. 在「待我处理」点开附图缩放，尝试单选、多选、「其他」和总体意见。架构助手立即回复，发布助手返回排队提示。在「对话」查看回投消息。高危允许需从滑块左端拖到右端。高危决定还需通过指纹或面容验证。临时允许可选 15、30、60 分钟或当前任务。
3. 在「对话」打开智能体，向上滑到历史顶部加载更早消息。点击历史图标可新建和切换会话。连续发送两条消息可观察排队与停止。消息上方可选快捷短语。顶栏默认静音。
4. 在「任务管理」搜索 `#438_06`，核对父任务、红色 BUG 和「严重 S1」。清除搜索并展开任务，点击「添加子任务」。长按进入批量选择。进入详情可改指派和模板、增删前置依赖、展开阶段选择模型池、勾选检查项、提交交付、打回并留言。
5. 在「我的」设置免打扰、锁屏隐私、快捷短语、应用锁及 Android 后台连接。发送测试提醒，授权后点击系统通知可直达待办。在此页关闭 Mock 返回真实服务器。示例业务数据保存在内存，重启或重置后重新生成。

6. 在「我的 → 扫一扫」体验模拟网页登录。核对示例 IP 和浏览器，点「确认登录 → 模拟验证通过」或「拒绝登录」。演示用临时密钥在本机签名和验签，不会调用相机、读取真实设备密钥或登录真实网页。

## 用已绑定设备登录网页

1. 在网站账号安全页生成设备配对码。手机扫码，核对服务器、六位码及设备指纹后在网页批准。手动接入也接受完整二维码 JSON 或 `enrollmentId:challenge`。旧版 Ed25519 设备升级后需重新绑定，旧密钥和令牌不会用于 SM2。
2. 在相同网站的登录页选择「App 扫码登录」，再用已配对手机的「我的 → 扫一扫」扫描登录码。核对账号、网址、浏览器及 IP，确认本人发起后通过指纹或面容验证。网页自行完成登录。可直接点「拒绝登录」，点「返回」不会提交决定。
3. 手机只向当前绑定的服务器查询 `GET /api/auth/qr-login/{loginId}/status`。待确认响应须有 `status: pending`、匹配的 `loginId` 和 `challenge`、`expiresAtUtc`、`clientIp` 和 `browserSummary` 或 `userAgent`。无法核对时请刷新二维码或改用账号登录。若设备未录入指纹或面容，请先在系统设置中录入。

## 连接和安全边界

- 每个服务器地址（含协议和端口）单独保存 SM2 密钥及令牌。32 字节标量只交给 `flutter_secure_storage` 保存。Android 使用 Keystore 保护的加密存储并禁用应用备份，iOS 和 macOS 使用不参与同步、仅限本设备的 Keychain。Hive 缓存使用独立加密密钥。解绑成功后清除本机该服务器的密钥、令牌及缓存。
- 签名使用 SM2 默认用户标识、SM3 和 UTF-8 原文，传输 Base64 编码的 64 字节 `R || S`。公钥为 65 字节非压缩点，指纹取其 SM3 摘要的前 8 字节。HTTP 和 WSS 共用请求头签名，路径不含查询参数。高危决定还对写入 `deviceSignature` 前的紧凑 JSON 签名。确认网页登录另签 `qr_login:loginId:challenge:deviceId:timestampUtc`，拒绝只签 `POST .../reject` 的请求头。敏感决定遇到超时、断网或 401 均不会自行重发。
- `test/unit/security_test.dart` 包含 C# 生成的公开签名向量。反向联调时可将 `PUDDING_SM2_VECTORS` 指向仓库 `.work/` 下一个新的 JSONL 文件再运行传输契约测试。每行只包含测试原文、签名、公钥和指纹，可用 `SmCryptoService.Sm2Verify` 以默认 ID 和自动识别格式验签。
- 现有对话接收 text 和 image 两类内容。图片通过 vision-artifacts 上传。其他文件以文件名和内容随消息发送，UTF-8 文本直接传递，二进制编码为 Base64，原文件上限 64 KiB。较大文件请发送工作区链接。
- 层级接口先分页获取任务 ID，再按每组最多 100 个请求 hierarchy。依赖删除使用控制器的 dependencies/{dependencyId}。模型池按阶段用 allowedPoolIds 设置。批量状态优先使用 batch，仅在服务端明确返回 task_batch_no_changes 时逐任务读取最新版本并 PATCH。旧统计接口只返回累计值时按累计标注。
- 绑定设备每 15 秒上报前台焦点，在切换页面、工作区或前后台时立即更新。WebSocket 断线时尝试 SSE 并退避重连。超过 30 秒的备用渠道升级由服务端执行。保活服务不能保证设备厂商或系统永不终止进程。
- 已提供 iOS 与 macOS 工程模板。Apple 平台的签名、权限和产物需要在 macOS 验收。Debug APK 仅供测试。

## Android 验收记录（#438_07）

- `1.0.1+2` 的安装文件为 `Source/PuddingMobileApp/build/app/outputs/flutter-apk/app-debug.apk`（仓库相对路径）。本次产物为 194,666,640 字节，SHA-256 为 `64015d9261425a12cab05cd2054b6790f02cc8d4d6a9ff0f68d22ee03768fd04`。APK 和工具生成的文件均不入库。
- Windows 下依次执行本页四条 Flutter 命令，静态检查 0 问题，49 项测试通过，APK 构建及 `apksigner verify` 通过。将 13 组 Dart 签名交给同一基线的 C# `DeviceProof.Verify`，Raw 与转码后的 DER 各通过 13 组，SM3 指纹一致，篡改原文均拒绝。反向测试使用 C# 固定公钥、消息与两种编码的签名，Dart 重新签名只检查互认，不要求随机签名字节相等。
- 隔离 Android 模拟器先安装并启动 18:16 旧包，再用 `adb install -r` 覆盖安装。冷启动、默认地址、通过端口转发手动配对、六位码及 SM3 指纹比对、WebSocket 上线、重启恢复 HTTPS 均通过。
- 本机用临时 ASP.NET Core 进程和内存 SQLite 加载基线的移动认证、设备验签、待办与推送实现。Flutter 客户端通过配对、令牌轮换、扫码确认及拒绝、网页端取票校验、心跳、事件收取、空待办和解绑。模拟器联调的工作区、智能体和任务列表使用测试数据。问答与审批通过传输契约测试，未走真实智能体执行。未在公网、实体相机或真实生物识别设备上验收。
