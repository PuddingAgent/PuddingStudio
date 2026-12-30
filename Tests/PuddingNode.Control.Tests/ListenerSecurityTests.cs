using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging.Abstractions;
using PuddingExecution.Contracts;
using PuddingNode.CA;
using PuddingNode.Tests;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control.Tests;

[Trait("Component", "PuddingNode.Control")]
public sealed class ListenerSecurityTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("node-tls-");
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(20));
    private CancellationToken Ct => _limit.Token;
    private NodeControl Open(NodeEndpoint endpoint) =>
        new(Path.Combine(_dir.FullName, "test.sqlite"), _clock, NullLogger<NodeControl>.Instance, endpoint);
    private static Wire.JoinRequest Invite(NodeControl control) => new()
    {
        Token = ByteString.CopyFrom(control.Invite("test").Token), HardwareFingerprint = "loopback"
    };

    [Fact]
    public void TlsIsDefaultAndPlainRequiresAnExplicitTrustedSource()
    {
        const string lan = "192.168.1.2";
        var files = new LoopbackCertificates(_dir.FullName);
        using var endpoint = new NodeEndpoint("127.0.0.1", 8300, serverPfx: files.Server);
        Assert.Equal(TransportMode.Tls, endpoint.Mode);
        Assert.StartsWith("https://", endpoint.Url);
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint(lan, 8300));
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint(lan, 8300, "plain"));
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint(lan, 8300, "plain", true));
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint(lan, 8300, "plain", true, "0.0.0.0/0"));
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint(lan, 8300, "plain", true, "192.168.0.0/13"));
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint(lan, 8300, serverPfx: files.Server));
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint("127.0.0.1", 8300, "mtls", serverPfx: files.Server));
        Assert.ThrowsAny<ArgumentException>(() => new NodeEndpoint("127.0.0.1", 8300, "mtls",
            serverPfx: files.Server, clientCaPfx: files.Server));
        using var explicitPlain = new NodeEndpoint(lan, 8300, "plain", true, "192.168.1.0/24");
        Assert.StartsWith("http://", explicitPlain.Url);
    }

    [Fact]
    public async Task TlsAcceptsProtectedPfxButNeverAuthorizesTokenRotation()
    {
        var files = new LoopbackCertificates(_dir.FullName);
        var passwordFile = Path.Combine(_dir.FullName, "password");
        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
        File.WriteAllText(passwordFile, password + Environment.NewLine);
        using (var server = X509CertificateLoader.LoadPkcs12FromFile(files.Server, null, X509KeyStorageFlags.Exportable))
            File.WriteAllBytes(files.Server, server.Export(X509ContentType.Pfx, password));
        Assert.ThrowsAny<CryptographicException>(() => new NodeEndpoint("127.0.0.1", 8300, serverPfx: files.Server));
        using var endpoint = new NodeEndpoint("127.0.0.1", 8300, serverPfx: files.Server, serverPasswordFile: passwordFile);
        using var control = Open(endpoint);
        await using var host = NodeListener.Create(control, 0);
        await host.StartAsync(Ct);
        using var root = X509CertificateLoader.LoadCertificateFromFile(files.PublicRoot);
        using var channel = Channel(host.Urls.Single(), root);
        var client = new Wire.NodeChannel.NodeChannelClient(channel);
        var enrolled = await client.JoinAsync(Invite(control), cancellationToken: Ct);
        Assert.True(enrolled.CertificateDer.IsEmpty);
        Assert.Equal(32, enrolled.NodeToken.Length);
        var headers = new Metadata { { "authorization", "Bearer " + enrolled.NodeToken.ToBase64() } };
        Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(
            () => client.RotateAsync(new(), headers, cancellationToken: Ct).ResponseAsync)).StatusCode);
    }

    [Fact]
    public async Task PlainRejectsActualSocketOutsideTrustedNetwork()
    {
        using var endpoint = new NodeEndpoint("127.0.0.1", 8300, "plain", true, "10.1.2.0/24");
        using var control = Open(endpoint);
        await using var host = NodeListener.Create(control, 0);
        await host.StartAsync(Ct);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = new Wire.NodeChannel.NodeChannelClient(channel);
        var request = Invite(control);
        await Assert.ThrowsAsync<RpcException>(() => client.JoinAsync(request, cancellationToken: Ct).ResponseAsync);
        Assert.False(Ct.IsCancellationRequested);
        Assert.Empty(control.List("test"));
    }

    [Fact]
    public void TokenRestoreIsScopedToOriginalTransport()
    {
        var files = new LoopbackCertificates(_dir.FullName);
        using var tls = new NodeEndpoint("127.0.0.1", 8300, serverPfx: files.Server);
        using var plain = new NodeEndpoint("127.0.0.1", 8300, "plain", true);
        Wire.Hello hello = new() { Version = 1 };
        string oldToken, tlsToken;
        using (var first = Open(plain))
            oldToken = "Bearer " + first.Join(Invite(first)).NodeToken.ToBase64();
        using (var second = Open(tls))
        {
            Assert.Throws<UnauthorizedAccessException>(() => second.Connect(oldToken, hello));
            tlsToken = "Bearer " + second.Join(Invite(second)).NodeToken.ToBase64();
        }
        using (var third = Open(tls)) third.Connect(tlsToken, hello);
        using var fourth = Open(plain);
        Assert.Throws<UnauthorizedAccessException>(() => fourth.Connect(tlsToken, hello));
    }

    private static GrpcChannel Channel(string url, X509Certificate2 root, X509Certificate2? peer = null)
    {
        var handler = new SocketsHttpHandler { UseProxy = false };
        handler.SslOptions.CertificateChainPolicy = new()
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust, CustomTrustStore = { root },
            DisableCertificateDownloads = true, RevocationMode = X509RevocationMode.NoCheck
        };
        if (peer != null) handler.SslOptions.ClientCertificates = new() { peer };
        return GrpcChannel.ForAddress(url, new() { HttpHandler = handler, DisposeHttpClient = true });
    }

    private static X509Certificate2 Match(Wire.CertificateReply reply, ECDsa key)
    {
        Assert.True(reply.NodeToken.IsEmpty);
        using var leaf = X509CertificateLoader.LoadCertificate(reply.CertificateDer.Span);
        using var matched = leaf.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(matched.Export(X509ContentType.Pfx), null);
    }

    [Fact]
    public async Task MtlsRequiresPeerAndRotationPersistsAcrossRestart()
    {
        var files = new LoopbackCertificates(_dir.FullName);
        using var endpoint = new NodeEndpoint("127.0.0.1", 8300, "mtls",
            serverPfx: files.Server, clientCaPfx: files.SigningRoot);
        using var root = X509CertificateLoader.LoadCertificateFromFile(files.PublicRoot);
        using var key = NodeCertificates.CreateKey();
        using var nextKey = NodeCertificates.CreateKey();
        Wire.RotateRequest rotate = new() { CsrDer = ByteString.CopyFrom(NodeCertificates.CreateCsr(nextKey)) };
        Wire.Hello hello = new() { Version = 1 };
        Wire.CertificateReply issued, rotated;
        using (var control = Open(endpoint))
        {
            await using var host = NodeListener.Create(control, 0);
            await host.StartAsync(Ct);
            using var anonymous = Channel(host.Urls.Single(), root);
            var join = new Wire.NodeChannel.NodeChannelClient(anonymous);
            using var denied = join.Connect(cancellationToken: Ct);
            await denied.RequestStream.WriteAsync(new() { Hello = hello }, Ct);
            Assert.Equal(StatusCode.Unauthenticated,
                (await Assert.ThrowsAsync<RpcException>(() => denied.ResponseStream.MoveNext(Ct))).StatusCode);
            Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(
                () => join.RotateAsync(rotate, cancellationToken: Ct).ResponseAsync)).StatusCode);
            var request = Invite(control);
            request.CsrDer = ByteString.CopyFrom(NodeCertificates.CreateCsr(key));
            issued = await join.JoinAsync(request, cancellationToken: Ct);
            using var peer = Match(issued, key);
            using var channel = Channel(host.Urls.Single(), root, peer);
            var client = new Wire.NodeChannel.NodeChannelClient(channel);
            Assert.Equal(StatusCode.FailedPrecondition, (await Assert.ThrowsAsync<RpcException>(
                () => client.RotateAsync(rotate, cancellationToken: Ct).ResponseAsync)).StatusCode);
            _clock.Now += TimeSpan.FromDays(5);
            Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(
                () => client.RotateAsync(new() { CsrDer = request.CsrDer }, cancellationToken: Ct).ResponseAsync)).StatusCode);
            rotated = await client.RotateAsync(rotate, cancellationToken: Ct);
        }
        using var old = Match(issued, key);
        using var next = Match(rotated, nextKey);
        Assert.Equal(old.Subject, next.Subject);
        using (var reopened = Open(endpoint))
        {
            Assert.Throws<InvalidOperationException>(() => reopened.Rotate(old, rotate));
            var link = reopened.Connect("", hello, old);
            _clock.Now += TimeSpan.FromHours(1);
            Assert.Throws<UnauthorizedAccessException>(() => reopened.Connect("", hello, old));
            Assert.Equal(link.Id, reopened.Connect("", hello, next).Id);
            reopened.Revoke("test", link.Id);
        }
        using var final = Open(endpoint);
        Assert.Throws<UnauthorizedAccessException>(() => final.Connect("", hello, next));
        Assert.Throws<UnauthorizedAccessException>(() => final.Rotate(next, rotate));
    }

    public void Dispose()
    {
        _limit.Dispose();
        _dir.Delete(true);
    }
}
