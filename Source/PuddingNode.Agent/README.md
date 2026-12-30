# pudding-noded 工作节点

一个节点进程只接一个智能体。控制面负责授权、派发、租约和会话。节点只执行工具和转发标准流。运行任意命令意味着信任控制面及其派发的代码，建议使用专用低权限账号。新入网默认 TLS。明文会暴露注册密钥、令牌和工具内容，仅在受控的可信网络显式指定 `--transport plain`，同时在[控制面](../../Docs/13_runbooks/分布式执行节点控制面.md)限定来源。

## 生成一键入网资源

在仓库根目录用 PowerShell 执行。示例把下载站和 HTTP/2 服务分别设在 443 和 8090，替换为实际的对外地址。两者可以在不同主机上。

```powershell
$work = '.work/node/dist'
New-Item -ItemType Directory -Path $work -Force | Out-Null
foreach ($rid in 'win-x64','linux-x64') {
    dotnet publish Source/PuddingNode.Agent -c Release -r $rid --self-contained true --artifacts-path "$work/$rid-out" -o "$work/packages/$rid" > "$work/$rid.log" 2>&1
    if ($LASTEXITCODE) { throw "Publish failed" }
}
& Source/PuddingNode.Agent/Distribution/Bundle.ps1 -Packages "$work/packages" -Output "$work/http/node" -Origin https://studio.example.org -Endpoint https://studio.example.org:8090
```

将生成的 `http/node` 目录部署为可信 HTTPS 下载站的 `/node/`。模板文件本身不能直接提供下载。所有模式都要求 HTTPS 下载源，脚本会核对包的 SHA-256。节点独立的 HTTP/2 入口默认使用 TLS，双向认证时加 `-Transport mtls`。安装器使用系统信任库，服务端证书须包含监听 IP 以及实际连接使用的域名（如有）。

### Linux x64

使用具备用户级 systemd 的普通账号执行。首次注册后服务使用固定的绝对数据路径。另一个实例在两条命令末尾追加相同的 `--data-dir /srv/pudding/node2`。安装脚本要求服务路径仅含 ASCII 字母、数字、下划线、点、斜线或连字符。

```sh
curl --proto '=https' --proto-redir '=https' -fsSL https://studio.example.org/node/install.sh | sh -s -- --token "$JOIN_TOKEN"
curl --proto '=https' --proto-redir '=https' -fsSL https://studio.example.org/node/install.sh | sh -s -- --uninstall
```

### Windows x64

下载生成的 `/node/install.ps1` 后在当前用户下运行。脚本注册用户登录时启动的计划任务，另一个实例通过 `-DataDir` 区分。卸载会停止并移除该实例、安装包和本地凭据，保留工作区与回执。仍须在控制面吊销节点身份。

```powershell
.\install.ps1 -Token $JoinToken
.\install.ps1 -Uninstall
```

### 直接启动

不使用服务时可从解压目录运行。注册密钥由标准输入传入一次，接受 32 字节的 Base64、Base64URL 或十六进制编码。密钥参数会出现在命令行中，优先使用标准输入。若用私有根，通过 `--ca /path/root.pem` 指定受信任的根证书。已入网实例从 `node.json` 读取配置，无需再次提供密钥。

```sh
printf '%s\n' "$JOIN_TOKEN" | ./pudding-noded --endpoint https://studio.example.org:8090 --token-stdin --data-dir ./node1
./pudding-noded --data-dir ./node1
```

`--instance` 输出选定的路径和服务名。`--enroll-only` 只注册并保存凭据。目录独占，禁止多个实例复用。每个实例独立维护 `node-ops.sqlite`、滚动日志和工作区。传输方式写入本地配置，切换模式需重新注册。mTLS 在本机生成 P-256 密钥并提交 CSR。剩余有效期低于 30% 时，节点用新密钥申请轮换，原子保存后重新连接，执行引擎保持运行。

## 控制面调用约定

使用 [node.proto](../PuddingNode.Protocol/Protos/node.proto)。先发 HelloAck，随后以 LeaseUpdate 授予未过期的工作区、槽位和租约编号，再派发 ToolCall。节点默认每 15 秒报告心跳，允许协商更短间隔。请在授权到期前续租，单次最多续至 15 分钟后。取消、租约到期和换租会中止相应进程。CLI 常驻时应留出并发名额给输入和停止操作。

Hello 保留流协议版本 1。未声明工具且工具协议版本为 0 时，控制面推导四个文件工具、run_command 和四个 Git 工具，保留既有 CLI 会话调用。新版声明 `tool_protocol_version=1`，由控制面校验 `supported_tools` 并与允许清单取交集。空的显式清单不授予任何工具。重探测会替换当前清单。工具声明最多 128 项，每项最多 64 个小写字母、数字或 `._-`。调用未声明的工具会在授予租约前返回 `node.tool_unsupported`。已受理的操作仍可按原编号续传或回放。

`probe_keys` 单独传输实际可用的 `shell.sh`、`shell.bash`、`shell.powershell`、`shell.cmd`、`shell.pwsh` 和 `tool.rg`。这些键用于展示，不占用 64 条调度标签，也不改变 run_command 的默认解释器。回执中 `error_detail` 使用字段 10，字段 8、9 继续保存出站拒绝记录和省略次数。

`ToolCall.arguments` 为 UTF-8 JSON 对象。所有路径从工作区槽位根目录解析。常用参数如下。

| 工具 | 输入及输出 |
| --- | --- |
| file.read / read_file | path，原始文件字节经 stdout 返回 |
| file.write / write_file | path，UTF-8 字符串 data 或 base64，写入前创建父目录 |
| file.list / list_directory | path 默认点目录，返回相对名称组成的 JSON 数组 |
| file.search / find_files | path 与 pattern，按文件名通配符递归搜索 |
| file.grep | path 默认点目录，pattern 为非回溯正则。返回 JSON 数组，每个匹配行包含 path、从 1 开始的 line、最多 1024 字符的 text |
| run_command | command，可选 cwd、timeoutMs、env，分别转发 stdout 和 stderr |
| git.status / git.diff / git.commit / git.push | 可选 cwd，commit 提交暂存内容并要求 message，push 要求 HTTPS url 和目标 branch，不强推。也可用 git 加 action |
| cli.start | driver 为 codex 或 agy，可选 args 数组和 cwd。首个 CliEvent 返回 handle 和 driver，后续输出仍属于原操作 |
| cli.write / cli.stop | handle，写入另需 data 或 base64，换行符由调用方提供。停止或租约失效后句柄作废 |
| cli.session.open | driver 为 codex 或 agy（也接受 antigravity），可选相对 cwd 和 env。原生握手成功后返回 handle 和 driver |
| cli.session.send | handle 与 turnFrames 数组，每次一个 start 帧（turnId、text、可选 model）或审批答复 tool_result（turnId、callId、allowed） |
| cli.session.cancel / cli.session.close | handle，回收整组进程。取消也会使句柄失效，避免下一轮读到旧帧 |

### 工作区 Git

`git` 与 `git.*` 共用同一套检查，改绑时的自动状态检查也走这条路径。节点只接受普通的 `.git` 目录，在工作区外用 Git 解析该目录的 `config`，只核对键名，不展开外部引用。配置文件和键名输出各限 1 MiB。检查失败会阻止操作，改绑时也不会据此判定工作区干净。

- 节点保留常用仓库属性、提交身份、远端和分支跟踪设置。[允许的配置键](NodeGitCommand.cs)以外的设置会被拒绝，包括命名过滤器、命名钩子、配置引用、URL 改写和按地址指定的代理或凭据助手。遇到拒绝时，请在可信环境核对配置，或用干净的普通克隆重新准备工作区。节点不会改写仓库配置。
- Git 子进程不加载用户和系统 Git 配置，不继承宿主的 Git 环境变量。节点禁用钩子、文件系统监视器、分页器、SSH、交互取凭据和自动签名。提交身份需在仓库内设置。依赖外部过滤器或签名的工作流请在可信环境完成。
- 仅推送允许使用网络传输，必须使用不含登录信息、查询和片段的 HTTPS 地址，端口为 443。目标仍须通过公共地址检查和节点代理。

以上限制适用于节点的 Git 工具。通过 Shell 或 CLI 运行的命令仍拥有运行账号的权限。配置预检无法隔离同账号进程并发替换仓库文件的行为。

### 常驻 CLI

在节点运行账号的 PATH 安装对应客户端，分别使用 Codex app-server stdio 和 agy ACP stdio。进程只接收本地运行环境白名单，env 可设置 LANG、LC_ALL、TZ、NO_COLOR、TERM。不要传入账号、密钥、宿主绝对路径或本机管道。每个节点最多 8 个常驻句柄，满额时回收最久未用的空闲进程。句柄仅在原工作区和租约内有效。

每次 send 使用独立 opId。CliEvent 承载换行分隔的 JSON 帧，类型包括 delta、thinking、tool_start、tool_result、done。审批请求使用 ApprovalRequest 的 tool 帧，Core 按 turnId 和 callId 返回一次性决定。每帧可能跨多个输出块。Core 先按 opId 和 seq 保存块，再确认，断线只续读。重启后用同一已受理操作续接，审批仍需有效授权。节点不保存对话或恢复原生线程。

节点上的 Hub 工具不可用，相关请求返回 cli.remote_hub_unsupported。依赖看板的派单和讨论需要本机执行。远程回合暂不支持图片。

执行前校验原始 ToolCall 字节的 SHA-256。同一 opId 只能配同一份字节。每个操作逐帧确认，重连用 ResumeOperation.after_seq 接续。终态留存 24 小时。进程崩溃后未完结操作标记为中断，已丢失的未确认输出返回错误，均不重跑副作用。CLI 进程内部的持久化行为由各驱动及其运行账号决定。

## 运行边界

- 单文件上限 1 MiB，目录遍历上限 10000 项，单次 cli.write 输入上限 64 KiB。最多并发 32 个操作、缓存 32 MiB 未确认输出，服从更小的协商值。
- 文件读写与内容检索要求普通文件只有一个硬链接，多链接文件返回 `node.hardlink_denied`。Linux 要求支持 statx 和 /proc，逐级使用 openat 与 O_NOFOLLOW。Windows 逐级固定目录并检查重解析点与文件链接数。写入使用同目录临时文件原子替换。
- 递归检索跳过 .git、bin、obj 和 node_modules，最多 2000 个文件、10 秒。内容检索单次最多扫描 64 MiB，单次正则最长 250 毫秒，模式最多 512 字符。超限或超时会报告失败，不返回可能误导用户的空结果。
- Shell 和 CLI 子进程仅继承基础系统与运行环境，调用方可设置的 env 键同常驻 CLI。Windows 通过 Job Object 回收进程。Linux 服务使用 Delegate=yes，按操作创建 cgroup v2。没有可写委派时，独立启动器通过子进程收养和进程组回收后代。收到认证拒绝或租约失效会取消操作、关闭常驻会话。普通断线保留租约内的工作。
- 文件工具与 cwd 校验拒绝路径穿越、符号链接和重解析点。任意 Shell 或 CLI 仍拥有该账号的文件权限。共用账号下不提供操作系统级文件隔离，不适合不可信多租户。
- 代理注入只放行通过公共地址策略的 HTTPS CONNECT 443，HTTP 和私网目标被拒绝。可忽略环境代理的程序仍能直连。严格隔离需另配网络策略和容器或虚拟机。
- 本版本支持标准流，不提供 PTY。没有控制面监听、模型、业务授权或会话恢复逻辑。
