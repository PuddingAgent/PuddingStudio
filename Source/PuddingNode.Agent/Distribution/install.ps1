[CmdletBinding(DefaultParameterSetName='Join')]
param(
    [Parameter(Mandatory,ParameterSetName='Join')][string]$Token,
    [Parameter(Mandatory,ParameterSetName='Remove')][switch]$Uninstall,
    [string]$DataDir
)
$ErrorActionPreference = 'Stop'
$key = 'default'
if ($DataDir) {
    $DataDir = [IO.Path]::GetFullPath($DataDir).TrimEnd('\')
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $digest = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($DataDir.ToUpperInvariant()))
        $key = [BitConverter]::ToString($digest,0,8).Replace('-','')
    } finally { $sha.Dispose() }
}
$base = Join-Path $env:LOCALAPPDATA "Pudding\Nodes\$key"
$metadata = Join-Path $base 'instance.txt'
if ($Uninstall) {
    $root, $service = Get-Content -LiteralPath $metadata -Encoding UTF8
    if ($service -notmatch '^pudding-noded-[0-9a-f]{16}$' -or ![IO.Path]::IsPathRooted($root)) { throw 'Invalid instance' }
    Stop-ScheduledTask -TaskName $service
    Unregister-ScheduledTask -TaskName $service -Confirm:$false
    Remove-Item -LiteralPath (Join-Path $root 'node.json') -Force
    $expected = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA "Pudding\Nodes\$key"))
    if ((Resolve-Path -LiteralPath $base).Path -ne $expected -or (Get-Item -LiteralPath $base).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Invalid install directory' }
    Remove-Item -LiteralPath $base -Recurse -Force
    Write-Output "Removed $service. Workspaces and receipts retained at $root."
    return
}
if (Test-Path -LiteralPath $base) { throw 'Already installed. Use -DataDir for another instance.' }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
New-Item -Path $tmp -ItemType Directory | Out-Null
try {
    $archive = Join-Path $tmp 'node.zip'
    Invoke-WebRequest -UseBasicParsing -Uri '__ORIGIN__/node/pudding-noded-win-x64.zip' -OutFile $archive
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne '__SHA256__') { throw 'Package hash mismatch' }
    $bin = Join-Path $tmp 'bin'
    Expand-Archive -LiteralPath $archive -DestinationPath $bin
    $exe = Join-Path $bin 'pudding-noded.exe'
    $options = if ($DataDir) { @('--data-dir', $DataDir) } else { @() }
    $root, $service = & $exe --instance @options
    if ($LASTEXITCODE -or $service -notmatch '^pudding-noded-[0-9a-f]{16}$') { throw 'Instance initialization failed' }
    $Token | & $exe --data-dir $root --endpoint '__ENDPOINT__' --transport '__TRANSPORT__' --token-stdin --enroll-only
    if ($LASTEXITCODE) { throw 'Enrollment failed' }
    New-Item -ItemType Directory -Path $base | Out-Null
    Copy-Item -LiteralPath $bin -Destination (Join-Path $base 'bin') -Recurse
    Set-Content -LiteralPath $metadata -Value @($root,$service) -Encoding UTF8
    $action = New-ScheduledTaskAction -Execute (Join-Path $base 'bin\pudding-noded.exe') -Argument ('--data-dir "' + $root + '"')
    $user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
    $settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
    Register-ScheduledTask -TaskName $service -Action $action -Trigger $trigger -Settings $settings -User $user | Out-Null
    Start-ScheduledTask -TaskName $service
} finally {
    if ((Resolve-Path -LiteralPath $tmp).Path -eq $tmp -and [IO.Path]::GetDirectoryName($tmp) -eq [IO.Path]::GetTempPath().TrimEnd('\')) {
        Remove-Item -LiteralPath $tmp -Recurse -Force
    }
}
