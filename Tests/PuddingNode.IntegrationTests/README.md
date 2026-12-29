# 节点双端回环集成测试

在仓库根目录运行。需要 .NET 10 SDK 或更新版本、.NET 10 和 ASP.NET Core 10 运行时、Git 及宿主依赖的 `external/github.hyfree.GM` 子模块。Windows 使用系统自带的 Windows PowerShell，Linux 使用 `/bin/sh`。

```powershell
dotnet test Tests/PuddingNode.IntegrationTests --artifacts-path .work/510/run -p:CollectCoverage=false --logger "console;verbosity=detailed"
```

[测试工程](PuddingNode.IntegrationTests.csproj) 自动构建独立的 `pudding-noded`，将节点运行文件与测试宿主依赖分开。每个用例创建临时数据目录，结束时回收进程并删除目录。无需安装服务、启动 Desktop、访问用户数据或更改系统配置。

## 测试范围

[测试环境](NodeLoopback.cs) 通过宿主的 `AddDistributedNodes` 启用 [NodeListener](../../Source/PuddingNode.Control/NodeListener.cs)。节点通过回环地址上的独立 Kestrel HTTP/2 端口反连。管理 API 由进程内 TestServer 承载，管理员身份只在测试中生效。

- **配对和工具**。调用配对 API，将一次性配对码经标准输入传给进程，省略 `--transport` 验证默认 plain。第二个进程复用配对码须收到 `Unauthenticated`。绑定后通过 [RemoteToolRouter](../../Source/PuddingHost/Extensions/RemoteToolRouter.cs) 写入并读取文件，使用 `edit_file` 的 `path` 和 `operations` 参数替换内容，执行 `run_command` 初始化临时 Git 仓库，核对 `git_status` 的文件名和状态。
- **断线和续接**。收到真实心跳和命令首行后，仅推进控制面的时钟，触发 `Suspect` 和 `Fenced`。节点自动重连并进入新一代连接后才释放正在等待的命令。检查输出、回执和同一 `opId` 重试后的文件内容，确认只追加一行。
- **吊销**。用单调时钟计量从发起吊销 API 请求到 Kestrel 结束原 `Connect` 请求的时间，上限 1 秒。另查自动重连被拒的 gRPC 状态和节点退出结果。重连退避时间不计入断流耗时。
- **跳过 TLS 与 mTLS**。当前控制面的节点监听器只提供 h2c。此套件不覆盖跨机网络、服务安装或证书传输。

更多配置见[分布式执行节点控制面](../../Docs/13_runbooks/分布式执行节点控制面.md)。
