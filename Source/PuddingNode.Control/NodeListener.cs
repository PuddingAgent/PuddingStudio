using System.Net;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PuddingNode.Broker;
using Wire = PuddingNode.Protocol.V1;

namespace PuddingNode.Control;

public sealed record NodeEndpoint
{
    public IPAddress Address { get; }
    public int Port { get; }
    public string Url => $"http://{Address}:{Port}";

    public NodeEndpoint(string address, int port)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.GetAddressBytes() is not
            ([127, _, _, _] or [10, _, _, _] or [172, >= 16 and <= 31, _, _] or [192, 168, _, _]))
            throw new ArgumentException("请指定本机内网或回环 IPv4 地址。");
        if (port is < 1 or > 65535 or 8199 or 8200)
            throw new ArgumentOutOfRangeException(nameof(port));
        (Address, Port) = (ip, port);
    }

    public string JoinCommand(byte[] code) => $"echo '{Convert.ToBase64String(code)}' | pudding-noded --endpoint {Url} --token-stdin";
}

/// <summary>Dedicated h2c listener. No MVC, application configuration, UI, or management routes.</summary>
public sealed class NodeListener(NodeControl control, NodeEndpoint endpoint) : IHostedService, IAsyncDisposable
{
    private WebApplication? _app;

    internal static WebApplication Create(NodeControl control, IPAddress address, int port)
    {
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(address, port, listen => listen.Protocols = HttpProtocols.Http2);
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
        _app = Create(control, endpoint.Address, endpoint.Port);
        return _app.StartAsync(cancellationToken);
    }

    public Task StopAsync(CancellationToken cancellationToken) =>
        _app?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    public ValueTask DisposeAsync() => _app?.DisposeAsync() ?? ValueTask.CompletedTask;
}

internal sealed class NodeChannelService(NodeControl control) : Wire.NodeChannel.NodeChannelBase
{
    private static RpcException Denied() => new(new(StatusCode.Unauthenticated, "Node authentication failed."));

    public override Task<Wire.CertificateReply> Join(Wire.JoinRequest request, ServerCallContext context)
    {
        try { return Task.FromResult(control.Join(request)); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException) { throw Denied(); }
    }

    public override async Task Connect(IAsyncStreamReader<Wire.NodeFrame> input,
        IServerStreamWriter<Wire.ControlFrame> output, ServerCallContext context)
    {
        var headers = context.RequestHeaders.Where(h => h.Key == "authorization").ToArray();
        if (headers.Length != 1) throw Denied();
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
        handshake.CancelAfter(TimeSpan.FromSeconds(10));
        NodeConnection link;
        try
        {
            if (!await input.MoveNext(handshake.Token) || input.Current.Hello == null) throw Denied();
            link = control.Connect(headers[0].Value, input.Current.Hello);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidDataException or ArgumentException)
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
        catch (Exception ex) when (stop.IsCancellationRequested &&
            ex is OperationCanceledException or System.Threading.Channels.ChannelClosedException or IOException) { }
        finally { control.Disconnect(link); }
    }
}
