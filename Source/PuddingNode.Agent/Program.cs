using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PuddingExecution.Contracts;

namespace PuddingNode.Agent;

internal static class Program
{
    private const string Usage = """
        pudding-noded [--data-dir PATH]
        pudding-noded --endpoint URI --token-stdin [--transport plain|tls|mtls] [--ca FILE] [--data-dir PATH] [--enroll-only]
        pudding-noded --instance [--data-dir PATH]
        TLS is the default. Plain uses unencrypted HTTP/2. Only join a trusted control plane and network.
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args is ["--help" or "-h"]) { Console.WriteLine(Usage); return 0; }
        using var stop = new CancellationTokenSource();
        try
        {
            if (args is ["--child", _, ..]) return ProcessGroup.Launch(args[1..]);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            using var termination = OperatingSystem.IsLinux() ? PosixSignalRegistration.Create(PosixSignal.SIGTERM,
                context => { context.Cancel = true; stop.Cancel(); }) : null;
            Dictionary<string, string> options = [];
            for (int i = 0; i < args.Length; i++)
            {
                string name = args[i];
                options.Add(name, name switch
                {
                    "--token-stdin" or "--enroll-only" or "--instance" => "",
                    "--endpoint" or "--transport" or "--data-dir" or "--ca" or "--token" => args[++i],
                    _ => throw new ArgumentException()
                });
            }
            using var home = new NodeHome(options.GetValueOrDefault("--data-dir"));
            if (options.ContainsKey("--instance"))
            {
                Console.WriteLine(home.Root);
                Console.WriteLine(home.ServiceName);
                return 0;
            }
            if (options.TryGetValue("--endpoint", out var endpoint))
            {
                if (home.Enrolled) throw new InvalidOperationException("Already enrolled");
                var config = new NodeConfig
                {
                    Endpoint = new Uri(endpoint), TransportMode = options.GetValueOrDefault("--transport", "tls") switch
                    {
                        "plain" => TransportMode.Plain, "tls" => TransportMode.Tls, "mtls" => TransportMode.Mtls,
                        _ => throw new ArgumentException()
                    }
                };
                if (options.TryGetValue("--ca", out var file))
                {
                    using var root = X509CertificateLoader.LoadCertificateFromFile(file);
                    config = new() { Endpoint = config.Endpoint, TransportMode = config.TransportMode, RootCertificate = root.RawData };
                }
                config.Validate();
                if (config.TransportMode == TransportMode.Plain)
                    Console.Error.WriteLine("WARNING: Plain HTTP/2 sends credentials unencrypted. Trusted networks only.");
                var code = options.ContainsKey("--token-stdin") ? Console.ReadLine() : options.GetValueOrDefault("--token");
                ArgumentException.ThrowIfNullOrWhiteSpace(code);
                var bytes = code.Length == 64 ? Convert.FromHexString(code) :
                    Convert.FromBase64String(code.Replace('-', '+').Replace('_', '/').PadRight(44, '='));
                using var join = new ControlClient(config);
                try { await join.EnrollAsync(bytes, home.ServiceName, stop.Token); }
                finally { CryptographicOperations.ZeroMemory(bytes); }
                home.Save(config);
                Console.WriteLine($"Enrolled {home.ServiceName}");
                if (options.ContainsKey("--enroll-only")) return 0;
            }
            else if (!home.Enrolled || options.Keys.Any(k => k != "--data-dir"))
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }
            await using var guard = new NodeEgressGuard();
            var executor = new NodeExecutor(home.Root, guard);
            await using var engine = new NodeEngine(home.Root, executor);
            var facts = await executor.ProbeAsync(stop.Token);
            while (!stop.IsCancellationRequested)
            {
                var settings = home.Load();
                if (settings.TransportMode == TransportMode.Plain) Console.Error.WriteLine("Plain HTTP/2: trusted networks only.");
                // Reopen with the atomically replaced certificate and preserve the engine and its operation journal.
                using var client = new ControlClient(settings);
                await client.RunAsync(engine, facts, home.Log, stop.Token, home.Save);
            }
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 0; }
        catch (Exception ex)
        {
            // Never log the request, server error detail, command line or credential.
            Console.Error.WriteLine("pudding-noded: " + ex.GetType().Name);
            return 1;
        }
    }
}
