using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PuddingConfigTransfer;

internal sealed class TransferConfigFiles
{
    private const string LlmPath = "config/llm.providers.json";
    private const string VoicePath = "config/voice/providers.json";
    private const string SystemPath = "config/system.json";
    private readonly string _manifest;
    private readonly string _binding;
    private readonly string _root;
    private static readonly string[] ModelSlots = ["explorerModel", "researcherModel", "plannerModel",
        "reviewerModel", "developerModel", "deployerModel", "testerModel"];
    private static readonly string[] AgentFields = ["memorySearchMode", "reasoningEffort", "maxRounds",
        "maxElapsedSeconds", "maxToolCallsTotal", "preferredProviderId", "preferredModelId",
        "memoryLlmProviderId", "memoryLlmModelId", "embeddingProviderId", "embeddingModelId", .. ModelSlots];
    private static readonly JsonDocumentOptions ReadOptions = new()
        { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    internal TransferConfigFiles(string root, string agent)
    {
        _root = Path.GetFullPath(root);
        if (agent is "" or "." or ".." || agent.IndexOfAny(['/', '\\']) >= 0 ||
            agent.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Use an agent directory name, not a path.");
        _manifest = $"agents/{agent}/manifest.json";
        _binding = $"agents/{agent}/config/llm.json";
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException();
    }

    private string FileAt(string relative)
    {
        var path = _root;
        foreach (var segment in relative.Split('/'))
        {
            path = Path.Join(path, segment);
            if (new FileInfo(path).LinkTarget != null) throw new InvalidDataException("Unexpected symbolic link.");
        }
        return path;
    }

    private JsonObject Read(string file) =>
        JsonNode.Parse(File.ReadAllText(FileAt(file)), documentOptions: ReadOptions)!.AsObject();

    private static JsonObject Select(JsonObject source, params string[] fields)
    {
        var result = new JsonObject();
        foreach (string key in fields)
            if (source.ContainsKey(key)) result[key] = source[key]?.DeepClone();
        return result;
    }

    private static IEnumerable<JsonObject> Providers(JsonObject config) =>
        config["providers"]!.AsArray().Select(p => p!.AsObject());

    private static string Name(string kind, JsonObject provider)
    {
        var id = provider["providerId"]!.GetValue<string>();
        if (!Regex.IsMatch(id, @"\A[A-Za-z0-9._-]{1,92}\z")) throw new InvalidDataException("Invalid provider id.");
        return $"transfer.{kind}.{id}";
    }

    private static async Task CollectAsync(string kind, JsonObject config,
        InstanceVault? vault, Dictionary<string, string> secrets)
    {
        foreach (var p in Providers(config))
        {
            var name = Name(kind, p);
            var reference = p["apiKey"]?.GetValue<string>() ?? "";
            if (vault != null && !string.IsNullOrWhiteSpace(p["apiKeyRef"]?.ToString()))
                throw new InvalidDataException("Convert apiKeyRef to a named vault reference before including keys.");
            var address = p[kind == "llm" ? "baseUrl" : "endpoint"]!.GetValue<string>();
            if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.UserInfo.Length != 0 ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
                (uri.Scheme != "https" && !(uri.IsLoopback && uri.Scheme == "http")))
                throw new InvalidDataException("Provider endpoint must be HTTPS or loopback HTTP.");
            p["apiKey"] = "";
            p.Remove("apiKeyRef");
            if (vault == null) continue;
            if (string.IsNullOrEmpty(reference)) continue;
            var match = Regex.Match(reference, @"\A\{\{vault:([a-zA-Z0-9._-]+)\}\}\z");
            if (!match.Success) throw new InvalidDataException("Migrate the provider key into the source KeyVault first.");
            secrets.Add(name, await vault.ReadAsync(match.Groups[1].Value));
        }
    }

    internal async Task<ProviderConfigPackage> ExportAsync(bool withKeys)
    {
        var llm = Select(Read(LlmPath), "providers", "roles", "profiles", "embedding", "imageGeneration");
        var voice = Select(Read(VoicePath), "providers", "defaultTtsProviderId", "defaultTtsModelId",
            "defaultAsrProviderId", "defaultAsrModelId");
        var agent = Select(Read(_manifest), AgentFields);
        var bindings = Select(Read(_binding), "conscious", "subconscious");
        var secrets = new Dictionary<string, string>();
        var vault = withKeys ? new InstanceVault(_root, false) : null;
        await CollectAsync("llm", llm, vault, secrets);
        await CollectAsync("voice", voice, vault, secrets);
        return new ProviderConfigPackage(llm, voice, agent, bindings, secrets);
    }

    internal static void SetEmbedding(ProviderConfigPackage pack, string route, int dimension)
    {
        var parts = route.Split('/', 2);
        if (parts.Length != 2 || dimension <= 0 || !Providers(pack.Llm).Any(p =>
            p["providerId"]?.ToString() == parts[0] && p["isEnabled"]?.GetValue<bool>() != false &&
            p["models"]!.AsArray().Any(m => m!["modelId"]?.ToString() == parts[1] &&
                m["isEmbedding"]?.GetValue<bool>() == true)))
            throw new InvalidDataException("Invalid embedding route or dimension.");
        pack.Llm["embedding"] = new JsonObject
            { ["providerId"] = parts[0], ["modelId"] = parts[1], ["dimension"] = dimension };
        pack.Agent["embeddingProviderId"] = parts[0];
        pack.Agent["embeddingModelId"] = parts[1];
    }

    private static void MergeProviders(string kind, JsonObject incoming, JsonObject current,
        ProviderConfigPackage pack, HashSet<string> used)
    {
        var address = kind == "llm" ? "baseUrl" : "endpoint";
        var previous = Providers(current).ToDictionary(p => Name(kind, p), StringComparer.OrdinalIgnoreCase);
        foreach (var p in Providers(incoming))
        {
            var name = Name(kind, p);
            if (!used.Add(name)) throw new InvalidDataException("Duplicate provider id.");
            previous.Remove(name, out var old);
            if (pack.Secrets.ContainsKey(name))
                p["apiKey"] = "{{vault:" + name + "}}";
            else if (old != null && JsonNode.DeepEquals(old[address], p[address]))
            {
                p["apiKey"] = old["apiKey"]?.DeepClone();
                if (old.ContainsKey("apiKeyRef")) p["apiKeyRef"] = old["apiKeyRef"]?.DeepClone();
            }
            Console.WriteLine($"{(old == null ? "+" : "~")} {name} models=" +
                new[] { "models", "ttsModels", "asrModels" }.Sum(k => p[k]?.AsArray().Count ?? 0));
        }
        foreach (var (name, old) in previous)
            if (name != "transfer.llm.fake") incoming["providers"]!.AsArray().Add(old.DeepClone());
    }

    internal Dictionary<string, JsonObject> Plan(ProviderConfigPackage pack, string? disable = null,
        string? reuseFor = null, string? reuseFrom = null, bool replaceVoice = false)
    {
        var llm = (JsonObject)pack.Llm.DeepClone();
        var voice = (JsonObject)pack.Voice.DeepClone();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var disabled = disable == null ? null : Providers(llm).Single(p => p["providerId"]?.ToString() == disable);
        if (disabled != null)
        {
            if (llm["embedding"]?["providerId"]?.ToString() == disable ||
                pack.Agent["preferredProviderId"]?.ToString() == disable ||
                pack.Agent["memoryLlmProviderId"]?.ToString() == disable)
                throw new InvalidDataException("Cannot disable an active binding.");
            disabled["isEnabled"] = false;
            pack.Secrets.Remove(Name("llm", disabled));
        }
        JsonObject? alias = null;
        string? shared = null;
        if (reuseFor != null)
        {
            alias = Providers(llm).Single(p => p["providerId"]?.ToString() == reuseFor);
            var source = Providers(llm).Single(p => p["providerId"]?.ToString() == reuseFrom);
            var a = new Uri(alias["baseUrl"]!.ToString());
            var b = new Uri(source["baseUrl"]!.ToString());
            shared = Name("llm", source);
            if (a.Scheme != "https" || b.Scheme != "https" || a.Authority != b.Authority ||
                alias == source || alias == disabled || !pack.Secrets.ContainsKey(shared))
                throw new InvalidDataException("Only same-origin HTTPS providers with a source key can share a credential.");
            pack.Secrets.Remove(Name("llm", alias));
        }
        MergeProviders("llm", llm, Read(LlmPath), pack, used);
        var currentVoice = Read(VoicePath);
        if (replaceVoice)
        {
            var ids = Providers(voice).Select(p => Name("voice", p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (ids.Count == 0) throw new InvalidDataException("Refusing to replace voice settings with an empty list.");
            var list = currentVoice["providers"]!.AsArray();
            foreach (var previous in Providers(currentVoice).ToArray())
            {
                var id = Name("voice", previous);
                if (ids.Contains(id)) continue;
                Console.WriteLine("- " + id);
                list.Remove(previous);
            }
        }
        MergeProviders("voice", voice, currentVoice, pack, used);
        if (pack.Secrets.Any(pair => !used.Contains(pair.Key) || string.IsNullOrWhiteSpace(pair.Value)))
            throw new InvalidDataException("Unexpected key in package.");
        if (alias != null)
        {
            alias["apiKey"] = "{{vault:" + shared + "}}";
            alias.Remove("apiKeyRef");
        }
        var agent = Read(_manifest);
        foreach (var (key, value) in Select(pack.Agent, AgentFields)) agent[key] = value?.DeepClone();
        var bindings = Select(pack.Bindings, "conscious", "subconscious");
        var system = Read(SystemPath);
        system["runtime"]!["enableFakeLlm"] = false;
        Console.WriteLine($"Agent model: {agent["preferredProviderId"]}/{agent["preferredModelId"]}, " +
            $"embedding: {agent["embeddingProviderId"]}/{agent["embeddingModelId"]}, vault: {pack.Secrets.Count}");
        return new()
        {
            [LlmPath] = llm, [VoicePath] = voice, [_manifest] = agent,
            [_binding] = bindings, [SystemPath] = system
        };
    }

    internal async Task VerifyAsync(ProviderConfigPackage pack, Dictionary<string, JsonObject> changes)
    {
        foreach (var (relative, expected) in changes)
            if (!JsonNode.DeepEquals(Read(relative), expected))
                throw new InvalidDataException("Configuration mismatch.");
        if (pack.Secrets.Count == 0) return;
        var vault = new InstanceVault(_root, false);
        foreach (var (name, value) in pack.Secrets)
            if (await vault.ReadAsync(name) != value)
                throw new InvalidDataException("KeyVault verification failed.");
        Console.WriteLine($"Verified {pack.Secrets.Count} keys using destination protection.");
    }

    internal async Task ApplyAsync(ProviderConfigPackage pack, Dictionary<string, JsonObject> changes)
    {
        var backup = Path.Combine(_root, "backups", "config-transfer-" + Guid.NewGuid().ToString("N"));
        var saved = new List<(string Destination, string Backup)>();
        foreach (var relative in changes.Keys)
        {
            var target = FileAt(relative);
            var copy = Path.Combine(backup, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(target, copy, overwrite: false);
            saved.Add((target, copy));
        }
        Console.WriteLine("Config backup: " + Path.GetFileName(backup));
        void Write()
        {
            foreach (var (relative, value) in changes)
                Replace(FileAt(relative), JsonSerializer.SerializeToUtf8Bytes(value, WriteOptions));
        }
        try
        {
            if (pack.Secrets.Count == 0) Write();
            else await new InstanceVault(_root, true).SaveAsync(pack.Secrets, Write);
        }
        catch
        {
            foreach (var (target, copy) in saved) Replace(target, File.ReadAllBytes(copy));
            throw;
        }
    }

    private static void Replace(string path, byte[] bytes)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options)) { stream.Write(bytes); stream.Flush(true); }
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
