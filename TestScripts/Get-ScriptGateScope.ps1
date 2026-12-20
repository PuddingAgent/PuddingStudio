# Shared by C-5/6/7. Enumerate once. Never execute a scanned script.
# Windows PowerShell checks the default group. Only a real #requires directive
# can move a file into the pwsh group. Python stays in the default group.
[CmdletBinding()]
param(
    [string]$Root,
    [string[]]$ExcludeDir,
    [bool]$Recursive,
    [switch]$IncludePython,
    [string]$Gate,
    [string[]]$BatchPaths,
    [System.Collections.IDictionary]$Options
)
$ErrorActionPreference = 'Stop'
$localFiles = @()
$coreFiles = @()
$report = @()
$code = 0
$rootPath = (Resolve-Path -LiteralPath $Root).ProviderPath
if ($Options.CoreBatch) {
    if ($PSVersionTable.PSVersion.Major -lt 7) { throw 'Core batch requires pwsh 7+' }
    $localFiles = @(foreach ($encoded in $BatchPaths) {
        $path = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($encoded))
        Get-Item -LiteralPath $path
    })
    return [pscustomobject]@{ Files = $localFiles; Report = @(); ExitCode = 0 }
}
$all = Get-ChildItem -LiteralPath $rootPath -File -Recurse:$Recursive |
    Where-Object { $_.Extension -eq '.ps1' -or ($IncludePython -and $_.Extension -eq '.py') } |
    Sort-Object FullName
foreach ($file in $all) {
    $skip = $false
    foreach ($seg in ($file.FullName -split '[\\/]')) {
        if ($ExcludeDir -contains $seg) { $skip = $true; break }
    }
    if ($skip) { continue }
    if ($PSVersionTable.PSVersion.Major -lt 7 -and $file.Extension -eq '.ps1') {
        $ast = [System.Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$null, [ref]$null)
        $required = $ast.ScriptRequirements.RequiredPSVersion
        if ($required -and $required.Major -ge 7) {
            $coreFiles += [pscustomobject]@{ File = $file; Version = $required }
            continue
        }
    }
    $localFiles += $file
}

if ($coreFiles.Count) {
    $pwsh = Get-Command pwsh.exe -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($pwsh) {
        $childArgs = @('-NoProfile', '-NonInteractive', '-File', $Gate, '-Root', $rootPath, '-CoreBatch')
        foreach ($key in 'NoRecurse', 'StrictCommands', 'StrictPaths', 'AllowUnrunnable') {
            if ($Options[$key]) { $childArgs += "-$key" }
        }
        if ($Options.ContainsKey('MaxReport')) { $childArgs += @('-MaxReport', $Options.MaxReport) }
        # Pass the exact file set on stdin. ASCII transport keeps non-ASCII filenames
        # intact across the Windows PowerShell -> pwsh native pipeline.
        $paths = foreach ($entry in $coreFiles) {
            [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($entry.File.FullName))
        }
        $report = @($paths | & $pwsh.Source @childArgs)
        $code = $LASTEXITCODE
        $counts = @($report | Where-Object { $_ -match '^FILES=(\d+) ' })
        if ($code -eq 0 -and ($counts.Count -ne 1 -or $counts[0] -notmatch "^FILES=$($coreFiles.Count) ")) {
            $report += 'FAIL-CLOSED: pwsh did not report the requested file count'
            $code = 3
        }
    }
    elseif ($Options.AllowUnrunnable) {
        # Preserve C-5's explicit opt-out and its UNRUNNABLE inventory.
        $localFiles += $coreFiles.File
    }
    else {
        # Only the runner can opt into its named, version-pinned environment baseline.
        # A same-named file in a subfolder or a new/higher requirement is not covered.
        $baseline = $Options.PS7Baseline -split ','
        foreach ($entry in $coreFiles) {
            $file = $entry.File
            if ($entry.Version -eq [version]'7.0' -and $file.DirectoryName -eq $PSScriptRoot -and $baseline -contains $file.Name) {
                $report += "BASELINE: pwsh unavailable, requires PS 7.0, unchecked: $($file.Name)"
            }
            else {
                $report += "FAIL: pwsh unavailable, requires PS $($entry.Version): $($file.FullName)"
                $code = 1
            }
        }
        if ($code -eq 0) {
            $report += "BASELINE_PS7=$($coreFiles.Count) REASON=pwsh_unavailable"
            if (-not $localFiles.Count) {
                $report += 'FAIL-CLOSED: no files checked outside the environment baseline'
                $code = 3
            }
        }
    }
}
[pscustomobject]@{ Files = $localFiles; Report = $report; ExitCode = $code }
