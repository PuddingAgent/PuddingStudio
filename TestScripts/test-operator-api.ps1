param([string]$RunId = (Get-Date -Format 'yyyyMMdd-HHmmss'))
$ErrorActionPreference = 'Stop'
$componentRunner = Join-Path $PSScriptRoot 'Invoke-ComponentSuite.ps1'
$builtSuites = @{}
$repo = Split-Path $PSScriptRoot -Parent
if ($RunId -notmatch '^[a-zA-Z0-9_-]+$') { throw 'RunId must be a simple directory name.' }
$run = Join-Path $repo ".work/operator-api/$RunId"
$artifacts = Join-Path $run 'artifacts'
New-Item -ItemType Directory -Force $run | Out-Null
function Invoke-Checked([string]$Name, [scriptblock]$Action) {
    & $Action > (Join-Path $run "$Name.log") 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Name failed. See $run/$Name.log" }
    Write-Host "$Name passed"
}
$previousRoot = $env:PUDDING_PLUGIN_TEST_ROOT
$previousWorker = $env:PUDDING_PLUGIN_WORKER
Push-Location $repo
try {
    Invoke-Checked 'PuddingOperatorAccessTests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.Components.Tests' 'PuddingOperatorAccess' $artifacts "$run/PuddingOperatorAccessTests-results" }
    Invoke-Checked 'Pudding.Api.SdkTests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.SdkAndPlugins.Tests' 'Pudding.Api.Sdk' $artifacts "$run/Pudding.Api.SdkTests-results" }
    Invoke-Checked 'Pudding.ToolPlugins.AgentSdkTests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.SdkAndPlugins.Tests' 'Pudding.ToolPlugins.AgentSdk' $artifacts "$run/Pudding.ToolPlugins.AgentSdkTests-results" }
    Invoke-Checked 'Pudding.ToolPlugins.RuntimeTests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.SdkAndPlugins.Tests' 'Pudding.ToolPlugins.Runtime' $artifacts "$run/Pudding.ToolPlugins.RuntimeTests-results" }
    Invoke-Checked 'build-worker' { dotnet build Source/Pudding.ToolPlugins.Worker/Pudding.ToolPlugins.Worker.csproj --artifacts-path $artifacts --nologo -m:2 }
    $env:PUDDING_PLUGIN_TEST_ROOT = $run
    $env:PUDDING_PLUGIN_WORKER = "$artifacts/bin/Pudding.ToolPlugins.Worker/debug/Pudding.ToolPlugins.Worker.exe"
    Invoke-Checked 'PuddingOperatorApi-integration' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.PluginsAndApi.IntegrationTests' 'PuddingOperatorApi' $artifacts "$run/PuddingOperatorApi-integration-results" }
    Write-Host "Operator API acceptance passed. Evidence: $run"
}
finally {
    $env:PUDDING_PLUGIN_TEST_ROOT = $previousRoot
    $env:PUDDING_PLUGIN_WORKER = $previousWorker
    Pop-Location
}
