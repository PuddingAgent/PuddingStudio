using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using PuddingCode.Security;

namespace PuddingNode.Agent;

/// <summary>Advisory for shared hosts. Only HTTPS tunnels, dial exactly the checked DNS results.</summary>
internal sealed class NodeEgressGuard : IAsyncDisposable
{
    private readonly OutboundUrlSafetyPolicy _policy;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _workers;
    public string Proxy { get; }

    public NodeEgressGuard(OutboundPolicyRuntime? runtime = null)
    {
        _policy = runtime == null ? OutboundUrlSafetyPolicy.PublicHttps :
            OutboundUrlSafetyPolicy.PublicHttps.WithRuntime(runtime);
        _listener.Start(32);
        Proxy = $"http://{_listener.LocalEndpoint}";
        _workers = Enumerable.Range(0, 16).Select(_ => ServeAsync(_stop.Token)).ToArray();
    }

    public void Apply(ProcessStartInfo info)
    {
        foreach (string key in new[] { "http_proxy", "https_proxy", "all_proxy", "no_proxy" })
            info.Environment[key] = info.Environment[key.ToUpperInvariant()] = key == "no_proxy" ? "" : Proxy;
        info.Environment["GIT_TERMINAL_PROMPT"] = "0";
        info.Environment["GIT_ALLOW_PROTOCOL"] = "https";
    }

    internal async Task<IPAddress[]> ResolveAsync(Uri target, CancellationToken ct) =>
        (await _policy.ResolveConnectionAsync(target, ct: ct)).Addresses;

    private async Task ServeAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(stop);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var local = client.GetStream();
                using var remote = new TcpClient();
                try
                {
                    var target = await ReadTargetAsync(local, timeout.Token);
                    var addresses = await ResolveAsync(target, timeout.Token);
                    await remote.ConnectAsync(addresses, target.Port, timeout.Token);
                }
                catch (Exception) when (!stop.IsCancellationRequested)
                {
                    await local.WriteAsync("HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n"u8.ToArray(), stop);
                    continue;
                }

                timeout.CancelAfter(TimeSpan.FromMinutes(30));
                using var upstream = remote.GetStream();
                await local.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), timeout.Token);
                var send = local.CopyToAsync(upstream, timeout.Token);
                var receive = upstream.CopyToAsync(local, timeout.Token);
                await Task.WhenAny(send, receive);
                await timeout.CancelAsync();
                await Task.WhenAll(send, receive);
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
                // A cancelled tunnel or a peer leaving early must not take down the accept loop.
            }
        }
    }

    private static async Task<Uri> ReadTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        int size = 0;
        while (size < buffer.Length)
        {
            int count = await stream.ReadAsync(buffer.AsMemory(size), ct);
            if (count == 0) break;
            size += count;
            int headerEnd = buffer.AsSpan(0, size).IndexOf("\r\n\r\n"u8);
            if (headerEnd < 0) continue;
            // A POST body may arrive with the headers. Never wait for it or discard early tunnel data.
            if (headerEnd + 4 != size) break;
            var request = Encoding.ASCII.GetString(buffer, 0, headerEnd).Split("\r\n", 2)[0].Split(' ');
            if (request is ["CONNECT", var authority, "HTTP/1.1" or "HTTP/1.0"] &&
                authority.IndexOfAny(['/', '\\', '?', '#', '@', '%']) < 0 &&
                Uri.TryCreate("https://" + authority, UriKind.Absolute, out var uri) && uri.Port == 443)
                return uri;
            break;
        }
        throw new InvalidDataException();
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await Task.WhenAll(_workers);
        _stop.Dispose();
    }
}
