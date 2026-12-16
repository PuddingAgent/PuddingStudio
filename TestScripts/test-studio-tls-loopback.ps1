# Windows / PowerShell 7. With -Capture, open an interactive Wireshark window
# for a single synthetic handshake. No system certificate store changes.
[CmdletBinding()]
param([switch]$Capture)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or $PSVersionTable.PSVersion.Major -lt 7) { throw 'Use PowerShell 7 on Windows.' }
$ip = [Net.IPAddress]::Loopback
$server = [Net.Sockets.TcpListener]::new($ip, 443)
$client = [Net.Sockets.TcpClient]::new([Net.Sockets.AddressFamily]::InterNetwork)
$key = [Security.Cryptography.RSA]::Create(2048)
try {
    $server.ExclusiveAddressUse = $true
    $server.Start(1)
    $client.Client.ExclusiveAddressUse = $true
    $client.Client.Bind([Net.IPEndPoint]::new($ip, 0))
    $port = $client.Client.LocalEndPoint.Port
    $dns = 'studio-loopback.test'
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
        "CN=$dns", $key, [Security.Cryptography.HashAlgorithmName]::SHA256,
        [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
    $san.AddDnsName($dns)
    $request.CertificateExtensions.Add($san.Build())
    # Schannel needs a temporary key container. No PersistKeySet and no certificate store import.
    $issued = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-2), [DateTimeOffset]::UtcNow.AddHours(1))
    $pfx = $issued.Export([Security.Cryptography.X509Certificates.X509ContentType]::Pfx)
    try { $cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx) }
    finally { [Array]::Clear($pfx, 0, $pfx.Length); $issued.Dispose() }
    $policy = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
    $policy.TrustMode = 'CustomRootTrust'
    [void]$policy.CustomTrustStore.Add($cert)
    $policy.RevocationMode = 'NoCheck'
    $policy.DisableCertificateDownloads = $true
    $protocol = [Security.Authentication.SslProtocols]::Tls12
    $serverOptions = [Net.Security.SslServerAuthenticationOptions]@{
        ServerCertificate = $cert; EnabledSslProtocols = $protocol; AllowTlsResume = $false }
    $clientOptions = [Net.Security.SslClientAuthenticationOptions]@{
        TargetHost = $dns; EnabledSslProtocols = $protocol; AllowTlsResume = $false; CertificateChainPolicy = $policy }

    if ($Capture) {
        $folder = Join-Path $PSScriptRoot ('../.work/studio-tls/' + [guid]::NewGuid().ToString('N'))
        $folder = (New-Item -ItemType Directory -Path $folder).FullName
        $cap = Join-Path $folder 'studio-tls.pcapng'
        $exe = Join-Path $env:ProgramFiles 'Wireshark/Wireshark.exe'
        $start = [Diagnostics.ProcessStartInfo]::new($exe)
        # ShellExecute launches the interactive GUI without inheriting the outer agent's pipes.
        $start.UseShellExecute = $true
        $start.WorkingDirectory = Split-Path -Parent $exe
        $profileDir = (New-Item -ItemType Directory -Path "$folder/profile").FullName
        # Isolate preferences before the GUI initializes. Title lets the model locate this run by name.
        $label = 'Studio-TLS-' + (Split-Path -Leaf $folder).Substring(0, 8)
        @('gui.update.enabled: FALSE', "gui.prepend_window_title: $label") |
            Set-Content -LiteralPath "$profileDir/preferences" -Encoding ascii
        $filter = "tcp and src host 127.0.0.1 and dst host 127.0.0.1 and port 443 and port $port"
        foreach ($arg in @('-n','-o','gui.update.enabled:FALSE','-k','-i','\Device\NPF_Loopback','-f',$filter,'-a','duration:12','-w',$cap)) {
            $start.ArgumentList.Add($arg)
        }
        $previousDir = $env:WIRESHARK_CONFIG_DIR
        $previousLog = $env:SSLKEYLOGFILE
        try {
            $env:WIRESHARK_CONFIG_DIR = $profileDir
            $env:SSLKEYLOGFILE = $null
            $app = [Diagnostics.Process]::Start($start)
        }
        finally {
            $env:WIRESHARK_CONFIG_DIR = $previousDir
            $env:SSLKEYLOGFILE = $previousLog
        }
        if (!$app) { throw 'Wireshark launch did not return a process.' }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        while (-not (Test-Path -LiteralPath $cap)) {
            if ($app.HasExited -or $clock.Elapsed.TotalSeconds -gt 20) { throw 'Loopback capture did not start.' }
            Start-Sleep -Milliseconds 150
        }
        Start-Sleep -Milliseconds 700
    }

    $accept = $server.AcceptTcpClientAsync()
    $client.Connect($ip, 443)
    $peer = $accept.GetAwaiter().GetResult()
    if ($peer.Client.RemoteEndPoint.Port -ne $port) { throw 'Unexpected endpoint.' }
    $outbound = [Net.Security.SslStream]::new($client.GetStream())
    $inbound = [Net.Security.SslStream]::new($peer.GetStream())
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(8))
    $tasks = [Threading.Tasks.Task[]]@(
        $inbound.AuthenticateAsServerAsync($serverOptions, $deadline.Token)
        $outbound.AuthenticateAsClientAsync($clientOptions, $deadline.Token)
    )
    foreach ($i in 1..2) {
        $index = [Threading.Tasks.Task]::WaitAny($tasks, $deadline.Token)
        $null = $tasks[$index].GetAwaiter().GetResult()
        $tasks = [Threading.Tasks.Task[]]@($tasks | Where-Object { -not $_.IsCompletedSuccessfully })
        if (!$tasks.Count) { break }
    }
    if ($outbound.RemoteCertificate.GetCertHashString() -ne $cert.Thumbprint) { throw 'Unexpected certificate.' }
    $facts = [ordered]@{
        protocol = $outbound.SslProtocol.ToString()
        suite = $outbound.NegotiatedCipherSuite.ToString()
        fingerprint = $cert.GetCertHashString([Security.Cryptography.HashAlgorithmName]::SHA256)
        serial = $cert.SerialNumber
        clientPort = $port
    }
    if ($Capture) {
        $facts | ConvertTo-Json | Set-Content -LiteralPath "$folder/expected.json"
        [pscustomobject]@{processId=$app.Id;windowTitleFilter=$label;capture=$cap;stopAfterSeconds=12} | ConvertTo-Json -Compress
    } else { $facts | ConvertTo-Json }
}
finally {
    foreach ($item in @($inbound, $outbound, $peer, $client, $cert, $key, $deadline, $app)) {
        if ($null -ne $item) { $item.Dispose() }
    }
    $server.Stop()
}
