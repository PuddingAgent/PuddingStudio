using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using PuddingCode.Diagnostics;
using PuddingCode.Security;
using PuddingNode.Protocol.V1;

namespace PuddingNode.Agent;

/// <summary>Advisory for shared hosts. Only HTTPS tunnels, dial exactly the checked DNS results.</summary>
internal sealed class NodeEgressGuard : IAsyncDisposable
{
    private readonly OutboundUrlSafetyPolicy _policy;
    private readonly Action<EgressDenial>? _denied;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task[] _workers;
    public string Proxy { get; }

    public NodeEgressGuard(OutboundPolicyRuntime? runtime = null)
        : this(runtime == null ? OutboundUrlSafetyPolicy.PublicHttps :
            OutboundUrlSafetyPolicy.PublicHttps.WithRuntime(runtime), null) { }

    // Children can run concurrently. The listener, not a shared current-op field, identifies the operation.
    public NodeEgressGuard ForOperation(Action<EgressDenial> denied) => new(_policy, denied);

    private NodeEgressGuard(OutboundUrlSafetyPolicy policy, Action<EgressDenial>? denied)
    {
        _policy = policy;
        _denied = denied;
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

    internal async Task CheckGitRemoteAsync(Uri target, CancellationToken ct)
    {
        if (target.Scheme != Uri.UriSchemeHttps || target.UserInfo.Length != 0 ||
            target.Port != 443 || target.Query != "" || target.Fragment != "")
        {
            Deny("git_remote_format", target, proxy: false);
            throw new OutboundAddressBlockedException("Unsupported remote");
        }
        try
        {
            await ResolveAsync(target, ct);
        }
        catch (OutboundAddressBlockedException ex)
        {
            Deny(ex.RuleCode, target, proxy: false);
            throw;
        }
    }

    private void Deny(string rule, Uri? target, bool proxy)
    {
        if (_denied == null) return;
        var denial = new EgressDenial { Rule = rule, Proxy = proxy, Count = 1 };
        if (target is { IsAbsoluteUri: true, Port: > 0 } && target.Host.Length > 0)
        {
            var host = target.Host.TrimEnd('.').ToLowerInvariant();
            denial.HostFingerprint = ByteString.CopyFrom(SHA256.HashData(Encoding.UTF8.GetBytes(host)), 0, 12);
            denial.Port = (uint)target.Port;
        }
        _denied(denial);
    }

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
                Uri? target = null;
                string? rejection = null;
                try
                {
                    (target, rejection) = await ReadTargetAsync(local, timeout.Token);
                    if (rejection == null)
                    {
                        var addresses = await ResolveAsync(target!, timeout.Token);
                        await remote.ConnectAsync(addresses, target!.Port, timeout.Token);
                    }
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    rejection = ex switch
                    {
                        OutboundAddressBlockedException blocked => blocked.RuleCode,
                        OperationCanceledException => "proxy_timeout",
                        _ => "proxy_connection_failed"
                    };
                }
                if (rejection != null)
                {
                    Deny(rejection, target, proxy: true);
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

    private static async Task<(Uri? Target, string? Rejection)> ReadTargetAsync(NetworkStream stream, CancellationToken ct)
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
            var request = Encoding.ASCII.GetString(buffer, 0, headerEnd).Split("\r\n", 2)[0].Split(' ');
            if (request is [var method, var authority, "HTTP/1.1" or "HTTP/1.0"])
            {
                // Reject plain HTTP immediately even if the POST body arrived with the headers.
                if (method != "CONNECT")
                    return (Uri.TryCreate(authority, UriKind.Absolute, out var url) ? url : null, "proxy_connect_required");
                if (headerEnd + 4 != size) break; // Never discard early tunnel data.
                if (authority.IndexOfAny(['/', '\\', '?', '#', '@', '%']) < 0 &&
                    Uri.TryCreate("https://" + authority, UriKind.Absolute, out var uri))
                    return (uri, uri.Port == 443 ? null : "proxy_port_denied");
            }
            break;
        }
        return (null, "proxy_invalid_request");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        await Task.WhenAll(_workers);
        _stop.Dispose();
    }
}
