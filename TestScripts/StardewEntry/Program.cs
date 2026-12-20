using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using OpenCvSharp;
using Pudding.Contracts.Computer;
using PuddingComputer.Windows;
using StardewEntry;

if (args is ["--inspect", var file])
{
    using var frame = Cv2.ImRead(file, ImreadModes.Color);
    Console.WriteLine(GameView.Inspect(frame));
    return 0;
}
if (!OperatingSystem.IsWindows() || args is not (["--launch"] or ["--launch", "--verify-controls"]))
{
    Console.Error.WriteLine("Windows: --launch [--verify-controls] or --inspect <client-png>");
    return 2;
}

var watch = Stopwatch.StartNew();
using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(60));
var ct = budget.Token;
Console.CancelKeyPress += (_, e) => { e.Cancel = true; budget.Cancel(); };
var steps = new List<object>();
var samples = 0;
var observations = 0;
var launched = false;
var phase = "preflight";
long? readyMs = null;
try
{
    var path = FindGame();
    var save = OnlySave();
    if (Process.GetProcessesByName("Stardew Valley").Length > 0)
        throw new InvalidOperationException("Game already running. Keep it and inspect the current window.");
    if (InteractiveDesktop.BlockReason() is { } blocked) throw new InvalidOperationException(blocked);
    if (!DesktopInputGap.Wait(ct)) throw new InvalidOperationException("Desktop busy.");
    Step("steam_and_single_save");

    phase = "launch";
    using var process = Process.Start(new ProcessStartInfo(path) {
        WorkingDirectory = Path.GetDirectoryName(path)!, UseShellExecute = true
    }) ?? throw new InvalidOperationException("Steam launch did not return a process.");
    launched = true;
    var start = process.StartTime.ToUniversalTime().Ticks;
    Step("start_game");
    phase = "window";
    var session = new ComputerDesktopSession();
    long handle;
    while (true)
    {
        Wait(100);
        process.Refresh();
        if (process.HasExited) throw new InvalidOperationException("Launched process exited.");
        handle = process.MainWindowHandle;
        if (handle != 0 && process.MainWindowTitle == "Stardew Valley") break;
    }
    var window = session.Input.Inspect(handle);
    if (window.ProcessId != process.Id || window.ProcessStartTimeUtcTicks != start ||
        !string.Equals(process.MainModule?.FileName, path, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Unexpected window identity.");
    Step("bind_process_window");
    if (!window.HasNativeFocus)
    {
        using var lease = LockDesktop();
        Check(session.Input.Focus(handle, repairNativeFocus: true, ct: ct));
        Step("focus");
    }

    window = session.Input.Inspect(handle);
    var owner = Guid.NewGuid().ToString("N");
    if (window.ClientBounds.Width != 1280 || window.ClientBounds.Height != 720)
        throw new InvalidOperationException("This test fixture requires a 1280x720 client.");
    var frame = session.Observe(owner, handle);
    observations++;
    Step("observe_startup");
    if (frame.Window.ProcessId != process.Id || frame.Window.ProcessStartTimeUtcTicks != start ||
        frame.Geometry.SourceRect != window.ClientBounds)
        throw new InvalidOperationException("Capture identity or geometry mismatch.");

    // This program is a benchmark client. All input and waits use the same Step
    // operation as the host. Only the test oracle knows the application's UI.
    var view = Inspect();
    AwaitScene(Scene.Title, 6000, 1800);
    if (OnlySave() != save) throw new InvalidOperationException("Save selection changed.");
    Click("open_load_list", 513, 589, 3000, 500);
    AwaitScene(Scene.SingleSave, 3000, 500);
    if (OnlySave() != save) throw new InvalidOperationException("Save selection changed.");
    Click("load_single_save", 528, 123, 8000, 1400);
    AwaitScene(Scene.Playing, 5000, 1400);
    readyMs = watch.ElapsedMilliseconds;
    if (args.Length == 2)
    {
        var original = view.Slot;
        if (original is < 1 or > 12) throw new InvalidOperationException("Unsupported initial slot.");
        var next = original == 1 ? 2 : 1;
        Select(next);
        Select(original);
    }
    return Finish(true, null);

    GameView Inspect()
    {
        using var bgr = Cv2.ImDecode(frame.OriginalPng, ImreadModes.Color);
        return GameView.Inspect(bgr);
    }

    void Select(int slot)
    {
        Click("select_" + slot, 288 + 64 * (slot - 1), view.BarY, 1500, 250);
        AwaitScene(Scene.Playing, 1500, 250, slot);
    }

    void AwaitScene(Scene scene, int timeout, int settle, int? slot = null)
    {
        while (view.Scene != scene || slot.HasValue && view.Slot != slot)
            Perform("wait_" + scene, new("wait"), timeout, settle);
    }

    void Click(string label, int x, int y, int timeout, int settle) =>
        Perform(label, new("click", Point: new(x, y), HoldMs: 180), timeout, settle);

    void Perform(string label, DesktopGesture gesture, int timeout, int settle)
    {
        phase = label;
        if (steps.Count >= 20) throw new InvalidOperationException("Step budget exhausted.");
        var result = session.Step(owner, frame.ObservationId, gesture, timeout, settle, ct);
        samples += result.Samples;
        frame = result.Observation ?? throw new InvalidOperationException(result.Error ?? "No observation.");
        observations++;
        view = Inspect();
        Step(label, result.Feedback, view.ToString());
    }

    DesktopDispatchLock LockDesktop() => DesktopDispatchLock.TryEnter() ??
        throw new InvalidOperationException("Another desktop operation is in progress.");
}
catch (Exception error)
{
    return Finish(false, ct.IsCancellationRequested ? "Stopped or 60 s deadline reached." : error.Message);
}

void Step(string name, string? feedback = null, string? scene = null)
{
    ct.ThrowIfCancellationRequested();
    if (steps.Count >= 20 || watch.ElapsedMilliseconds >= 60000) throw new InvalidOperationException("Budget exceeded.");
    steps.Add(new { name, ms = watch.ElapsedMilliseconds, feedback, scene });
}

int Finish(bool verified, string? error)
{
    var elapsedMs = watch.ElapsedMilliseconds;
    var success = verified && elapsedMs < 60000 && steps.Count <= 20;
    Console.WriteLine(JsonSerializer.Serialize(new {
        success, launched, readyMs, elapsedMs, stepCount = steps.Count, samples, observations, steps,
        stoppedAt = success ? null : phase, error
    }));
    return success ? 0 : 1;
}

void Wait(int ms)
{
    if (ct.WaitHandle.WaitOne(ms)) ct.ThrowIfCancellationRequested();
}

static void Check(DesktopInputResult result)
{
    if (result.Receipt.Completion is not (ComputerCompletion.Dispatched or ComputerCompletion.Verified))
        throw new InvalidOperationException(result.Receipt.ErrorCode ?? "Uncertain input. Inspect before retrying.");
}

static string OnlySave()
{
    var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "StardewValley", "Saves");
    var saves = Directory.GetDirectories(root);
    if (saves.Length != 1 || !File.Exists(Path.Combine(saves[0], "SaveGameInfo")) ||
        !File.Exists(Path.Combine(saves[0], Path.GetFileName(saves[0]))))
        throw new InvalidOperationException("Expected exactly one complete local save. Select manually.");
    return saves[0];
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static string FindGame()
{
    var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
        ?? throw new InvalidOperationException("Steam not found.");
    var libraries = File.ReadAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"));
    var choices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    foreach (Match m in Regex.Matches(libraries, "\"path\"\\s+\"([^\"]+)\""))
    {
        var library = m.Groups[1].Value.Replace(@"\\", @"\");
        if (!Path.IsPathFullyQualified(library) || library.StartsWith(@"\") ||
            new DriveInfo(Path.GetPathRoot(library)!).DriveType != DriveType.Fixed) continue;
        var apps = Path.Combine(library, "steamapps");
        var manifest = Path.Combine(apps, "appmanifest_413150.acf");
        if (!File.Exists(manifest)) continue;
        var text = File.ReadAllText(manifest);
        if (!Regex.IsMatch(text, "\"appid\"\\s+\"413150\"") ||
            !Regex.IsMatch(text, "\"installdir\"\\s+\"Stardew Valley\"")) continue;
        var exe = Path.GetFullPath(Path.Combine(apps, "common", "Stardew Valley", "Stardew Valley.exe"));
        if (File.Exists(exe)) choices.Add(exe);
    }
    return choices.Count == 1 ? choices.Single() : throw new InvalidOperationException("Expected one Steam installation of Stardew Valley.");
}
