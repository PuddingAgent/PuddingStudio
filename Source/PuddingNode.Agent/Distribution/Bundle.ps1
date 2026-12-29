# Build static /node assets. Public download origin and gRPC endpoint may have different ports.
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Packages,
    [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$Origin,
    [Parameter(Mandatory)][string]$Endpoint,
    [ValidateSet("plain","tls","mtls")][string]$Transport = "tls"
)
$ErrorActionPreference = 'Stop'
foreach ($value in @($Origin,$Endpoint)) {
    if ($value -cnotmatch '^https?://[a-zA-Z0-9.\[\]:-]+$' -or !([uri]$value).IsWellFormedOriginalString()) {
        throw "Expected an absolute HTTP(S) origin without a path."
    }
}
if (($Transport -eq 'plain') -ne $Endpoint.StartsWith("http://")) { throw "Transport and endpoint disagree" }
if (!$Origin.StartsWith("https://", [StringComparison]::Ordinal)) { throw "Use HTTPS for downloads" }
$Transport = $Transport.ToLowerInvariant()
if ($Transport -eq 'plain') { Write-Warning 'Plain HTTP/2 sends credentials unencrypted. Trusted networks only.' }
$dest = (New-Item -ItemType Directory -Path $Output -Force).FullName
foreach ($platform in 'linux-x64','win-x64') {
    $linux = $platform -eq 'linux-x64'
    $extension = if ($linux) { 'tar.gz' } else { 'zip' }
    $scripts = if ($linux) { 'install.sh','systemd.sh' } else { 'install.ps1' }
    $binary = if ($linux) { 'pudding-noded' } else { 'pudding-noded.exe' }
    $dir = Join-Path $Packages $platform
    if (!(Test-Path -LiteralPath (Join-Path $dir $binary))) { throw "Missing $platform publish directory" }
    $archive = Join-Path $dest "pudding-noded-$platform.$extension"
    tar -a -cf $archive -C $dir .
    if ($LASTEXITCODE) { throw "Archive creation failed" }
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    foreach ($script in $scripts) {
        $content = [IO.File]::ReadAllText((Join-Path $PSScriptRoot $script))
        $content = $content.Replace('__ORIGIN__', $Origin).Replace('__ENDPOINT__', $Endpoint).Replace('__TRANSPORT__', $Transport).Replace('__SHA256__', $hash)
        [IO.File]::WriteAllText((Join-Path $dest $script), $content, [Text.UTF8Encoding]::new($false))
    }
}
