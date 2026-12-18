using System.Globalization;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using PuddingCode.Tools;

namespace PuddingRuntime.Tools.Security.Crypto;

/// <summary>Read PE tables and method bodies as data. Never load the target into the CLR.</summary>
internal static class ManagedInspection
{
    private static readonly Dictionary<ushort, OpCode> Opcodes = typeof(OpCodes).GetFields()
        .Where(f => f.FieldType == typeof(OpCode))
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(op => unchecked((ushort)op.Value));

    internal static ToolExecutionResult Inspect(Stream file, string action, string? type, string? method, CancellationToken ct)
    {
        using var pe = new PEReader(file, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata)
            throw new BadImageFormatException();
        var md = pe.GetMetadataReader();
        var rows = new InspectionRows<string>();
        bool il = action == "dotnet_il";
        if (!il && md.IsAssembly && string.IsNullOrEmpty(type))
        {
            rows.Add($"assembly {md.GetString(md.GetAssemblyDefinition().Name)}");
            Attributes(md.GetAssemblyDefinition().GetCustomAttributes());
        }

        foreach (var handle in md.TypeDefinitions)
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Truncated) break;
            var def = md.GetTypeDefinition(handle);
            var name = TypeName(md, handle);
            if (!string.IsNullOrEmpty(type) && name != type && md.GetString(def.Name) != type)
                continue;
            if (!il)
            {
                if (!rows.Add($"type {name}")) break;
                Attributes(def.GetCustomAttributes());
                foreach (var field in def.GetFields())
                {
                    var f = md.GetFieldDefinition(field);
                    if (!rows.Add($"  field {md.GetString(f.Name)}")) break;
                    Attributes(f.GetCustomAttributes());
                }
                foreach (var property in def.GetProperties())
                {
                    var p = md.GetPropertyDefinition(property);
                    if (!rows.Add($"  property {md.GetString(p.Name)}")) break;
                    Attributes(p.GetCustomAttributes());
                }
                foreach (var evt in def.GetEvents())
                {
                    var e = md.GetEventDefinition(evt);
                    if (!rows.Add($"  event {md.GetString(e.Name)}")) break;
                    Attributes(e.GetCustomAttributes());
                }
            }

            foreach (var methodHandle in def.GetMethods())
            {
                ct.ThrowIfCancellationRequested();
                if (rows.Truncated) break;
                var m = md.GetMethodDefinition(methodHandle);
                var member = md.GetString(m.Name);
                if (!string.IsNullOrEmpty(method) && method != member) continue;
                if (!il)
                {
                    if (!rows.Add($"  method {member}")) break;
                    Attributes(m.GetCustomAttributes());
                    continue;
                }
                if (m.RelativeVirtualAddress == 0 ||
                    (m.ImplAttributes & System.Reflection.MethodImplAttributes.CodeTypeMask) != System.Reflection.MethodImplAttributes.IL)
                    continue;
                if (!rows.Add($"method {name}::{member} [0x{MetadataTokens.GetToken(methodHandle):X8}]")) break;
                Disassemble(pe.GetMethodBody(m.RelativeVirtualAddress).GetILReader(), md, rows, ct);
            }
        }

        return Inspection.Ok(new { ok = true, action, available = true, lines = rows.Items, truncated = rows.Truncated });

        void Attributes(CustomAttributeHandleCollection attributes)
        {
            foreach (var attr in attributes)
            {
                var constructor = md.GetCustomAttribute(attr).Constructor;
                if (!rows.Add($"    attribute {Symbol(md, constructor)}")) break;
            }
        }
    }

    private static string TypeName(MetadataReader md, TypeDefinitionHandle handle, int depth = 0)
    {
        if (depth > 64) throw new BadImageFormatException();
        var t = md.GetTypeDefinition(handle);
        var name = md.GetString(t.Name);
        var parent = t.GetDeclaringType();
        if (!parent.IsNil) return TypeName(md, parent, depth + 1) + "+" + name;
        return t.Namespace.IsNil ? name : md.GetString(t.Namespace) + "." + name;
    }

    private static string Symbol(MetadataReader md, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
                return TypeName(md, (TypeDefinitionHandle)handle);
            case HandleKind.TypeReference:
                var t = md.GetTypeReference((TypeReferenceHandle)handle);
                return t.Namespace.IsNil ? md.GetString(t.Name) : md.GetString(t.Namespace) + "." + md.GetString(t.Name);
            case HandleKind.MethodDefinition:
                var m = md.GetMethodDefinition((MethodDefinitionHandle)handle);
                return TypeName(md, m.GetDeclaringType()) + "::" + md.GetString(m.Name);
            case HandleKind.FieldDefinition:
                var f = md.GetFieldDefinition((FieldDefinitionHandle)handle);
                return TypeName(md, f.GetDeclaringType()) + "::" + md.GetString(f.Name);
            case HandleKind.MemberReference:
                var member = md.GetMemberReference((MemberReferenceHandle)handle);
                var owner = member.Parent;
                var prefix = owner.Kind is HandleKind.TypeReference or HandleKind.TypeDefinition
                    ? Symbol(md, owner) + "::" : "";
                return prefix + md.GetString(member.Name);
            default:
                return $"0x{MetadataTokens.GetToken(handle):X8}";
        }
    }

    private static void Disassemble(BlobReader reader, MetadataReader md, InspectionRows<string> rows, CancellationToken ct)
    {
        while (reader.RemainingBytes > 0)
        {
            ct.ThrowIfCancellationRequested();
            int offset = reader.Offset;
            ushort value = reader.ReadByte();
            if (value == 0xfe) value = (ushort)(0xfe00 | reader.ReadByte());
            if (!Opcodes.TryGetValue(value, out var opcode)) throw new BadImageFormatException();
            var operand = opcode.OperandType switch
            {
                OperandType.InlineNone => "",
                OperandType.ShortInlineI => reader.ReadSByte().ToString(CultureInfo.InvariantCulture),
                OperandType.ShortInlineVar => reader.ReadByte().ToString(CultureInfo.InvariantCulture),
                OperandType.InlineVar => reader.ReadUInt16().ToString(CultureInfo.InvariantCulture),
                OperandType.InlineI => reader.ReadInt32().ToString(CultureInfo.InvariantCulture),
                OperandType.InlineI8 => reader.ReadInt64().ToString(CultureInfo.InvariantCulture),
                OperandType.ShortInlineR => reader.ReadSingle().ToString("R", CultureInfo.InvariantCulture),
                OperandType.InlineR => reader.ReadDouble().ToString("R", CultureInfo.InvariantCulture),
                OperandType.ShortInlineBrTarget => $"IL_{reader.ReadSByte() + reader.Offset:X4}",
                OperandType.InlineBrTarget => $"IL_{reader.ReadInt32() + reader.Offset:X4}",
                OperandType.InlineSwitch => SwitchTargets(ref reader),
                // Keep #US literals out of the output even if a string contains a password.
                OperandType.InlineString or OperandType.InlineSig => $"0x{reader.ReadInt32():X8}",
                OperandType.InlineMethod or OperandType.InlineType or OperandType.InlineTok or OperandType.InlineField =>
                    Symbol(md, MetadataTokens.EntityHandle(reader.ReadInt32())),
                _ => throw new BadImageFormatException()
            };
            if (!rows.Add($"IL_{offset:X4}: {opcode.Name} {operand}".TrimEnd())) break;
        }
    }

    private static string SwitchTargets(ref BlobReader reader)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > reader.RemainingBytes / 4) throw new BadImageFormatException();
        int end = reader.Offset + count * 4;
        // A large switch cannot fit in one result. Still advance over the whole table.
        var targets = new string[Math.Min(count, 1024)];
        for (int i = 0; i < targets.Length; i++)
            targets[i] = $"IL_{end + reader.ReadInt32():X4}";
        reader.Offset = end;
        return "(" + string.Join(", ", targets) + ")";
    }
}
