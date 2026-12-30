# 节点双端回环集成测试

在仓库根目录运行。需要 .NET 10 SDK 或更新版本、.NET 10 和 ASP.NET Core 10 运行时、Git 及宿主依赖的 `external/github.hyfree.GM` 子模块。Windows 使用系统自带的 Windows PowerShell，Linux 使用 `/bin/sh`。

```powershell
dotnet test Tests/PuddingNode.IntegrationTests --artifacts-path .work/510/run -p:CollectCoverage=false --logger "console;verbosity=detailed"
```

[测试工程](PuddingNode.IntegrationTests.csproj) 自动构建独立的 `pudding-noded`，将节点运行文件与测试宿主依赖分开。每个用例创建临时数据目录，结束时回收进程并删除目录。无需安装服务、启动 Desktop、访问用户数据或更改系统配置。

## 测试范围

[测试环境](NodeLoopback.cs) 通过宿主的 `AddDistributedNodes` 启用 [NodeListener](../../Source/PuddingNode.Control/NodeListener.cs)。节点通过回环地址上的独立 Kestrel HTTP/2 端口反连。管理 API 由进程内 TestServer 承载，管理员身份只在测试中生效。

- **配对和工具**。使用默认 TLS、mTLS 和显式 plain，配对码经标准输入传给进程。TLS 和 mTLS 先以错误的 CA 验证连接失败，再以正确的 CA 和原配对码入网。第二个进程重放配对码须收到 `Unauthenticated`。绑定后通过 [RemoteToolRouter](../../Source/PuddingHost/Extensions/RemoteToolRouter.cs) 检查文件写入、读取、编辑、命令执行与 Git 状态。
- **查询与取消**。等待远端命令产生输出，在管理员接口按原 `opId` 取消，核对节点回执、最近操作和审计结果。接口不得返回命令和输出正文。
- **断线和续接**。收到真实心跳和命令首行后，仅推进控制面的时钟，触发 `Suspect` 和 `Fenced`。节点自动重连并进入新一代连接后才释放正在等待的命令。检查输出、回执和同一 `opId` 重试后的文件内容，确认只追加一行。
- **吊销**。用单调时钟计量从发起吊销 API 请求到 Kestrel 结束原 `Connect` 请求的时间，上限 1 秒。另查自动重连被拒的 gRPC 状态和节点退出结果。重连退避时间不计入断流耗时。
- **自动续证**。用独立控制面时钟签发已满五天的客户端证书，验证节点调用一次 Rotate。推进时间越过旧证宽限期并触发重连，核对节点身份与工具读写。测试证书在临时目录创建，不更改系统信任库。此套件不覆盖物理跨机网络和服务安装。
- **[工具审计](ToolAuditTests.cs)**。要求 PATH 中有 curl。在临时 SQLite 和审计文件中核对本机与节点调用，验证相同退出码的普通失败和代理 403、重复拦截、Git 预检与管理员按任务和操作筛选。单独运行可加 `--filter FullyQualifiedName~ToolAuditTests`。

更多配置见[分布式执行节点控制面](../../Docs/13_runbooks/分布式执行节点控制面.md)。
