using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingExecution.Contracts;
using PuddingNode.Broker;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

/// <summary>Dedicated HTTP/2 listener. No MVC, UI or management routes.</summary>
public sealed class NodeListener(NodeControl control) : IHostedService, IAsyncDisposable
{
    private WebApplication? _app;

    internal static WebApplication Create(NodeControl control, int port)
    {
        var endpoint = control.Endpoint;
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(endpoint.Address, port, listen =>
            {
                listen.Protocols = HttpProtocols.Http2;
                if (endpoint.Mode == TransportMode.Plain)
                {
                    listen.Use(next => connection =>
                        connection.RemoteEndPoint is IPEndPoint source && endpoint.TrustedNetwork!.Value.Contains(source.Address)
                            ? next(connection) : Task.CompletedTask);
                    return;
                }
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = endpoint.Server;
                    if (endpoint.Mode != TransportMode.Mtls) return;
                    // Join needs TLS before the node has a certificate. Connect and Rotate require it below.
                    https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                    https.ClientCertificateValidation = (peer, _, _) => control.ValidateClient(peer);
                });
            });
            options.Limits.MaxConcurrentConnections = 256;
        });
        builder.Services.AddSingleton(control);
        builder.Services.AddRouting();
        builder.Services.AddGrpc(options => options.MaxReceiveMessageSize = 4 * 1024 * 1024);
        var app = builder.Build();
        app.MapGrpcService<NodeChannelService>();
        return app;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _app = Create(control, control.Endpoint.Port);
        return _app.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        _app?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => _app?.DisposeAsync() ?? ValueTask.CompletedTask;
}

internal sealed class NodeChannelService(NodeControl control) : Wire.NodeChannel.NodeChannelBase
{
    private static RpcException Denied() => new(new(StatusCode.Unauthenticated, "Node authentication failed."));

    private X509Certificate2 RequirePeer(ServerCallContext context)
    {
        var http = context.GetHttpContext();
        if (control.Endpoint.Mode != TransportMode.Mtls || !http.Request.IsHttps ||
            http.Request.Headers.ContainsKey("authorization")) throw Denied();
        return http.Connection.ClientCertificate ?? throw Denied();
    }

    public override Task<Wire.CertificateReply> Join(Wire.JoinRequest request, ServerCallContext context)
    {
        try { return Task.FromResult(control.Join(request)); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or CryptographicException)
        { throw Denied(); }
    }

    public override Task<Wire.CertificateReply> Rotate(Wire.RotateRequest request, ServerCallContext context)
    {
        try { return Task.FromResult(control.Rotate(RequirePeer(context), request)); }
        catch (InvalidOperationException) { throw new RpcException(new(StatusCode.FailedPrecondition, "Rotation unavailable.")); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException or CryptographicException)
        { throw Denied(); }
    }

    public override async Task Connect(IAsyncStreamReader<Wire.NodeFrame> input,
        IServerStreamWriter<Wire.ControlFrame> output, ServerCallContext context)
    {
        var headers = context.RequestHeaders.Where(h => h.Key == "authorization").ToArray();
        var peer = control.Endpoint.Mode == TransportMode.Mtls ? RequirePeer(context) : null;
        if (headers.Length != (peer == null ? 1 : 0)) throw Denied();
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));
        NodeConnection link;
        try
        {
            if (!await input.MoveNext(handshake.Token) || input.Current.Hello == null) throw Denied();
            link = control.Connect(peer == null ? headers[0].Value : "", input.Current.Hello, peer);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException or ArgumentException or CryptographicException)
        {
            throw Denied();
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, link.Closed);
        async Task ReadAsync()
        {
            while (await input.MoveNext(stop.Token))
                if (!control.Receive(link, input.Current))
                    throw new RpcException(new(StatusCode.InvalidArgument, "Invalid node frame."));
        }
        async Task WriteAsync()
        {
            while (true)
                await output.WriteAsync(await link.ReadAsync(stop.Token), stop.Token);
        }

        var reader = ReadAsync();
        var writer = WriteAsync();
        try
        {
            await Task.WhenAny(reader, writer);
            await stop.CancelAsync();
            await Task.WhenAll(reader, writer);
        }
        catch (Exception) when (link.Revoked) { throw Denied(); }
        catch (Exception ex) when (stop.IsCancellationRequested &&
            ex is OperationCanceledException or System.Threading.Channels.ChannelClosedException or IOException) { }
        finally { control.Disconnect(link); }
        if (link.Revoked) throw Denied();
    }
}
