[CmdletBinding(DefaultParameterSetName='Join')]
param(
    [Parameter(Mandatory,ParameterSetName='Join')][string]$Token,
    [Parameter(Mandatory,ParameterSetName='Pipe')][switch]$TokenStdin,
    [Parameter(Mandatory,ParameterSetName='Remove')][switch]$Uninstall,
    [string]$Package,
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
    $expected = [IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA "Pudding\Nodes\$key"))
    if ((Resolve-Path -LiteralPath $base).Path -ne $expected -or (Get-Item -LiteralPath $base).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) { throw 'Invalid install directory' }
    if ($DataDir -and ($root -ne $DataDir -or $service -ne "pudding-noded-$key")) { throw 'Unexpected instance path' }
    $installedExe = Join-Path $base 'bin\pudding-noded.exe'
    $task = Get-ScheduledTask -TaskName $service -TaskPath '\' -ErrorAction SilentlyContinue
    if ($task) {
        if ($task.Actions.Count -ne 1 -or $task.Actions.Execute -ne $installedExe) { throw 'Unexpected scheduled task' }
        Stop-ScheduledTask -InputObject $task
        Unregister-ScheduledTask -InputObject $task -Confirm:$false
    }
    # Task Scheduler can return before the process releases its loaded DLLs.
    Get-Process -Name pudding-noded -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -eq $installedExe } | Wait-Process -Timeout 15
    $identity = Join-Path $root 'node.json'
    if (Test-Path -LiteralPath $identity) { Remove-Item -LiteralPath $identity -Force }
    Remove-Item -LiteralPath $base -Recurse -Force
    Write-Output "Removed $service. Workspaces and receipts retained at $root."
    return
}
if (Test-Path -LiteralPath $base) { throw 'Already installed. Use -DataDir for another instance.' }
$tmp = Join-Path ([IO.Path]::GetTempPath()) ([Guid]::NewGuid().ToString('N'))
New-Item -Path $tmp -ItemType Directory | Out-Null
try {
    $archive = $Package
    if (!$archive) {
        $archive = Join-Path $tmp 'node.zip'
        Invoke-WebRequest -UseBasicParsing -MaximumRedirection 0 -Uri '__ORIGIN__/node/pudding-noded-win-x64.zip' -OutFile $archive
    }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne '__SHA256__') { throw 'Package hash mismatch' }
    $bin = Join-Path $tmp 'bin'
    Expand-Archive -LiteralPath $archive -DestinationPath $bin
    $exe = Join-Path $bin 'pudding-noded.exe'
    $options = if ($DataDir) { @('--data-dir', $DataDir) } else { @() }
    $root, $service = & $exe --instance @options
    if ($LASTEXITCODE -or $service -notmatch '^pudding-noded-[0-9a-f]{16}$') { throw 'Instance initialization failed' }
    if ($TokenStdin) {
        if (![Console]::IsInputRedirected) { throw 'Pipe one pairing code to stdin.' }
        $Token = [Console]::ReadLine()
    }
    if ($Token -notmatch '^([a-zA-Z0-9+/_-]{43}=?|[a-fA-F0-9]{64})$') { throw 'Invalid pairing code.' }
    # Windows PowerShell uses the console input encoding for the child pipe.
    # In a UTF-8 console its BOM corrupts the first characters of the code.
    $previousEncoding = [Console]::InputEncoding
    try {
        if ($previousEncoding.GetPreamble().Length) { [Console]::InputEncoding = [Text.UTF8Encoding]::new($false) }
        $Token | & $exe --data-dir $root --endpoint '__ENDPOINT__' --transport '__TRANSPORT__' --token-stdin --enroll-only
        if ($LASTEXITCODE) { throw 'Enrollment failed' }
    } finally {
        if ($previousEncoding.GetPreamble().Length) { [Console]::InputEncoding = $previousEncoding }
    }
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
    # A scanner may briefly hold the staged executable. Cleanup must not mask the install result.
    try {
        if ((Resolve-Path -LiteralPath $tmp).Path -eq $tmp -and
            [IO.Path]::GetDirectoryName($tmp) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
            !(Get-Item -LiteralPath $tmp -Force).Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $tmp -Recurse -Force
        }
    } catch {
        Write-Warning "Could not clean up the temporary directory '$tmp'. Check permissions and remove it when no longer in use." -WarningAction Continue
    }
}
