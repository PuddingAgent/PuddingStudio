using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pudding.Ptc;

/// <summary>The same closed schema produces the declaration and checks both sides of the channel.</summary>
public abstract record PtcType
{
    private PtcType() { }
    public static PtcType Text { get; } = new Scalar("string", v => v.ValueKind == JsonValueKind.String);
    public static PtcType Boolean { get; } = new Scalar("boolean", v => v.ValueKind is JsonValueKind.True or JsonValueKind.False);
    // Nested payload only. The wire parser rejects duplicate keys and bounds depth and
    // size. The selected host tool owns its argument schema, never the program.
    public static PtcType JsonObject { get; } = new Scalar("Record<string, unknown>",
        v => v.ValueKind == JsonValueKind.Object);
    public static PtcType Integer { get; } = new Scalar("number", v => v.ValueKind == JsonValueKind.Number
        && v.TryGetInt64(out long n) && n is >= -9007199254740991 and <= 9007199254740991);
    public static PtcType List(PtcType item) => new Sequence(item);
    public static PtcType Object(params PtcField[] fields) => new Shape(fields);
    public abstract bool Accepts(JsonElement value);
    internal bool IsObject => this is Shape;
    internal abstract string Declaration { get; }

    private sealed record Scalar(string Name, Func<JsonElement, bool> Check) : PtcType
    {
        internal override string Declaration => Name;
        public override bool Accepts(JsonElement value) => Check(value);
    }

    private sealed record Sequence(PtcType Item) : PtcType
    {
        internal override string Declaration => Item.Declaration + "[]";
        public override bool Accepts(JsonElement value) => value.ValueKind == JsonValueKind.Array &&
            value.EnumerateArray().All(Item.Accepts);
    }

    private sealed record Shape : PtcType
    {
        private readonly FrozenDictionary<string, PtcField> _fields;
        internal override string Declaration { get; }
        internal Shape(PtcField[] fields)
        {
            foreach (var field in fields) PtcCatalog.CheckName(field.Name);
            _fields = fields.ToDictionary(f => f.Name, StringComparer.Ordinal).ToFrozenDictionary(StringComparer.Ordinal);
            Declaration = "{ " + string.Join("; ", fields.OrderBy(f => f.Name, StringComparer.Ordinal)
                .Select(f => f.Name + (f.Optional ? "?" : "") + ": " + f.Type.Declaration)) + " }";
        }

        public override bool Accepts(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object) return false;
            HashSet<string> names = new(StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject())
                if (!names.Add(p.Name) || !_fields.TryGetValue(p.Name, out var field) || !field.Type.Accepts(p.Value))
                    return false;
            return _fields.Values.All(f => f.Optional || names.Contains(f.Name));
        }
    }
}

public sealed record PtcField(string Name, PtcType Type, bool Optional = false);
public sealed record PtcBinding(string Name, PtcType Input, PtcType Output, bool CanOverlap = false);

public sealed class PtcCatalog
{
    private readonly FrozenDictionary<string, PtcBinding> _bindings;
    public ImmutableArray<string> Names { get; }
    public string Sdk { get; }
    public string Hash { get; }

    public PtcCatalog(IEnumerable<PtcBinding> source)
    {
        var bindings = source.ToArray();
        if (bindings.Length is < 1 or > 128) throw new ArgumentOutOfRangeException(nameof(source));
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sdk = new StringBuilder("declare function inspect(value: unknown): void;\ndeclare const tools: {\n");
        foreach (var b in bindings)
        {
            CheckName(b.Name);
            if (!b.Input.IsObject) throw new ArgumentException("Tool arguments must have an object schema.");
            if (!names.Add(b.Name) || b.Name.Equals("run_code", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Reserved or duplicate binding.");
            sdk.Append("  ").Append(b.Name).Append("(args: ").Append(b.Input.Declaration)
                .Append("): Promise<").Append(b.Output.Declaration).Append(">;\n");
        }
        Names = bindings.Select(b => b.Name).ToImmutableArray();
        _bindings = bindings.ToFrozenDictionary(b => b.Name, StringComparer.Ordinal);
        Sdk = sdk.Append("};\n").ToString();
        Hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Sdk)));
    }

    internal static void CheckName(string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z_][A-Za-z_0-9]{0,63}\z") ||
            name is "constructor" or "prototype" or "__proto__" or "then")
            throw new ArgumentException("Invalid SDK name.");
    }

    internal PtcBinding Get(string name) => _bindings.TryGetValue(name, out var b)
        ? b : throw new PtcRejection(PtcStatus.Denied);
}
