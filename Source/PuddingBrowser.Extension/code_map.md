# PuddingBrowser.Extension 代码地图

[上级索引](../code_map.md) · [项目边界](PuddingBrowser.Extension.csproj) · [组件测试](../../Tests/Pudding.CapabilityAndDesktopCore.Tests/PuddingBrowser.Extension/)

## 对话与网页

| 入口 | 职责 |
|---|---|
| [ExtensionBridge.cs](ExtensionBridge.cs) | 由可信会话身份创建限时邀请，管理单标签页共享及读写范围 |
| [SharedTab.cs](SharedTab.cs) | 独占命令与回执关联，超时或断开不重放 |
| [chromium/manifest.json](chromium/manifest.json) | 扩展入口、固定 ID 与临时页面权限 |
| [chromium/popup.html](chromium/popup.html) · [popup.js](chromium/popup.js) | 确认网站、选择共享范围及停止 |
| [chromium/worker.js](chromium/worker.js) | 本机连接、标签页校验和到期撤销 |
| [chromium/page.js](chromium/page.js) | 隔离世界内的视口快照与单次操作 |

连接码只用于新建共享。命令不接受标签页 ID、站点或脚本。快照引用仅在同一次共享、同一文档、同一地址和页面版本内有效。
