#requires -Version 7.0
# Fake packages exercise only rendering, never installation or network access.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$bundle = Join-Path $repo 'Source/PuddingNode.Agent/Distribution/Bundle.ps1'
$work = Join-Path $repo ('.work/node-bundle/' + [guid]::NewGuid().ToString('N'))
foreach ($file in 'linux-x64/pudding-noded','win-x64/pudding-noded.exe') {
    New-Item -Type File -Path (Join-Path $work $file) -Force -Value 'fixture' | Out-Null
}

foreach ($mode in 'plain','tls','mtls') {
    $endpoint = if ($mode -eq 'plain') { 'http://localhost:8211' } else { 'https://localhost:8211' }
    $dest = Join-Path $work $mode
    try {
        & $bundle -Packages $work -Output $dest -Endpoint $endpoint -Transport $mode -Origin http://localhost
        throw "Accepted an HTTP download origin for $mode"
    } catch {
        if ($_.Exception.Message -ne 'Use HTTPS for downloads' -or (Test-Path $dest)) { throw }
    }
    $options = @{}
    if ($mode -ne 'tls') { $options.Transport = $mode }
    & $bundle -Packages $work -Output $dest -Endpoint $endpoint -Origin https://localhost @options
    foreach ($script in 'install.ps1','install.sh','systemd.sh') {
        $text = Get-Content -LiteralPath (Join-Path $dest $script) -Raw
        if (!$text.Contains($endpoint) -or !$text.Contains("--transport '$mode'") -or $text -cmatch '__[A-Z0-9]+__') {
            throw "Wrong endpoint or transport for $script ($mode)"
        }
        if ($script -ne 'systemd.sh' -and !$text.Contains('https://localhost/node/')) { throw "Wrong origin for $script" }
    }
}
try {
    & $bundle -Packages $work -Output "$work/default" -Endpoint http://localhost:8211 -Origin https://localhost
    throw 'Implicit plain transport accepted'
} catch {
    if ($_.Exception.Message -ne 'Transport and endpoint disagree') { throw }
}
Write-Output 'Passed 7 checks: 3 HTTP origin rejections, 3 HTTPS renders and default downgrade rejection.'
