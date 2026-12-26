# PuddingMobile

PuddingStudio 的 Flutter 客户端。对应看板任务 `a0110143dc824fbfa8a6e1d812d58dd6`，以 [移动端交付规范](../../Docs/12_features/2026-12-26-PuddingMobile-Flutter轻App设计与开发交付规范.md) 第 1～6 节为依据。实现索引见 [代码地图](code_map.md)。

## 在 Windows 上运行

本次使用 Flutter 3.50.4、Dart 3.14.4、Android Studio JBR、Android SDK 35/36、Build Tools 36.0.0、NDK 28.2.13676358 和 CMake 3.22.1。请使用与 `pubspec.lock` 匹配的稳定版 SDK。虽然清单保留规范中的版本下界，当前依赖解析需要 Dart 3.14 及 Flutter 3.47 以上。未在 Flutter 3.24 验证。将 Flutter 的 bin 目录加入当前终端 PATH。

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

## 无后端验收

1. 首次启动默认进入 Live，地址预填 `https://pudding.morenote.top`。点击右上角「本地仿真模式（Mock）」进入示例工作区。顶部可切换 default 与 mobile-lab。
2. 在「待我处理」点开附图缩放，尝试单选、多选、「其他」和总体意见。架构助手立即回复，发布助手返回排队提示。在「对话」查看回投消息。高危允许需从滑块左端拖到右端，在有可用生物识别的设备上继续验证。临时允许可选 15、30、60 分钟或当前任务。
3. 在「对话」打开智能体，向上滑到历史顶部加载更早消息。点击历史图标可新建和切换会话。连续发送两条消息可观察排队与停止。消息上方可选快捷短语。顶栏默认静音。
4. 在「任务管理」展开任务，点击「添加子任务」。长按进入批量选择。进入详情可改指派和模板、增删前置依赖、展开阶段选择模型池、勾选检查项、提交交付、打回并留言。
5. 在「我的」设置免打扰、锁屏隐私、快捷短语、应用锁及 Android 后台连接。发送测试提醒，授权后点击系统通知可直达待办。在此页关闭 Mock 返回真实服务器。示例业务数据保存在内存，重启或重置后重新生成。

## 连接和安全边界

- 每个 HTTPS 服务器单独保存 Ed25519 密钥及令牌，私钥通过系统安全存储保护。Hive 缓存使用独立加密密钥。相机、通知和生物识别由系统授权。解绑成功后清除本机该服务器的密钥、令牌及缓存。密码登录使用现有账号令牌，需要多因素验证的账号请使用扫码配对。
- 桌面端生成配对二维码并确认六位码。手动接入接受完整二维码 JSON 或 `enrollmentId:challenge`。第 5 节未定义纯短码换取挑战的接口。二维码申请和确认由桌面发起，手机实现 claim 和 status 轮询。网页扫码单点登录仅展示二期入口。
- 配对和刷新按规范的 UTF-8 原文签名。普通请求签名原文暂约定为 `deviceId:timestampUtc:method:path`，高危签名覆盖写入 deviceSignature 前的紧凑 JSON。服务端需联调确认这两种原文。单次批准按第 5.3 节使用 `approve`。敏感决定遇到超时、断网或 401 均不会自行重发。
- 现有对话接收 text 和 image 两类内容。图片通过 vision-artifacts 上传。其他文件以文件名和内容随消息发送，UTF-8 文本直接传递，二进制编码为 Base64，原文件上限 64 KiB。较大文件请发送工作区链接。
- 层级接口先分页获取任务 ID，再按每组最多 100 个请求 hierarchy。依赖删除使用控制器的 dependencies/{dependencyId}。模型池按阶段用 allowedPoolIds 设置。批量状态优先使用 batch，仅在服务端明确返回 task_batch_no_changes 时逐任务读取最新版本并 PATCH。旧统计接口只返回累计值时按累计标注。
- 心跳每 15 秒上报前台焦点，在切换页面、工作区或前后台时立即更新。WebSocket 断线时尝试 SSE 并退避重连。超过 30 秒的备用渠道升级由服务端执行。保活服务不能保证设备厂商或系统永不终止进程。
- 已提供 iOS 与 macOS 工程模板。Apple 平台的签名、权限和产物需要在 macOS 验收。Debug APK 仅供测试。
