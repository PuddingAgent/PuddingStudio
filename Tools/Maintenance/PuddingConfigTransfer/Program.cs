using PuddingConfigTransfer;
using PuddingHost.Hosting;
using System.Security.Cryptography;
using System.Text;

static string ReadPassword()
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
    Console.Error.Write("Transfer password (16+ characters): ");
    var input = new StringBuilder();
    while (true)
    {
        var key = Console.ReadKey(intercept: true);
        if (key.Key == ConsoleKey.Enter) break;
        if (key.Key == ConsoleKey.Backspace && input.Length != 0) input.Length--;
        else if (!char.IsControl(key.KeyChar)) input.Append(key.KeyChar);
    }
    Console.Error.WriteLine();
    return input.ToString();
}

if (args.Length < 4 || args[0] is not ("export" or "preview" or "import" or "verify"))
{
    Console.Error.WriteLine("""
        export DATA_ROOT AGENT_DIRECTORY PACKAGE [--include-keys]
        preview|import|verify DATA_ROOT AGENT_DIRECTORY PACKAGE [--embedding PROVIDER/MODEL DIM] [--disable PROVIDER] [--reuse-key FOR FROM] [--replace-voice]
        Before import stop the destination Core. Use a new transfer password, never the administrator password.
        """);
    return 2;
}

try
{
    string? embedding = null, disable = null, reuseFor = null, reuseFrom = null;
    int dimension = 0;
    bool withKeys = false, replaceVoice = false;
    for (var i = 4; i < args.Length; i++)
    {
        switch (args[i])
        {
            case "--include-keys" when args[0] == "export": withKeys = true; break;
            case "--replace-voice" when args[0] != "export": replaceVoice = true; break;
            case "--embedding" when args[0] != "export" && i + 2 < args.Length:
                embedding = args[++i]; dimension = int.Parse(args[++i]); break;
            case "--disable" when args[0] != "export" && i + 1 < args.Length: disable = args[++i]; break;
            case "--reuse-key" when args[0] != "export" && i + 2 < args.Length:
                reuseFor = args[++i]; reuseFrom = args[++i]; break;
            default: throw new InvalidDataException("Unknown option.");
        }
    }
    var files = new TransferConfigFiles(args[1], args[2]);
    var password = ReadPassword();
    if (args[0] == "export")
    {
        var package = await files.ExportAsync(withKeys);
        var bytes = TransferEnvelope.Seal(package, password);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var output = new FileStream(args[3], options);
        output.Write(bytes);
        Console.WriteLine($"Encrypted package: {package.Secrets.Count} provider keys.");
        return 0;
    }
    if (new FileInfo(args[3]).Length > 16 * 1024 * 1024) throw new InvalidDataException("Oversized package.");
    var incoming = TransferEnvelope.Open(File.ReadAllBytes(args[3]), password);
    if (embedding != null) TransferConfigFiles.SetEmbedding(incoming, embedding, dimension);
    using var lease = args[0] == "import" ? new PuddingDataRootLease(args[1], TimeSpan.Zero) : null;
    var changes = files.Plan(incoming, disable, reuseFor, reuseFrom, replaceVoice);
    if (args[0] == "import") await files.ApplyAsync(incoming, changes);
    if (args[0] != "preview") await files.VerifyAsync(incoming, changes);
    Console.WriteLine($"{args[0]} OK.");
    return 0;
}
catch (Exception ex)
{
    // Exceptions from EF, HTTP and JSON can contain user data. Keep diagnostics structural.
    Console.Error.WriteLine(ex switch
    {
        InvalidDataException => ex.Message,
        AuthenticationTagMismatchException => "Cannot authenticate package or stored credential.",
        IOException => "Check the instance lock, input paths and output permissions.",
        _ => $"Transfer failed: {ex.GetType().Name} at {ex.TargetSite?.Name}."
    });
    return 1;
}
