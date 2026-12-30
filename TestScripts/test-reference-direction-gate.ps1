# 依赖方向门禁的常驻登记校验。
#
# 背景：根 Directory.Build.targets 的 EnforceReferenceDirection 是 **opt-in** 的——
# 不声明 AllowedProjectReferences 就完全不检查。这带来一个天然漏洞：
# 有人把某组件的声明删掉，门禁就悄悄失效了，而仓库不会报任何错。
# （方案 §4 提到这条，此前未做。）
#
# 四条断言：
#   A. 声明 AllowedProjectReferences 的项目必须与登记表一致。Source 下的其他工程
#      必须有自己的编译期引用检查，索引器的独立测试样例除外。
#      —— 删声明 → 红；新增声明未登记 → 也红（强制走一次 review）。
#   B. 已登记契约层组件的自定义边界 target 必须仍在（它们是比白名单更严的全禁规则，
#      一旦被人删掉，契约层就失去编译期保护）。
#   C. 每个 Source 工程必须且只能登记一个有效层级。
#   D. 过渡豁免只能删减。合并检查可传 -BaseRef 指定目标分支。
#
# 任一条失败 → 退出码 1。

param([string]$BaseRef = 'HEAD', [switch]$RequireDecrease)
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$sourceRoot = Join-Path $repoRoot 'Source'

# ---- 登记表：新增 must be updated here in the same commit ----
$Expected = @(
    'AgentConfigurationClient'
    'AgentDirectoryClient'
    'AgentModelPolicyClient'
    'AgentWorkClient'
    'CapabilityCatalogClient'
    'ExecutionBudgetClient'
    'GoalDecisionPresenter'
    'HarnessAgent.Core'
    'ModelEvaluationClient'
    'Pudding.Api.Sdk'
    'Pudding.CapabilityBroker'
    'Pudding.CapabilityBroker.AspNetCore'
    'Pudding.Components.Tests'
    'Pudding.Computer.Windows.Tests'
    'Pudding.Contracts'
    'Pudding.DeliveryManifest.Cli'
    'Pudding.Connectors'
    'Pudding.DesktopConnection'
    'Pudding.DesktopService'
    'Pudding.DesktopSurface.Browser'
    'Pudding.DeviceIntegration'
    'Pudding.Legacy.P2P'
    'Pudding.Ptc'
    'Pudding.Rpc.IpcProbe'
    'Pudding.Rpc.Protocol'
    'Pudding.ToolPlugins.AgentSdk'
    'Pudding.ToolPlugins.Runtime'
    'Pudding.ToolPlugins.Windows'
    'PuddingAgent'
    'PuddingAgentConfiguration'
    'PuddingAgentDelegation'
    'PuddingAgentHub'
    'PuddingAgentHub.Persistence'
    'PuddingAgentRuntimeBridge'
    'PuddingAgents'
    'PuddingAgentWork'
    'PuddingAuthorization'
    'PuddingBrowser.AgentTools'
    'PuddingBrowser.Authorization'
    'PuddingBrowser.Automation'
    'PuddingBrowser.Bridge'
    'PuddingBrowser.Protocol'
    'PuddingBrowser.WebView2'
    'PuddingCapabilityCatalog'
    'PuddingChatScope'
    'PuddingCliQuota'
    'PuddingCliRuntime'
    'PuddingCodeIndex'
    'PuddingCodeIndexer.Cli'
    'PuddingCodeIntelligence'
    'PuddingCodexService'
    'PuddingComputer.Automation'
    'PuddingComputer.Benchmark'
    'PuddingComputer.BenchmarkRunner'
    'PuddingComputer.Connection'
    'PuddingComputer.UIAutomation'
    'PuddingComputer.Windows'
    'PuddingComputer.Worker'
    'PuddingConfigTransfer'
    'PuddingContext'
    'PuddingContextHandoff'
    'PuddingContextPolicy'
    'PuddingContextPruning'
    'PuddingController'
    'PuddingConversationReadModel'
    'PuddingCore'
    'PuddingCrypto'
    'PuddingDeepSeekWeb'
    'PuddingDesktop.Diagnostics'
    'PuddingDesktop.Foundation'
    'PuddingDesktop.Guardian'
    'PuddingDesktop.WpfArchive'
    'PuddingDiagnostics'
    'PuddingDingTalk'
    'PuddingDomain.Contracts'
    'PuddingEventing'
    'PuddingExecution.Contracts'
    'PuddingExecutionResources'
    'PuddingEverything.Windows'
    'PuddingFinance'
    'PuddingFinance.Documents'
    'PuddingFullTextIndex'
    'PuddingFullTextIndex.Cli'
    'PuddingGateway'
    'PuddingGoalPolicy'
    'PuddingGrep'
    'PuddingHarnessAudit'
    'PuddingHarnessAudit.Cli'
    'PuddingHomeAssistant'
    'PuddingHomeAssistant.Probe'
    'PuddingHost'
    'PuddingHtml'
    'PuddingHubShim'
    'PuddingIndexChunking'
    'PuddingInvocationPipeline'
    'PuddingLinuxTools'
    'PuddingLlmUsage'
    'PuddingLlmUsage.Storage'
    'PuddingMcp'
    'PuddingMcpHub'
    'PuddingMcpHub.Contracts'
    'PuddingMcpHub.Tests'
    'PuddingMcpServer'
    'PuddingMcpServer.Tests'
    'PuddingMemoryEngine'
    'PuddingMemoryEngine.Core'
    'PuddingMemoryEngineBenchmarks'
    'PuddingMemoryGraph'
    'PuddingModelEvaluation'
    'PuddingModels'
    'PuddingNode.Agent'
    'PuddingNode.Broker'
    'PuddingNode.CA'
    'PuddingNode.Application'
    'PuddingNode.Control'
    'PuddingNode.Protocol'
    'PuddingNode.Scheduler'
    'PuddingOperatorAccess'
    'PuddingPathFiltering'
    'PuddingPipelineDsl'
    'PuddingPipelinePolicy'
    'PuddingPipelineRouting'
    'PuddingPlatform'
    'PuddingPlatform.Api'
    'PuddingPlatform.ChannelTools'
    'PuddingPlatform.Maintenance'
    'PuddingPlatform.Orchestration'
    'PuddingPlatform.SubAgents'
    'PuddingPlatform.Persistence'
    'PuddingRealtimeAgent'
    'PuddingRetrieval'
    'PuddingRetrieval.Adapters'
    'PuddingRetrieval.Contracts'
    'PuddingRetrievalEval'
    'PuddingRetrievalEvalProbe'
    'PuddingReviews'
    'PuddingRuntime'
    'PuddingRuntime.Api'
    'PuddingScheduling'
    'PuddingSecretReferences'
    'PuddingSlack'
    'PuddingSpeech'
    'PuddingSsh'
    'PuddingSsh.Probe'
    'PuddingStudio.Api'
    'PuddingTaskActions'
    'PuddingTaskPolicy'
    'PuddingTaskRecall.Cli'
    'PuddingTokenization'
    'PuddingToolGuidance'
    'PuddingTools'
    'PuddingTools.Routing'
    'PuddingTools.TextPatch'
    'PuddingVectorIndex'
    'PuddingWorkspace'
    'PuddingWorkspaceIsolation'
    'ReviewAudit'
)

# 契约层：它们的自定义 target 是「全禁」而非白名单，比 PUDDING001 更严
$ContractGuards = [ordered]@{
    'Pudding.Config.Contracts'      = 'EnforceLeafBoundary'
    'Pudding.Storage.Contracts'     = 'EnforceLeafBoundary'
    'PuddingBrowser.Abstractions'   = 'EnforceLeafBoundary'
    'Pudding.Contracts'             = 'EnforceContractsBoundary'
    'Pudding.ToolPlugins.Contracts' = 'EnforceLeafBoundary'
    'Pudding.Api.Contracts'         = 'EnforcePublicContractBoundary'
    'PuddingAgentHub.Contracts'     = 'CheckHubContractBoundary'
    'PuddingHarnessAudit'           = 'EnforceBclOnly'
    'PuddingMcpServer.Contracts'    = 'EnforceMcpServerContractsBoundary'
}

$failures = @()

if (-not (Test-Path $sourceRoot)) {
    Write-Output "FAIL: Source directory not found at $sourceRoot"
    exit 1
}

# ---- A. 项目必须有引用检查，声明集合必须等于登记表 ----
$found = @()
$sourceNames = @()
$localGuards = @{}
$fixture = Join-Path $sourceRoot 'PuddingCodeIndexer.Cli/TestFixtures/MiniProject/MiniProject.csproj'
$roots = @($sourceRoot, (Join-Path $repoRoot 'Tests'), (Join-Path $repoRoot 'Samples'), (Join-Path $repoRoot 'Tools'))
foreach ($p in (Get-ChildItem -Path $roots -Recurse -Filter *.csproj -File)) {
    if ($p.FullName.Substring($repoRoot.Length) -match '[\\/](bin|obj|node_modules|temp|artifacts)[\\/]') { continue }
    $project = [xml][IO.File]::ReadAllText($p.FullName, [Text.Encoding]::UTF8)
    $declaration = $project.SelectSingleNode('/Project/PropertyGroup[not(@Condition)]/AllowedProjectReferences[not(@Condition) and normalize-space()]')
    if ($declaration) {
        $found += $p.BaseName
    }

    if (-not $p.FullName.StartsWith($sourceRoot + [IO.Path]::DirectorySeparatorChar)) { continue }
    $sourceNames += $p.BaseName
    if ($p.FullName -eq $fixture) { continue }
    # 既有项目或直接检查 ProjectReference，或先把违规引用筛到一个 ItemGroup。
    $guards = @($project.SelectNodes('/Project/Target[Error]') | Where-Object {
        $_.BeforeTargets -match '(^|;)\s*(Resolve(Project)?References|CoreCompile)\s*(;|$)' -and
        $_.SelectSingleNode('@Condition[contains(., "ProjectReference")] | Error[contains(@Condition, "ProjectReference")] | ItemGroup/*[contains(@Include, "ProjectReference")]')
    })
    $localGuards[$p.BaseName] = @($guards | ForEach-Object { $_.Name })
    if (-not $declaration -and $guards.Count -eq 0) {
        $failures += "A: $($p.Name) 缺少非空 AllowedProjectReferences 或编译期引用检查"
    }
}
$found = @($found | Sort-Object -Unique)
$expectedSorted = @($Expected | Sort-Object -Unique)

$missing = @($expectedSorted | Where-Object { $found -notcontains $_ })
$unregistered = @($found | Where-Object { $expectedSorted -notcontains $_ })

if ($missing.Count -gt 0) {
    $failures += ("A: 登记表里的项目缺少 AllowedProjectReferences 声明 -> " + ($missing -join ', '))
}
if ($unregistered.Count -gt 0) {
    $failures += ("A: 发现未登记却声明了 AllowedProjectReferences 的项目 -> " + ($unregistered -join ', ') + "（请同步更新本脚本的 `$Expected 登记表）")
}
if ($missing.Count -eq 0 -and $unregistered.Count -eq 0) {
    Write-Output ("PASS A: AllowedProjectReferences 声明集合 = 登记表（" + $found.Count + " 项：" + ($found -join ', ') + "）")
}

# ---- B. 契约层自定义边界 target 必须仍在 ----
$guardResults = @()
foreach ($name in $ContractGuards.Keys) {
    if (-not $localGuards.ContainsKey($name)) {
        $failures += ("B: 找不到 $name 的 csproj")
        continue
    }
    $guard = $ContractGuards[$name]
    if ($localGuards[$name] -notcontains $guard) {
        $failures += ("B: $name 缺少自定义边界 target '$guard'（契约层将失去编译期保护）")
    }
    else {
        $guardResults += $name
    }
}
if ($guardResults.Count -eq $ContractGuards.Count) {
    Write-Output ("PASS B: 契约层自定义边界 target 齐备（" + ($guardResults -join ', ') + "）")
}

# ---- C. Source 与统一层级表一一对应 ----
$manifest = [xml][IO.File]::ReadAllText((Join-Path $repoRoot 'build/layer-manifest.props'))
$projects = @($manifest.SelectNodes('/Project/ItemGroup/PuddingProject[not(@External="true")]'))
$names = @($projects | ForEach-Object { $_.Include })
$diff = @(Compare-Object $sourceNames $names)
$invalid = @($projects | Where-Object { $_.PuddingLayer -cnotmatch '^L[0-6]$' -or $_.Condition })
if ($diff.Count -or $invalid.Count -or ($names | Sort-Object -Unique).Count -ne $names.Count) {
    $failures += "C: 层级登记缺失、多余、重复或无效 $($diff.InputObject) $($invalid.Include)"
}
else {
    Write-Output "PASS C: Source 工程层级登记 $($projects.Count)/$($sourceNames.Count)"
}

# ---- D. 按完整键比较集合，防止等量置换或先删后增。暂存版本也要独立通过。 ----
$debtPath = 'build/LayerGateExemptions.props'
function Get-LayerDebtKeys([xml]$Document) {
    foreach ($entry in $Document.SelectNodes('/Project/ItemGroup/LayerGateExemptions')) {
        if ($entry.Include -notmatch '^[\w.-]+\|[a-z]+\|[\w.-]+$' -or $entry.Attributes.Count -ne 1) {
            throw "D: 非法豁免 $($entry.OuterXml)"
        }
        $entry.Include
    }
}
# git show 读出的 UTF-8 BOM 会被部分 pwsh 版本保留，XML 字符串解析器不接受该前缀。
function Get-GitLayerDebtKeys([string]$ObjectName) {
    $content = (git -C $repoRoot show $ObjectName) -join "`n"
    if ($LASTEXITCODE -ne 0) { throw "D: 无法读取 $ObjectName" }
    Get-LayerDebtKeys ([xml]$content.TrimStart([char]0xFEFF))
}
$debt = @(Get-LayerDebtKeys ([xml][IO.File]::ReadAllText((Join-Path $repoRoot $debtPath))))
$candidates = @{ Worktree = $debt }
if (git -C $repoRoot ls-files -- $debtPath) {
    $candidates.Index = @(Get-GitLayerDebtKeys ":$debtPath")
}
foreach ($ref in @('HEAD', $BaseRef) | Select-Object -Unique) {
    $exists = git -C $repoRoot ls-tree --name-only $ref -- $debtPath
    if ($LASTEXITCODE -ne 0) { throw "D: 无法读取基线 $ref" }
    if ($exists) {
        $allowed = @(Get-GitLayerDebtKeys "${ref}:$debtPath")
    }
    foreach ($scope in $candidates.Keys) {
        $keys = $candidates[$scope]
        if ($keys.Count -ne @($keys | Sort-Object -Unique).Count) { throw "D: $scope 含重复豁免" }
        if ($exists) {
            $added = @($keys | Where-Object { $allowed -cnotcontains $_ })
            if ($added.Count) { throw "D: $scope 相对 $ref 新增或替换了豁免 $added" }
            if ($RequireDecrease -and $ref -eq $BaseRef -and $scope -eq 'Worktree' -and $keys.Count -ge $allowed.Count) {
                throw "D: 本次治理必须比 $ref 减少豁免（基线 $($allowed.Count) 项）"
            }
        }
        else {
            # 仅首轮引入清单时没有历史文件，固定初始键序列，避免空基线放行任意豁免。
            $sha = [Security.Cryptography.SHA256]::Create()
            try { $digest = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes(($keys -join "`n")))).Replace('-', '') }
            finally { $sha.Dispose() }
            if ($digest -ne '61D723F71AD07C155E5FA8F6CB2828B36249C496BB88C4E57A690517B146CF47') {
                throw "D: $ref 无历史清单，初始豁免与 ARCH-G01 快照不符"
            }
        }
    }
}
Write-Output "PASS D: LayerGateExemptions $($debt.Count) 项，未新增或替换"

if ($failures.Count -gt 0) {
    Write-Output ""
    Write-Output "FAILURES:"
    foreach ($f in $failures) { Write-Output ("  - " + $f) }
    exit 1
}

Write-Output ""
Write-Output "RESULT: OK (4/4)"
exit 0
