param(
    [Parameter(Mandatory)][string]$Provider,
    [Parameter(Mandatory)][uri]$BaseUrl,
    [Parameter(Mandatory)][string]$WorkspaceId,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9_-]+$')][string]$AgentId,
    [Parameter(Mandatory)][pscredential]$Credential,
    [hashtable]$ProviderOptions = @{}
)
$ErrorActionPreference = 'Stop'
if ($BaseUrl.UserInfo -or $BaseUrl.Query -or $BaseUrl.Fragment -or $BaseUrl.AbsolutePath -ne '/' -or
    ($BaseUrl.Scheme -ne 'https' -and !($BaseUrl.Scheme -eq 'http' -and $BaseUrl.IsLoopback))) {
    throw 'Studio 地址应为 HTTPS 或本机 HTTP 根地址。'
}
$directory = Join-Path $env:LOCALAPPDATA 'PuddingStudio/cli-agents/connections'
[IO.Directory]::CreateDirectory($directory) | Out-Null
$profilePath = Join-Path $directory ($AgentId + '.json')
$encoded = @{
    provider = $Provider
    baseUrl = $BaseUrl.GetLeftPart([UriPartial]::Authority)
    workspaceId = $WorkspaceId
    agentId = $AgentId
    ak = $Credential.UserName
    protectedSk = ConvertFrom-SecureString $Credential.Password
    options = $ProviderOptions
} | ConvertTo-Json
$temporary = Join-Path $directory ([guid]::NewGuid().ToString('N') + '.tmp')
try {
    [IO.File]::WriteAllText($temporary, $encoded)
    [IO.File]::Move($temporary, $profilePath, $true)
} finally {
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
$profilePath
