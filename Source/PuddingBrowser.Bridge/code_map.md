# PuddingBrowser.Bridge 代码地图

> [Source](../code_map.md) · 远程浏览器连接、命令与页面代理

- [连接注册表](DesktopBrowserConnectionRegistry.cs) 按连接代次保护握手，旧连接不能清除新连接。
- [命令代理](DesktopBrowserCommandBroker.cs) 跟踪命令和回执，传输只使用浏览器协议。
- [远程页面](RemoteBrowserPage.cs) 维护带 PageVersion 的引用。交互提交后读取新快照。
- [桥接能力](BridgeBrowserCapabilitySurface.cs) 和桌面共用变更后置条件。协议路由见 [API](../PuddingStudio.Api/BrowserBridge/code_map.md)。
