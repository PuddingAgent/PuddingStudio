using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using PuddingExecution.Contracts;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

internal sealed class ControlClient(NodeConfig config) : IDisposable
{
    private readonly SocketsHttpHandler _handler = new()
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        KeepAlivePingDelay = TimeSpan.FromSeconds(20), KeepAlivePingTimeout = TimeSpan.FromSeconds(10)
    };
    private readonly Metadata _headers = new();
    private X509Certificate2? _root, _certificate;
    private GrpcChannel? _channel;

    private NodeChannel.NodeChannelClient Open(bool enrolled)
    {
        config.Validate();
        if (config.RootCertificate is { } root)
        {
            _root = X509CertificateLoader.LoadCertificate(root);
            _handler.SslOptions.CertificateChainPolicy = new()
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { _root },
                DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck
            };
        }
        if (enrolled)
        {
            if (config.TransportMode == TransportMode.Mtls)
            {
                using var key = ECDsa.Create();
                key.ImportPkcs8PrivateKey(config.PrivateKey!, out _);
                using var publicPart = X509CertificateLoader.LoadCertificate(config.Certificate!);
                using var matched = publicPart.CopyWithPrivateKey(key);
                // Schannel requires a named key container for the TLS handshake.
                _certificate = OperatingSystem.IsWindows()
                    ? X509CertificateLoader.LoadPkcs12(matched.Export(X509ContentType.Pfx), null)
                    : publicPart.CopyWithPrivateKey(key);
                _handler.SslOptions.ClientCertificates = new() { _certificate };
            }
            else if (config.NodeToken is { Length: 32 } token)
                _headers.Add("authorization", "Bearer " + Convert.ToBase64String(token));
            else throw new InvalidDataException();
        }
        _channel = GrpcChannel.ForAddress(config.Endpoint, new GrpcChannelOptions
        {
            HttpHandler = _handler, MaxReceiveMessageSize = 4 * 1024 * 1024,
            MaxSendMessageSize = 4 * 1024 * 1024
        });
        return new(_channel);
    }

    public async Task EnrollAsync(byte[] token, string instance, CancellationToken ct)
    {
        if (token.Length != 32) throw new ArgumentException(nameof(token));
        var client = Open(false);
        using var key = config.TransportMode == TransportMode.Mtls ? ECDsa.Create(ECCurve.NamedCurves.nistP256) : null;
        var fingerprint = SHA256.HashData(Encoding.UTF8.GetBytes(Environment.MachineName + "/" + instance));
        var request = new JoinRequest
        {
            Token = ByteString.CopyFrom(token), HardwareFingerprint = Convert.ToHexStringLower(fingerprint)
        };
        if (key != null) request.CsrDer = ByteString.CopyFrom(
            new CertificateRequest("CN=pending", key, HashAlgorithmName.SHA256).CreateSigningRequest());
        var reply = await client.JoinAsync(request, deadline: DateTime.UtcNow.AddSeconds(30), cancellationToken: ct);
        if (key != null && reply.NodeToken.IsEmpty)
        {
            using var cert = X509CertificateLoader.LoadCertificate(reply.CertificateDer.Span);
            using var matched = cert.CopyWithPrivateKey(key);
            config.Certificate = cert.RawData;
            config.PrivateKey = key.ExportPkcs8PrivateKey();
        }
        else if (key == null && reply.CertificateDer.IsEmpty && reply.NodeToken.Length == 32)
            config.NodeToken = reply.NodeToken.ToByteArray();
        else throw new InvalidDataException();
    }

    internal static TimeSpan Backoff(int failures, double jitter) =>
        TimeSpan.FromSeconds(Math.Min(60, (1 << Math.Clamp(failures, 0, 6)) * (0.8 + 0.4 * jitter)));

    public async Task RunAsync(NodeEngine engine, Capability[] facts, Action<string> log, CancellationToken ct)
    {
        var client = Open(true);
        int failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await StreamAsync(client, engine, facts, () =>
                {
                    failures = 0;
                    log("Connected");
                }, ct);
            }
            catch (RpcException ex) when (ex.StatusCode is StatusCode.PermissionDenied or StatusCode.Unauthenticated)
            {
                log("Node authentication denied");
                throw;
            }
            catch (Exception ex) when (ex is IOException or RpcException or OperationCanceledException or
                                       InvalidDataException or LimitException or HttpRequestException)
            {
                if (ct.IsCancellationRequested) break;
                log("Disconnected: " + ex.GetType().Name);
            }
            await Task.Delay(Backoff(failures++, Random.Shared.NextDouble()), ct);
        }
    }

    private async Task StreamAsync(NodeChannel.NodeChannelClient client, NodeEngine engine, Capability[] facts,
        Action connected, CancellationToken ct)
    {
        using var link = CancellationTokenSource.CreateLinkedTokenSource(ct);
        link.CancelAfter(TimeSpan.FromSeconds(20));
        using var stream = client.Connect(_headers, cancellationToken: link.Token);
        await stream.RequestStream.WriteAsync(new() { Hello = engine.Hello(facts) });
        if (!await stream.ResponseStream.MoveNext(link.Token)) throw new EndOfStreamException();
        var first = stream.ResponseStream.Current;
        engine.Connect(first);
        link.CancelAfter(Timeout.Infinite);
        connected();
        var interval = TimeSpan.FromSeconds(Math.Min(15, first.HelloAck.HeartbeatSeconds));
        var read = ReadAsync();
        var send = SendAsync();
        try { await await Task.WhenAny(read, send); }
        finally
        {
            await link.CancelAsync();
            await Task.WhenAll(read, send).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task ReadAsync()
        {
            while (await stream.ResponseStream.MoveNext(link.Token))
                engine.Receive(stream.ResponseStream.Current, link.Token);
        }

        async Task SendAsync()
        {
            using var timer = new PeriodicTimer(interval);
            var tick = timer.WaitForNextTickAsync(link.Token).AsTask();
            var next = engine.NextAsync(link.Token);
            while (!link.IsCancellationRequested)
            {
                await Task.WhenAny(tick, next);
                if (tick.IsCompleted && await tick)
                {
                    await stream.RequestStream.WriteAsync(engine.Heartbeat(), link.Token);
                    tick = timer.WaitForNextTickAsync(link.Token).AsTask();
                }
                if (next.IsCompleted)
                {
                    await stream.RequestStream.WriteAsync(await next, link.Token);
                    next = engine.NextAsync(link.Token);
                }
            }
        }
    }

    public void Dispose()
    {
        _channel?.Dispose();
        _handler.Dispose();
        _certificate?.Dispose();
        _root?.Dispose();
    }
}
