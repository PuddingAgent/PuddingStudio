using System.Text.Json;
using System.Text.RegularExpressions;

namespace PuddingPipelineDsl;

/// <summary>OR → AND → predicate；每次求值都校验整个输入。缺失路径不等于 JSON null。</summary>
internal sealed partial class PipelineConditionParser(string expression, PipelineExpressionContext context)
{
    [GeneratedRegex(@"\G\s*(?<token>" + PipelineTemplateRenderer.PathPattern + "|" + PipelineTemplateRenderer.JsonString
        + @"|'(?:[^'\\]|\\['\\])*'|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?|==|!=|>=|<=|&&|\|\||[()<>,])")]
    private static partial Regex Token();

    private int _position;
    private string? _token;
    private bool _valid = true;

    internal static bool Evaluate(string text, PipelineExpressionContext context)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 8192) return false;
        var parser = new PipelineConditionParser(text.Trim(), context);
        parser.Advance();
        var result = parser.ReadOr(0);
        return parser._valid && parser._token is null && result;
    }

    private void Advance()
    {
        _token = null;
        if (_position == expression.Length) return;
        var match = Token().Match(expression, _position);
        if (!match.Success) { _valid = false; return; }
        _position += match.Length;
        _token = match.Groups["token"].Value;
    }

    private bool Take(string token)
    {
        if (_token != token) return false;
        Advance();
        return true;
    }

    private void Expect(string token)
    {
        if (!Take(token)) _valid = false;
    }

    private bool ReadOr(int depth)
    {
        var result = ReadAnd(depth);
        while (Take("||")) result |= ReadAnd(depth);
        return result;
    }

    private bool ReadAnd(int depth)
    {
        var result = ReadPredicate(depth);
        while (Take("&&")) result &= ReadPredicate(depth);
        return result;
    }

    private bool ReadPredicate(int depth)
    {
        if (depth > 64) { _valid = false; return false; }
        if (Take("("))
        {
            var result = ReadOr(depth + 1);
            Expect(")");
            return result;
        }
        if (Take("exists"))
        {
            var parens = Take("(");
            var found = ReadValue().ValueKind != JsonValueKind.Undefined;
            if (parens) Expect(")");
            return found;
        }
        if (_token is "contains" or "startsWith")
        {
            var op = _token;
            Advance();
            Expect("(");
            var lhs = ReadValue();
            Expect(",");
            var rhs = ReadValue();
            Expect(")");
            return Compare(lhs, op, rhs);
        }
        var left = ReadValue();
        var comparison = _token;
        if (comparison is not ("==" or "!=" or "<" or "<=" or ">" or ">=" or "startsWith" or "contains"))
            return left.ValueKind == JsonValueKind.True;
        Advance();
        return Compare(left, comparison, ReadValue());
    }

    private JsonElement ReadValue()
    {
        var token = _token;
        Advance();
        if (token is null) { _valid = false; return default; }
        if (token[0] == '\'' && token.Length >= 2)
            return JsonSerializer.SerializeToElement(token[1..^1].Replace("\\'", "'").Replace("\\\\", "\\"));
        if (token[0] == '"' || token[0] == '-' || char.IsAsciiDigit(token[0]) || token is "true" or "false" or "null")
        {
            try { return JsonSerializer.Deserialize<JsonElement>(token); }
            catch (JsonException) { _valid = false; return default; }
        }
        var first = token.IndexOfAny(['.', '[']);
        if ((first < 0 ? token : token[..first]) is not ("input" or "outputs" or "upstream" or "runId" or "nodeId"))
            _valid = false;
        PipelineTemplateRenderer.TryResolveValue(token, context, out var value);
        return value;
    }

    private static bool Compare(JsonElement left, string op, JsonElement right)
    {
        if (left.ValueKind == JsonValueKind.Undefined || right.ValueKind == JsonValueKind.Undefined) return false;
        if (op == "contains" && left.ValueKind == JsonValueKind.Array)
            return left.EnumerateArray().Any(item => JsonElement.DeepEquals(item, right));
        if (op is "==" or "!=")
        {
            var equal = JsonElement.DeepEquals(left, right);
            return op == "==" ? equal : !equal;
        }
        if (op is "contains" or "startsWith")
        {
            if (left.ValueKind != JsonValueKind.String || right.ValueKind != JsonValueKind.String) return false;
            return op == "contains" ? left.GetString()!.Contains(right.GetString()!, StringComparison.Ordinal)
                : left.GetString()!.StartsWith(right.GetString()!, StringComparison.Ordinal);
        }
        if (left.ValueKind != JsonValueKind.Number || right.ValueKind != JsonValueKind.Number
            || !left.TryGetDecimal(out var x) || !right.TryGetDecimal(out var y)) return false;
        return op switch { "<" => x < y, "<=" => x <= y, ">" => x > y, ">=" => x >= y, _ => false };
    }
}
