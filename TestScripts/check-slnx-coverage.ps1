<#
.SYNOPSIS
    Verify complete, disjoint solution membership and folder placement, including untracked projects.
#>
[CmdletBinding()]
param([switch]$SelfTest)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$mini = 'Source/PuddingCodeIndexer.Cli/TestFixtures/MiniProject/MiniProject.csproj'
$gm = 'external/github.hyfree.GM/github.hyfree.GM/github.hyfree.GM.csproj'

function Get-ExpectedFolder([string]$Path) {
    switch -Regex ($Path) {
        '^Source/.+Tests\.csproj$' { return 'FORBIDDEN' }
        '^(TestScripts/|Tests/HarnessAgent\.Cli/|Source/Pudding(HomeAssistant\.Probe|Ssh(\.Probe)?)/)' { return '/Probes/' }
        '^(Tools/|Source/Pudding(CodeIndexer\.Cli|CodexService|FullTextIndex\.Cli|MemoryEngineBenchmarks)/)' { return '/Tools/' }
        '^Tests/Fixtures/Archived/' { return '/Tests/Fixtures/' }
        '^Tests/(Mcp\.Cli|Pudding\.TestCommon|PuddingToolPlugins\.Fixture|PuddingBrowser\.TestSite|PuddingRecovery\.SchemaProbe)/' { return '/Tests/Fixtures/' }
        '^Tests/' { return '/Tests/' }
        '^Samples/' { return '/Samples/' }
        default { return '/Source/' }
    }
}

function Test-SolutionInventory([string[]]$Projects, [xml]$Main, [xml]$Probes) {
    $expected = @{}
    foreach ($path in $Projects) {
        if ($path -eq $mini) { continue }
        $expected[$path] = Get-ExpectedFolder $path
        if ($expected[$path] -eq 'FORBIDDEN') { "test under Source: $path" }
    }
    $seen = @{}
    foreach ($solution in @($Main, $Probes)) {
        $isProbe = [object]::ReferenceEquals($solution, $Probes)
        foreach ($project in $solution.SelectNodes('//Project')) {
            $path = $project.GetAttribute('Path').Replace('\', '/')
            $folder = $project.ParentNode.GetAttribute('Name')
            if ($seen.ContainsKey($path)) { "duplicate: $path" }
            $seen[$path] = $true
            if (!$expected.ContainsKey($path)) { "missing on disk or excluded: $path" }
            elseif ($expected[$path] -ne $folder -or $isProbe -ne ($folder -eq '/Probes/')) {
                "wrong solution or folder: $path in $folder, expected $($expected[$path])"
            }
        }
    }
    foreach ($path in $expected.Keys) {
        if (!$seen.ContainsKey($path)) { "unregistered: $path" }
    }
}

if ($SelfTest) {
    $p = 'Source/A/A.csproj'
    $q = 'TestScripts/B/B.csproj'
    $a = "<Solution><Folder Name='/Source/'><Project Path='$p'/></Folder></Solution>"
    $b = "<Solution><Folder Name='/Probes/'><Project Path='$q'/></Folder></Solution>"
    $files = @($p, $q, $mini)
    if (@(Test-SolutionInventory $files $a $b).Count) { throw 'clean control failed' }
    if (!(Test-SolutionInventory ($files + 'Tests/C.csproj') $a $b)) { throw 'unregistered control failed' }
    if (!(Test-SolutionInventory @($p) $a $b)) { throw 'dead link control failed' }
    if (!(Test-SolutionInventory $files $a.Replace('/Source/', '/Tests/') $b)) { throw 'folder control failed' }
    if (!(Test-SolutionInventory $files $b $a)) { throw 'solution control failed' }
    if (!(Test-SolutionInventory $files $a.Replace('</Folder>', "<Project Path='$p'/></Folder>") $b)) { throw 'duplicate control failed' }
    if (!(Test-SolutionInventory @('Source/A/ATests.csproj', $q) $a.Replace('A.csproj','ATests.csproj') $b)) { throw 'Source test control failed' }
    Write-Host 'PASS: solution coverage controls'
    exit 0
}

function Get-Projects([string]$Directory) {
    foreach ($entry in Get-ChildItem -LiteralPath $Directory -Force) {
        if ($entry.PSIsContainer) {
            if ($entry.Name -in @('bin','obj','node_modules','packages','.vs','.git','.work','artifacts','temp','pub','dist')) { continue }
            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) { continue }
            Get-Projects $entry.FullName
        }
        elseif ($entry.Extension -eq '.csproj') {
            $entry.FullName.Substring($root.Length + 1).Replace('\','/')
        }
    }
}

$projects = @(foreach ($folder in 'Source','Tests','Samples','Tools','TestScripts') {
    Get-Projects (Join-Path $root $folder)
})
if (Test-Path -LiteralPath (Join-Path $root $gm) -PathType Leaf) { $projects += $gm }
[xml]$main = [IO.File]::ReadAllText((Join-Path $root 'PuddingAgentNetwork.slnx'))
[xml]$probes = [IO.File]::ReadAllText((Join-Path $root 'PuddingProbes.slnx'))
Write-Host ("PROJECT_COUNT={0} MAIN={1} PROBES={2}" -f $projects.Count, $main.SelectNodes('//Project').Count, $probes.SelectNodes('//Project').Count)
if (!$projects.Count -or !$main.SelectNodes('//Project').Count -or !$probes.SelectNodes('//Project').Count) { exit 3 }
$issues = @(Test-SolutionInventory $projects $main $probes)
if ($issues.Count) {
    $issues | Sort-Object | ForEach-Object { Write-Host "FAIL: $_" }
    exit 1
}
Write-Host 'PASS: solution membership and placement'
exit 0
