param([string]$RunId = (Get-Date -Format 'yyyyMMdd-HHmmss'))
$ErrorActionPreference = 'Stop'
$componentRunner = Join-Path $PSScriptRoot 'Invoke-ComponentSuite.ps1'
$builtSuites = @{}
$repo = Split-Path $PSScriptRoot -Parent
if ($RunId -notmatch '^[a-zA-Z0-9_-]+$') { throw 'RunId must be a simple directory name.' }
$run = Join-Path $repo ".work/plugins/$RunId"
$artifacts = Join-Path $run 'artifacts'
New-Item -ItemType Directory -Force $run | Out-Null
function Invoke-Checked([string]$Name, [scriptblock]$Action) {
    & $Action > (Join-Path $run "$Name.log") 2>&1
    if ($LASTEXITCODE -ne 0) { throw "$Name failed. See $run/$Name.log" }
    Write-Host "$Name passed"
}
Push-Location $repo
$previousRoot = $env:PUDDING_PLUGIN_TEST_ROOT
$previousWorker = $env:PUDDING_PLUGIN_WORKER
$previousFixture = $env:PUDDING_PLUGIN_FIXTURE
try {
    $env:PUDDING_PLUGIN_TEST_ROOT = $run
    Invoke-Checked 'runtime-tests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.SdkAndPlugins.Tests' 'Pudding.ToolPlugins.Runtime' $artifacts "$run/runtime-tests-results" }
    Invoke-Checked 'build-worker' { dotnet build Source/Pudding.ToolPlugins.Worker/Pudding.ToolPlugins.Worker.csproj --artifacts-path $artifacts --nologo }
    Invoke-Checked 'build-fixture' { dotnet build Tests/PuddingToolPlugins.Fixture/PuddingToolPlugins.Fixture.csproj --artifacts-path $artifacts --nologo }
    $env:PUDDING_PLUGIN_WORKER = "$artifacts/bin/Pudding.ToolPlugins.Worker/debug/Pudding.ToolPlugins.Worker.exe"
    $env:PUDDING_PLUGIN_FIXTURE = "$artifacts/bin/PuddingToolPlugins.Fixture/debug/Sample.PluginFixture.dll"
    Invoke-Checked 'worker-tests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.PluginsAndApi.IntegrationTests' 'PuddingToolPlugins' $artifacts "$run/worker-tests-results" }
    Invoke-Checked 'host-tests' { & $componentRunner -BuiltSuites $builtSuites 'Pudding.PluginsAndApi.IntegrationTests' 'PuddingToolPlugins.Host' $artifacts "$run/host-tests-results" }
    $sdk = Split-Path $env:PUDDING_PLUGIN_WORKER -Parent
    Invoke-Checked 'build-sdk-example' { dotnet build Samples/ToolPlugins/TextTools/TextTools.csproj --artifacts-path "$run/sample-artifacts" "-p:PuddingPluginSdkDirectory=$sdk" --nologo }
    Write-Host "Plugin acceptance passed. Evidence: $run"
}
finally {
    $env:PUDDING_PLUGIN_TEST_ROOT = $previousRoot
    $env:PUDDING_PLUGIN_WORKER = $previousWorker
    $env:PUDDING_PLUGIN_FIXTURE = $previousFixture
    Pop-Location
}
