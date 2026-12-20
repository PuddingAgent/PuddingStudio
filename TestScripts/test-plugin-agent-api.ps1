param([string]$RunId = (Get-Date -Format 'yyyyMMdd-HHmmss'))
$ErrorActionPreference = 'Stop'
$componentRunner = Join-Path $PSScriptRoot 'Invoke-ComponentSuite.ps1'
$builtSuites = @{}
$repo = Split-Path $PSScriptRoot -Parent
if ($RunId -notmatch '^[a-zA-Z0-9_-]+$') { throw 'RunId must be a simple directory name.' }
$run = Join-Path $repo ".work/plugin-agent-api/$RunId"
$artifacts = Join-Path $run 'artifacts'
New-Item -ItemType Directory -Force $run | Out-Null
function Invoke-Checked([string]$Name, [scriptblock]$Action) {
    & $Action > (Join-Path $run "$Name.log") 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Name failed. See $run/$Name.log" }
    Write-Host "$Name passed"
}
$previousRoot = $env:PUDDING_PLUGIN_TEST_ROOT
$previousWorker = $env:PUDDING_PLUGIN_WORKER
$previousFixture = $env:PUDDING_PLUGIN_FIXTURE
Push-Location $repo
try {
    Invoke-Checked 'PuddingAgentDelegationTests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.Components.Tests' 'PuddingAgentDelegation' $artifacts "$run/PuddingAgentDelegationTests-results" }
    Invoke-Checked 'Pudding.ToolPlugins.AgentSdkTests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.SdkAndPlugins.Tests' 'Pudding.ToolPlugins.AgentSdk' $artifacts "$run/Pudding.ToolPlugins.AgentSdkTests-results" }
    Invoke-Checked 'Pudding.ToolPlugins.RuntimeTests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.SdkAndPlugins.Tests' 'Pudding.ToolPlugins.Runtime' $artifacts "$run/Pudding.ToolPlugins.RuntimeTests-results" }
    Invoke-Checked 'build-worker' { dotnet build Source/Pudding.ToolPlugins.Worker/Pudding.ToolPlugins.Worker.csproj --artifacts-path $artifacts --nologo -m:2 }
    $env:PUDDING_PLUGIN_TEST_ROOT = $run
    $env:PUDDING_PLUGIN_WORKER = "$artifacts/bin/Pudding.ToolPlugins.Worker/debug/Pudding.ToolPlugins.Worker.exe"
    $env:PUDDING_PLUGIN_FIXTURE = "$artifacts/bin/PuddingToolPlugins.Fixture/debug/Sample.PluginFixture.dll"
    Invoke-Checked 'PuddingPluginAgentApi-integration' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.PluginsAndApi.IntegrationTests' 'PuddingPluginAgentApi' $artifacts "$run/PuddingPluginAgentApi-integration-results" }
    Invoke-Checked 'PuddingToolPlugins-integration' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.PluginsAndApi.IntegrationTests' 'PuddingToolPlugins' $artifacts "$run/PuddingToolPlugins-integration-results" }
    Write-Host "Plugin Agent API acceptance passed. Evidence: $run"
}
finally {
    $env:PUDDING_PLUGIN_TEST_ROOT = $previousRoot
    $env:PUDDING_PLUGIN_WORKER = $previousWorker
    $env:PUDDING_PLUGIN_FIXTURE = $previousFixture
    Pop-Location
}
