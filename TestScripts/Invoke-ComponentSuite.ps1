# Each acceptance run shares one build cache and requests a fresh TRX per component.
param(
    [Parameter(Mandatory)][string]$Suite,
    [Parameter(Mandatory)][string]$Component,
    [Parameter(Mandatory)][string]$ArtifactsPath,
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [string]$CaseFilter,
    [hashtable]$BuiltSuites = @{}
)

$project = Join-Path (Split-Path -Parent $PSScriptRoot) "Tests/$Suite/$Suite.csproj"
$key = "$project|$ArtifactsPath"
if (!$BuiltSuites.ContainsKey($key)) {
    & dotnet build $project --artifacts-path $ArtifactsPath -p:CollectCoverage=false --nologo -m:2
    if ($LASTEXITCODE -ne 0) { throw "Build failed for $Suite" }
    $BuiltSuites[$key] = $true
}

$filter = "TestCategory=Component.$Component&TestCategory!=Live"
if ($CaseFilter) { $filter += "&($CaseFilter)" }
$report = [guid]::NewGuid().ToString('N') + '.trx'
& dotnet test $project --no-build --no-restore --artifacts-path $ArtifactsPath --nologo `
    -p:CollectCoverage=false --filter $filter --results-directory $ResultsDirectory `
    --logger "trx;LogFileName=$report"
if ($LASTEXITCODE -ne 0) { throw "Tests failed for $Suite ($filter)" }
$trx = [xml][IO.File]::ReadAllText((Join-Path $ResultsDirectory $report))
if ([int]$trx.TestRun.ResultSummary.Counters.executed -le 0) { throw "No tests executed for $filter" }
