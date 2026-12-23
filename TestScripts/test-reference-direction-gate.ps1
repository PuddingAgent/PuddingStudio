# 依赖方向门禁的常驻登记校验。
#
# 背景：根 Directory.Build.targets 的 EnforceReferenceDirection 是 **opt-in** 的——
# 不声明 AllowedProjectReferences 就完全不检查。这带来一个天然漏洞：
# 有人把某组件的声明删掉，门禁就悄悄失效了，而仓库不会报任何错。
# （方案 §4 提到这条，此前未做。）
#
# 两条断言：
#   A. 全仓含 <AllowedProjectReferences> 的项目集合，必须等于下方 $Expected 登记表。
#      —— 删声明 → 红；新增声明未登记 → 也红（强制走一次 review）。
#   B. 已登记契约层组件的自定义边界 target 必须仍在（它们是比白名单更严的全禁规则，
#      一旦被人删掉，契约层就失去编译期保护）。
#
# 任一条失败 → 退出码 1。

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
    'Pudding.DesktopConnection'
    'Pudding.DesktopService'
    'Pudding.DesktopSurface.Browser'
    'Pudding.Ptc'
    'Pudding.Rpc.Protocol'
    'Pudding.ToolPlugins.AgentSdk'
    'Pudding.ToolPlugins.Runtime'
    'Pudding.ToolPlugins.Windows'
    'PuddingAgent'
    'PuddingAgentConfiguration'
    'PuddingAgentDelegation'
    'PuddingAgentHub'
    'PuddingAgentRuntimeBridge'
    'PuddingAgents'
    'PuddingAgentWork'
    'PuddingAuthorization'
    'PuddingBrowser.AgentTools'
    'PuddingBrowser.Authorization'
    'PuddingBrowser.Automation'
    'PuddingCapabilityCatalog'
    'PuddingChatScope'
    'PuddingCliQuota'
    'PuddingCliRuntime'
    'PuddingCodeIndex'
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
    'PuddingConversationReadModel'
    'PuddingCore'
    'PuddingCrypto'
    'PuddingDeepSeekWeb'
    'PuddingDesktop.Diagnostics'
    'PuddingDesktop.Foundation'
    'PuddingDesktop.Guardian'
    'PuddingDiagnostics'
    'PuddingDingTalk'
    'PuddingDomain.Contracts'
    'PuddingEventing'
    'PuddingExecutionResources'
    'PuddingFinance'
    'PuddingFinance.Documents'
    'PuddingFullTextIndex'
    'PuddingFullTextIndex.Cli'
    'PuddingGoalPolicy'
    'PuddingGrep'
    'PuddingHarnessAudit'
    'PuddingHarnessAudit.Cli'
    'PuddingHomeAssistant'
    'PuddingHtml'
    'PuddingHubShim'
    'PuddingIndexChunking'
    'PuddingInvocationPipeline'
    'PuddingLinuxTools'
    'PuddingLlmUsage'
    'PuddingLlmUsage.Storage'
    'PuddingMcp'
    'PuddingMcpHub'
    'PuddingMcpHub.Tests'
    'PuddingMcpServer'
    'PuddingMcpServer.Tests'
    'PuddingMemoryEngine'
    'PuddingMemoryGraph'
    'PuddingModelEvaluation'
    'PuddingModels'
    'PuddingOperatorAccess'
    'PuddingPathFiltering'
    'PuddingPipelineDsl'
    'PuddingPipelinePolicy'
    'PuddingPipelineRouting'
    'PuddingPlatform'
    'PuddingRealtimeAgent'
    'PuddingRetrieval'
    'PuddingRetrieval.Adapters'
    'PuddingRetrieval.Contracts'
    'PuddingRetrievalEval'
    'PuddingRetrievalEvalProbe'
    'PuddingReviews'
    'PuddingRuntime'
    'PuddingScheduling'
    'PuddingSecretReferences'
    'PuddingSlack'
    'PuddingSpeech'
    'PuddingSsh'
    'PuddingTaskRecall.Cli'
    'PuddingTokenization'
    'PuddingToolGuidance'
    'PuddingTools'
    'PuddingVectorIndex'
    'PuddingWorkspace'
    'PuddingWorkspaceIsolation'
    'ReviewAudit'
)

# 契约层：它们的自定义 target 是「全禁」而非白名单，比 PUDDING001 更严
$ContractGuards = [ordered]@{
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

# ---- A. 声明集合必须等于登记表 ----
$found = @()
$roots = @($sourceRoot, (Join-Path $repoRoot 'Tests'), (Join-Path $repoRoot 'Samples'), (Join-Path $repoRoot 'Tools'))
foreach ($p in (Get-ChildItem -Path $roots -Recurse -Filter *.csproj -File)) {
    if ($p.FullName.Substring($repoRoot.Length) -match '[\\/](bin|obj|node_modules|temp|artifacts)[\\/]') { continue }
    $text = [IO.File]::ReadAllText($p.FullName, [Text.Encoding]::UTF8)
    if ($text -match '<AllowedProjectReferences[ >]') {
        $found += $p.BaseName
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
    $csproj = Join-Path (Join-Path $sourceRoot $name) ($name + '.csproj')
    if (-not (Test-Path $csproj)) {
        $failures += ("B: 找不到 $name 的 csproj")
        continue
    }
    $text = [IO.File]::ReadAllText($csproj, [Text.Encoding]::UTF8)
    $guard = $ContractGuards[$name]
    if ($text -notmatch [regex]::Escape($guard)) {
        $failures += ("B: $name 缺少自定义边界 target '$guard'（契约层将失去编译期保护）")
    }
    else {
        $guardResults += $name
    }
}
if ($guardResults.Count -eq $ContractGuards.Count) {
    Write-Output ("PASS B: 契约层自定义边界 target 齐备（" + ($guardResults -join ', ') + "）")
}

if ($failures.Count -gt 0) {
    Write-Output ""
    Write-Output "FAILURES:"
    foreach ($f in $failures) { Write-Output ("  - " + $f) }
    exit 1
}

Write-Output ""
Write-Output "RESULT: OK (2/2)"
exit 0
