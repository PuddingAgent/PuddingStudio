# PuddingNode.Agent 代码地图

[独立工程](PuddingNode.Agent.csproj) · [节点协议](../PuddingNode.Protocol/Protos/node.proto) · [独立测试](../../Tests/PuddingNode.Agent.Tests/) · [架构方案](../../Docs/12_features/2026-12-29-混合分布式执行网络架构方案.md)

## 入口与连接

- [Program](Program.cs) 解析入网或启动参数。一个实例托管一个智能体，不创建会话、不保存对话历史。
- [NodeHome](NodeHome.cs) 管理实例锁、凭据文件、服务名和滚动日志。未指定目录时按可用空间排序选择可写的固定挂载点，最后回退到用户目录。
- [ControlClient](ControlClient.cs) 实现 Join、主动 Connect、握手、心跳、重连和单写者发送。默认 TLS，mTLS 通过 Rotate 换证，持久化后复用执行引擎重新握手。明文仅限显式指定的可信网络。
- [NodeMetricsSampler](NodeMetricsSampler.cs) 采集数据卷、系统卷、CPU 与物理内存快照。心跳只携带数值和守护进程版本。
- [NodeEngine](NodeEngine.cs) 按流世代处理延迟回包、异步重探测、租约、执行、取消、续传和确认。换代后等待控制面明确恢复操作，租约失效回收进程。
- [OperationJournal](OperationJournal.cs) 先占用全局 opId 再执行。SQLite 记录摘要、已确认游标和终态。未确认输出仅保留在内存中。

## 本地执行

- [Workspace](Workspace.cs) 将工作区和槽位映射至独立目录，[SlotDirectory](SlotDirectory.cs) 固定目录、校验文件句柄与链接数，执行同目录替换。
- [NodeGrep](NodeGrep.cs) 复用槽位遍历与读取，调用 [PuddingGrep](../PuddingGrep/code_map.md) 的非回溯正则，限制扫描量和输出。
- [NodeExecutor](NodeExecutor.cs) 解释工具参数、探测工具版本、转发 CLI 标准流。句柄随进程退出作废。
- [NodeGitCommand](NodeGitCommand.cs) 统一 Git 子进程参数与环境。工作区 Git 操作先核对仓库配置键，改绑时的状态检查也走此入口。
- [CliSessions](CliSessions.cs) 管理租约内的常驻进程句柄。[CliFrames](CliFrames.cs) 转换 Codex 和 ACP 帧，审批交给 Core。
- [ProcessGroup](ProcessGroup.cs) 先设立 Windows JobObject 或 [LinuxScope](LinuxScope.cs) 与进程组再拉起目标，所有子进程使用环境白名单。
- [NodeEgressGuard](NodeEgressGuard.cs) 以回环代理转发 HTTPS，链接编译 [OutboundUrlSafetyPolicy](../PuddingCore/Security/OutboundUrlSafetyPolicy.cs)。命令与 Git 按操作隔离代理，脱敏拒绝记录随回执返回。共享主机只上报 advisory。

## 分发

- [Bundle.ps1](Distribution/Bundle.ps1) 将两种自包含发布目录和公开端点打包为静态资源。所有在线下载源均要求 HTTPS。
- [Linux](Distribution/install.sh) 与 [Windows](Distribution/install.ps1) 脚本由打包步骤填入下载地址、包摘要、传输模式和 gRPC 入口。
- [Linux 服务](Distribution/systemd.sh) 检查独立的 `/raid10` 挂载。仅 `--user` 支持 root 所有的 `0777`、`1777` 共享卷，要求本人独占 `0700` 实例目录，见[离线部署手册](../../Docs/13_runbooks/分布式执行节点离线部署.md)。
- [部署与调用约定](README.md) 说明本地启动、控制面接入边界和支持的工具参数。
