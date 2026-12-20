<#
.SYNOPSIS
    Freeze the pre-consolidation inventory from a clean checkout of the base revision.
.DESCRIPTION
    Build requires the GM submodule and the built admin SPA. Use a new RunId for
    each build. Run can be partitioned with -ProjectName. Report reads one TRX
    per runnable project and refuses missing, empty, aborted or ambiguous runs.
    Live tests that can access local credentials are discovered, never executed.
    Copy this script into TestScripts at the original revision and run it with
    -Mode Build, -Mode Run, then -Mode Report. The report is written to
    temp/test-out/<RunId>/baseline.json. Only the JSON belongs in version control.
#>
param(
    [Parameter(Mandatory)][ValidateSet('Build','Run','Report')][string]$Mode,
    [ValidatePattern('^[a-zA-Z0-9_-]+$')][string]$RunId = 'p0',
    [string[]]$ProjectName
)

$Revision = 'fb6ab8913c08a13f5da6dec98ee57666cd37991e'

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root "temp/build/$RunId"
$results = Join-Path $root "temp/test-out/$RunId"
$smoke = 'Tests/PuddingBrowser.WebView2.Smoke/PuddingBrowser.WebView2.Smoke.csproj'
$liveSuites = 'PuddingRuntimeTests','PuddingDeepSeekWebTests','HarnessAgent.Core.Tests'
$tests = @(git -C $root ls-tree -r --name-only $Revision -- Source Tests |
    Where-Object { $_ -match 'Tests\.csproj$' } | Sort-Object)
if ($LASTEXITCODE -ne 0 -or $tests.Count -ne 119 -or !(Test-Path (Join-Path $root $smoke))) {
    throw 'Expected 119 original test projects and the WebView2 smoke executable.'
}

if ($Mode -ne 'Report' -and ((git -C $root rev-parse HEAD) -ne $Revision -or (git -C $root status --porcelain -uno))) {
    throw 'Build and run the original, clean revision before freezing the baseline.'
}

if ($Mode -eq 'Build') {
    if (Test-Path $artifacts) { throw 'Select a fresh RunId.' }
    $builder = Join-Path $root 'temp/builder'
    New-Item -ItemType Directory -Force $builder,$results | Out-Null
    $solution = Join-Path $builder "$RunId.slnx"
    $projects = ([xml](Get-Content (Join-Path $root 'PuddingAgentNetwork.slnx') -Raw)).Solution.Folder.Project.Path
    @(
        '<Solution>'
        ($projects + $tests) | Sort-Object -Unique | Where-Object { $_ } |
            ForEach-Object { '  <Project Path="../../' + $_ + '" />' }
        '</Solution>'
    ) | Set-Content $solution -Encoding UTF8
    & dotnet build $solution --artifacts-path $artifacts -m:1 -p:RuntimeIdentifiers=win-x64 *> "$results/build.log"
    if ($LASTEXITCODE) { throw "Build failed, see $results/build.log" }
    return
}

function Find-TestAssembly([string]$Name) {
    # FoundationTests pins BaseOutputPath even when --artifacts-path is specified.
    $bin = if ($Name -eq 'PuddingDesktop.FoundationTests') { "$root/temp/build/winui3/bin" } else { "$artifacts/bin" }
    $dll = @(Get-ChildItem -LiteralPath "$bin/$Name" -Directory -Filter 'debug*' |
        ForEach-Object { Get-ChildItem -LiteralPath $_.FullName -File -Filter "$Name.dll" })
    if ($dll.Count -ne 1) { throw "Expected one Debug assembly for $Name" }
    return $dll[0]
}

function Invoke-OfflineTests([string]$Name, [string]$Directory) {
    $dll = Find-TestAssembly $Name
    if (Test-Path $Directory) { throw "Result directory already exists for $Name" }
    New-Item -ItemType Directory $Directory | Out-Null
    $log = Join-Path $Directory 'test.log'
    if (Test-Path (Join-Path $dll.DirectoryName 'testhost.dll')) {
        $runner = 'VSTest'
        if ($Name -in $liveSuites) {
            & dotnet vstest $dll.FullName --ListFullyQualifiedTests "--ListTestsTargetPath:$Directory/live.txt" --TestCaseFilter:TestCategory=Live *> "$Directory/discovery.log"
            if ($LASTEXITCODE -or !(Get-Content "$Directory/live.txt")) { throw "Live discovery failed for $Name" }
        }
        & dotnet vstest $dll.FullName --TestCaseFilter:TestCategory!=Live --Logger:trx "--ResultsDirectory:$Directory" *> $log
    } else {
        $runner = 'MTP'
        & dotnet $dll.FullName --filter 'TestCategory!=Live' --report-trx --results-directory $Directory *> $log
    }
    $code = $LASTEXITCODE
    @{ runner = $runner; exitCode = $code } | ConvertTo-Json | Set-Content "$Directory/run.json" -Encoding UTF8
    Write-Host "$Name $runner exit=$code"
}

if ($Mode -eq 'Run') {
    $names = @($tests | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) })
    if (!$ProjectName) { $ProjectName = $names }
    $previousRoot = $env:PUDDING_PLUGIN_TEST_ROOT
    $previousWorker = $env:PUDDING_PLUGIN_WORKER
    $previousFixture = $env:PUDDING_PLUGIN_FIXTURE
    try {
        $env:PUDDING_PLUGIN_TEST_ROOT = "$results/plugins"
        $env:PUDDING_PLUGIN_WORKER = "$artifacts/bin/Pudding.ToolPlugins.Worker/debug/Pudding.ToolPlugins.Worker.exe"
        $env:PUDDING_PLUGIN_FIXTURE = "$artifacts/bin/PuddingToolPlugins.Fixture/debug/Sample.PluginFixture.dll"
        foreach ($name in $ProjectName) {
            if ($name -notin $names) { throw "Unknown test project $name" }
            Invoke-OfflineTests $name "$results/trx/$name"
        }
    } finally {
        $env:PUDDING_PLUGIN_TEST_ROOT = $previousRoot
        $env:PUDDING_PLUGIN_WORKER = $previousWorker
        $env:PUDDING_PLUGIN_FIXTURE = $previousFixture
    }
    return
}

function Read-TestCounts([string]$Project) {
    $name = [IO.Path]::GetFileNameWithoutExtension($Project)
    $directory = "$results/trx/$name"
    $run = Get-Content "$directory/run.json" -Raw -Encoding UTF8 | ConvertFrom-Json
    $trx = @(Get-ChildItem -LiteralPath $directory -File -Filter '*.trx')
    if ($trx.Count -ne 1) { throw "Expected exactly one TRX for $name" }
    $doc = [xml][IO.File]::ReadAllText($trx[0].FullName)
    $summary = $doc.TestRun.ResultSummary
    $cases = @($doc.TestRun.Results.UnitTestResult)
    $passed = @($cases | Where-Object outcome -eq 'Passed').Count
    # VSTest can report Counters.notExecuted=0 even with NotExecuted rows.
    $skipped = @($cases | Where-Object outcome -eq 'NotExecuted').Count
    $failed = @($cases | Where-Object outcome -eq 'Failed')
    $failureCode = if ($run.runner -eq 'MTP') { 2 } else { 1 }
    $expectedExit = if ($failed.Count) { $failureCode } else { 0 }
    if ($run.runner -notin 'MTP','VSTest' -or
        $summary.outcome -notin 'Completed','Failed','Passed' -or
        ($summary.outcome -eq 'Failed') -ne ($failed.Count -gt 0) -or
        $run.exitCode -ne $expectedExit -or !$cases.Count -or
        $cases.Count -ne [int]$summary.Counters.total -or
        $passed -ne [int]$summary.Counters.passed -or
        $failed.Count -ne [int]$summary.Counters.failed -or
        $cases.Count -ne ($passed + $skipped + $failed.Count)) {
        throw "Incomplete or inconsistent run for $name (exit $($run.exitCode), $($summary.outcome))"
    }
    $methods = @{}
    foreach ($test in $doc.TestRun.TestDefinitions.UnitTest) {
        $methods[$test.id] = $test.TestMethod.className + '.' + $test.TestMethod.name
    }
    $red = @(foreach ($case in $failed) {
        if (!$methods[$case.testId]) { throw "Unresolved failure in $name" }
        $methods[$case.testId]
    })
    $live = @()
    if (Test-Path "$directory/live.txt") { $live = @(Get-Content "$directory/live.txt" -Encoding UTF8 | Sort-Object) }
    if ($name -in $liveSuites -and !$live.Count) {
        throw "Missing Live discovery for $name"
    }
    [ordered]@{
        project = $Project
        runner = $run.runner
        total = $cases.Count
        passed = $passed
        skipped = $skipped
        failed = $failed.Count
        failures = @($red | Sort-Object)
        excludedLive = $live
    }
}

$projects = [ordered]@{}
foreach ($project in $tests) {
    $projects.Add([IO.Path]::GetFileNameWithoutExtension($project), (Read-TestCounts $project))
}
$projects.Add([IO.Path]::GetFileNameWithoutExtension($smoke), [ordered]@{
    project = $smoke
    runner = 'ManualSmoke'
    total = 0
    passed = 0
    skipped = 0
    failed = 0
    failures = @()
    excludedLive = @()
})
$counts = [ordered]@{}
foreach ($key in 'total','passed','skipped','failed') {
    $counts[$key] = [int](($projects.Values | ForEach-Object { $_[$key] }) | Measure-Object -Sum).Sum
}
$counts.excludedLive = [int](($projects.Values | ForEach-Object { $_.excludedLive.Count }) | Measure-Object -Sum).Sum
$report = [ordered]@{
    revision = $Revision
    filter = 'TestCategory!=Live'
    projectCount = $projects.Count
    trxCount = $tests.Count
    counts = $counts
    projects = $projects
}
$json = $report | ConvertTo-Json -Depth 8
[IO.File]::WriteAllText("$results/baseline.json", $json + [Environment]::NewLine, [Text.UTF8Encoding]::new($false))
$counts
