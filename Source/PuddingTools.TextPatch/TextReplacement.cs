using System.Text;
using System.Text.RegularExpressions;

namespace PuddingTools.TextPatch;

public sealed record TextMatch(int Index, int Length, string Strategy);

internal sealed record NormalizedTextIndex(string Text, IReadOnlyList<int> OriginalIndexes);

public static class TextReplacement
{
    // The line-operation path normalizes inserted text before rejoining, but the string-replace
    // path splices new_text verbatim — an LF snippet inserted into a CRLF file produced mixed
    // CRLF/LF endings. Convert new_text to the file's dominant line ending.
    public static string NormalizeEolToHost(string text, string original)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('\n') < 0)
            return text;

        var crlfCount = 0;
        var lfOnlyCount = 0;
        for (var i = 0; i < original.Length; i++)
        {
            if (original[i] != '\n')
                continue;
            if (i > 0 && original[i - 1] == '\r')
                crlfCount++;
            else
                lfOnlyCount++;
        }

        if (crlfCount == 0 && lfOnlyCount == 0)
            return text;

        var normalized = text.Replace("\r\n", "\n");
        return crlfCount > lfOnlyCount ? normalized.Replace("\n", "\r\n") : normalized;
    }

    public static IReadOnlyList<TextMatch> FindReplacementCandidates(
        string original, string oldText, string newText, bool allowCssAwareNormalization)
    {
        var exact = FindLiteralMatches(original, oldText, "exact");
        if (exact.Count > 0)
            return exact;

        if (IsAmbiguousBlockPattern(oldText, original))
            return [];

        // P0-1: line endings are not content. A snippet authored with LF must match CRLF text (and a
        // CRLF snippet must match LF text) as an exact match modulo EOL, *before* the strategies that
        // ignore whitespace: those also ignore indentation, guess the span and refuse an ambiguous
        // boundary (P0-2). Only \r\n and \n fold to \n here — every other character, indentation
        // included, must still match. A lone \r is dropped by this normalization, so it never invents a
        // match; such text falls through to the tolerant path with its refusal guard.
        var eolEquivalent = FindNormalizedMatches(
            original,
            oldText,
            "eol-equivalent",
            static c => c == '\r' ? null : c == '\n' ? "\n" : c.ToString());
        if (eolEquivalent.Count > 0)
            return eolEquivalent;

        List<TextMatch> candidates = FindNormalizedMatches(
            original,
            oldText,
            "whitespace-tolerant",
            static c => char.IsWhiteSpace(c) ? null : c.ToString());
        if (candidates.Count == 0)
        {
            // P2-4: CSS-aware normalization — only for stylesheet-family files. It deletes `{ } ; , :`,
            // which are exactly the characters that make a code anchor unambiguous: measured in the
            // field on 2026-11-22, an old_text carrying one extra ':' was still accepted for a .py file
            // through this path and wrote a SyntaxError to disk.
            if (allowCssAwareNormalization && (LooksLikeCssSource(oldText) || LooksLikeCssSource(original)))
            {
                candidates = FindNormalizedMatches(
                    original,
                    oldText,
                    "css-aware",
                    NormalizeCssChar);

                // P2-4b: a normalized span ends at the last *kept* character, so the surviving
                // structural characters stay behind and a replacement duplicates them: measured on the
                // deployed build 2026-11-22, ".a { color: red }" with anchor ".a { color: red };"
                // produced ".a { color: blue } }". The anchor already states how many droppable
                // characters follow its last kept character, so that run is the budget for what to
                // consume from the file. An anchor ending in a kept character ("color: red") consumes
                // nothing, which is what keeps a following "; background: blue" intact.
                if (candidates.Count > 0)
                    candidates = ExtendCssAwareSpans(original, oldText, candidates);
            }

            if (candidates.Count == 0)
            {
                candidates = FindNormalizedMatches(
                    original,
                    oldText,
                    "punctuation-normalized",
                    NormalizePunctuationChar);
            }
        }

        return ExpandLeadingWhitespace(original, oldText, newText, candidates);
    }

    // Normalized matching skips whitespace, so the match span starts at the first content
    // character. When old_text itself begins with whitespace (typical snippet indentation), the
    // original line's leading indent would survive the replacement and stack with the indent
    // inside new_text (+4/+8/+12 drift). Extend the span left over the same-line indent run —
    // plus one preceding newline, and only when both old_text and new_text start with a line break
    // so that the break stays symmetric. The asymmetric shape never reaches this method: the tolerant
    // path refuses it as an ambiguous boundary before the span is used — see
    // DescribeAmbiguousBoundaryChange (P0-2, defect measured in the field on 2026-10-07).
    private static List<TextMatch> ExpandLeadingWhitespace(
        string original, string oldText, string newText, List<TextMatch> matches)
    {
        if (matches.Count == 0 || !char.IsWhiteSpace(oldText[0]))
            return matches;

        var includeNewline = StartsWithLineBreak(oldText) && StartsWithLineBreak(newText);

        for (var i = 0; i < matches.Count; i++)
        {
            var match = matches[i];
            var start = match.Index;
            while (start > 0 && (original[start - 1] == ' ' || original[start - 1] == '\t'))
                start--;
            if (includeNewline)
            {
                if (start >= 2 && original[start - 1] == '\n' && original[start - 2] == '\r')
                    start -= 2;
                else if (start >= 1 && (original[start - 1] == '\n' || original[start - 1] == '\r'))
                    start--;
            }
            if (start != match.Index)
                matches[i] = new TextMatch(start, match.Index + match.Length - start, match.Strategy);
        }

        return matches;
    }

    public static bool StartsWithLineBreak(string text)
        => text.Length > 0 && IsLineBreakChar(text[0]);

    private static bool IsLineBreakChar(char c) => c == '\n' || c == '\r';

    private static bool EndsWithLineBreak(string text)
        => text.Length > 0 && IsLineBreakChar(text[^1]);

    // Counts logical line breaks: \r\n counts once, a lone \r or \n counts once.
    private static int CountLineBreaks(string text)
    {
        var count = 0;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                count++;
                if (i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
            }
            else if (text[i] == '\n')
            {
                count++;
            }
        }

        return count;
    }

    // P0-2: an exact or EOL-equivalent match carries its boundary literally; every other (tolerant)
    // strategy normalizes whitespace away while searching, so the span it returns is a guess — a space
    // in old_text can stand for a line break in the file. Whatever the strategy, the span must account
    // for exactly the line breaks old_text carries; a guessed span must additionally agree with new_text
    // about the leading and trailing break shape. Otherwise the write is refused instead of guessed:
    // the caller gets ambiguous_boundary_change and the file keeps its bytes.
    public static string? DescribeAmbiguousBoundaryChange(
        string original, string oldText, string newText, TextMatch match, string relPath)
    {
        var span = original.Substring(match.Index, match.Length);
        var oldLeading = StartsWithLineBreak(oldText);
        var newLeading = StartsWithLineBreak(newText);
        var oldTrailing = EndsWithLineBreak(oldText);
        var newTrailing = EndsWithLineBreak(newText);
        var oldBreaks = CountLineBreaks(oldText);
        var spanBreaks = CountLineBreaks(span);

        // The break a tolerant span consumed to reach the anchored content is old_text's own leading
        // break, so it is already counted in oldBreaks — never add a second allowance for it.
        var literal = match.Strategy.Equals("exact", StringComparison.Ordinal)
            || match.Strategy.Equals("eol-equivalent", StringComparison.Ordinal);
        var breaksMatch = spanBreaks == oldBreaks;
        var shapeMatches = oldLeading == newLeading && oldTrailing == newTrailing;
        if (breaksMatch && (literal || shapeMatches))
            return null;

        if (!breaksMatch)
        {
            return $"ambiguous_boundary_change: old_string matched in {relPath} using {match.Strategy} " +
                   $"matching at L{GetLineNumberOf(original, match.Index)}, but the matched span carries " +
                   $"{spanBreaks} line break(s) while old_text carries {oldBreaks}: that strategy rewrote " +
                   "a line boundary old_text does not account for. Nothing was written. Set old_text to the " +
                   "text as it appears in the file, or match the text exactly.";
        }

        return $"ambiguous_boundary_change: old_string matched in {relPath} using {match.Strategy} " +
               $"matching at L{GetLineNumberOf(original, match.Index)}, and old_text/new_text disagree " +
               $"about the line-break shape of that boundary (leading break old/new=" +
               $"{oldLeading}/{newLeading}, trailing break old/new={oldTrailing}/{newTrailing}). Nothing " +
               "was written. Repeat the same line breaks in new_text as old_text has, or match the text " +
               "exactly so the boundary is not guessed.";
    }

    // A span that begins on the LF half of a CRLF pair would split the pair in two and leave an
    // orphan CR behind, so widen it to cover the whole line break. Only the start needs widening: every
    // strategy reaches its span through a canonical index that maps a break to its LF byte (the CR byte
    // is dropped there), so a span can never end between the CR and the LF either.
    public static TextMatch WidenToWholeLineBreak(string original, TextMatch match)
        => match.Length > 0
            && match.Index >= 1
            && match.Index < original.Length
            && original[match.Index] == '\n'
            && original[match.Index - 1] == '\r'
            ? new TextMatch(match.Index - 1, match.Length + 1, match.Strategy)
            : match;

    private static bool IsAmbiguousBlockPattern(string oldText, string original)
    {
        var normalized = Regex.Replace(oldText, @"\s+", " ");
        var catchCount = Regex.Matches(normalized, @"\bcatch\s*\(").Count;
        var closeCount = Regex.Matches(
            normalized, @"\}\s*(catch|finally|try|else|namespace|class|struct)\b").Count;

        if (catchCount >= 2 || closeCount >= 2)
            return true;

        var normOld = Regex.Replace(oldText, @"\s+", " ").Trim();
        var normOrg = Regex.Replace(original, @"\s+", " ");
        var cnt = 0;
        var idx = 0;
        while ((idx = normOrg.IndexOf(normOld, idx, StringComparison.Ordinal)) >= 0)
        {
            if (++cnt >= 2) return true;
            idx += normOld.Length;
        }

        return false;
    }

    private static List<TextMatch> FindLiteralMatches(string original, string oldText, string strategy)
    {
        var matches = new List<TextMatch>();
        var start = 0;
        while (start <= original.Length)
        {
            var idx = original.IndexOf(oldText, start, StringComparison.Ordinal);
            if (idx < 0)
                break;

            matches.Add(new TextMatch(idx, oldText.Length, strategy));
            start = idx + Math.Max(1, oldText.Length);
        }

        return matches;
    }

    private static List<TextMatch> FindNormalizedMatches(
        string original,
        string oldText,
        string strategy,
        Func<char, string?> normalize)
    {
        var source = BuildNormalizedIndex(original, normalize);
        var search = BuildNormalizedIndex(oldText, normalize);
        if (string.IsNullOrEmpty(search.Text) || string.IsNullOrEmpty(source.Text))
            return [];

        var matches = new List<TextMatch>();
        var start = 0;
        while (start <= source.Text.Length)
        {
            var idx = source.Text.IndexOf(search.Text, start, StringComparison.Ordinal);
            if (idx < 0)
                break;

            var end = idx + search.Text.Length - 1;
            if (idx < source.OriginalIndexes.Count && end < source.OriginalIndexes.Count)
            {
                var originalStart = source.OriginalIndexes[idx];
                var originalEnd = source.OriginalIndexes[end] + 1;
                matches.Add(new TextMatch(originalStart, originalEnd - originalStart, strategy));
            }

            start = idx + Math.Max(1, search.Text.Length);
        }

        return matches;
    }

    private static NormalizedTextIndex BuildNormalizedIndex(string value, Func<char, string?> normalize)
    {
        var text = new StringBuilder();
        var indexes = new List<int>();

        for (var i = 0; i < value.Length; i++)
        {
            var normalized = normalize(value[i]);
            if (string.IsNullOrEmpty(normalized))
                continue;

            foreach (var c in normalized)
            {
                text.Append(c);
                indexes.Add(i);
            }
        }

        return new NormalizedTextIndex(text.ToString(), indexes);
    }

    private static string? NormalizePunctuationChar(char c)
    {
        if (char.IsWhiteSpace(c))
            return null;

        return c switch
        {
            '\u2018' or '\u2019' or '\u201A' or '\u201B' => "'",
            '\u201C' or '\u201D' or '\u201E' or '\u201F' => "\"",
            '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2212' => "-",
            '\u2026' => "...",
            '\u00A0' => null,
            _ => c.ToString(),
        };
    }

    // P2-4: CSS-aware normalization — collapses whitespace AND structural chars ({ } ; , :)
    private static string? NormalizeCssChar(char c)
    {
        if (char.IsWhiteSpace(c)) return null;
        if (c is '{' or '}' or ';' or ',' or ':') return null;
        return c.ToString();
    }

    // True for every character the CSS normalizer drops except the line terminator: the structural set
    // plus ordinary whitespace. '\n' never qualifies, so a span can never merge two lines.
    private static bool IsCssDroppable(char c) => c != '\n' && NormalizeCssChar(c) is null;

    // P2-4b: see the call site. The anchor's own leading and trailing droppable runs bound how far the
    // span may grow; growth stops at any kept character and never crosses a line terminator.
    private static List<TextMatch> ExtendCssAwareSpans(
        string original, string oldText, List<TextMatch> matches)
    {
        var leadingBudget = CountLeadingCssDroppable(oldText);
        var trailingBudget = CountTrailingCssDroppable(oldText);
        if (leadingBudget == 0 && trailingBudget == 0)
            return matches;

        var adjusted = new List<TextMatch>(matches.Count);
        foreach (var match in matches)
        {
            var start = match.Index;
            var end = match.Index + match.Length;

            if (!TryExtendTrailingCssRun(original, end, oldText, trailingBudget, out end))
                continue;

            if (!TryExtendLeadingCssRun(original, start, oldText, leadingBudget, out start))
                continue;

            adjusted.Add(new TextMatch(start, end - start, match.Strategy));
        }

        return adjusted;
    }

    // P2-4c: alignment, not just a budget. The anchor names the structural characters it expects to
    // sit on, so the file may offer fewer of them (an anchor written slightly wider, e.g.
    // ".a { color: red };" against ".a { color: red }") but the first structural character it does
    // offer has to be the one the anchor named. Measured on the deployed build 2026-11-22: anchor
    // ".a { color: red }" against ".a { color: red; background: blue }" consumed the ';' because the
    // budget only counted characters, producing ".a { color: green }background: blue }" - an
    // unparseable stylesheet that the caller was told was a success. Returning false here refuses the
    // match instead, so the caller re-reads the file rather than silently corrupting it.
    private static bool TryExtendTrailingCssRun(
        string original, int end, string oldText, int trailingRun, out int newEnd)
    {
        newEnd = end;
        if (trailingRun == 0)
            return true;

        // Every structural character the file offers inside the droppable run has to be one the
        // anchor itself declared. An anchor closing on '}' that meets the file's ';' is a different
        // boundary, not a formatting difference: consuming it produced
        // ".a { color: green }background: blue }" on the deployed build 2026-11-22, so such a match
        // is refused instead of rewritten.
        var awaited = new HashSet<char>();
        for (var i = oldText.Length - trailingRun; i < oldText.Length; i++)
        {
            if (!char.IsWhiteSpace(oldText[i]))
                awaited.Add(oldText[i]);
        }

        if (awaited.Count == 0)
        {
            // The anchor ends in plain whitespace: consume whitespace only, never a structural character.
            while (newEnd < original.Length && original[newEnd] != '\n' && char.IsWhiteSpace(original[newEnd]))
                newEnd++;
            return true;
        }

        while (end < original.Length && original[end] != '\n' && IsCssDroppable(original[end]))
        {
            if (!char.IsWhiteSpace(original[end]))
            {
                if (!awaited.Contains(original[end]))
                    return false;

                newEnd = end + 1;
            }

            end++;
        }

        return true;
    }

    // Mirror of TryExtendTrailingCssRun for the leading side; whitespace is skipped on both ends and
    // the run never crosses a line terminator.
    private static bool TryExtendLeadingCssRun(
        string original, int start, string oldText, int leadingRun, out int newStart)
    {
        newStart = start;
        if (leadingRun == 0)
            return true;

        // Mirror of the trailing set check: the file's leading run may only contain structural
        // characters the anchor declared, and the span never crosses a line terminator.
        var awaited = new HashSet<char>();
        for (var i = 0; i < leadingRun; i++)
        {
            if (!char.IsWhiteSpace(oldText[i]))
                awaited.Add(oldText[i]);
        }

        if (awaited.Count == 0)
        {
            while (newStart > 0 && original[newStart - 1] != '\n' && char.IsWhiteSpace(original[newStart - 1]))
                newStart--;
            return true;
        }

        while (start > 0 && original[start - 1] != '\n' && IsCssDroppable(original[start - 1]))
        {
            start--;
            if (!char.IsWhiteSpace(original[start]))
            {
                if (!awaited.Contains(original[start]))
                    return false;

                newStart = start;
            }
        }

        return true;
    }

    private static int CountLeadingCssDroppable(string text)
    {
        var count = 0;
        while (count < text.Length && IsCssDroppable(text[count]))
            count++;
        return count;
    }

    private static int CountTrailingCssDroppable(string text)
    {
        var count = 0;
        while (count < text.Length && IsCssDroppable(text[text.Length - 1 - count]))
            count++;
        return count;
    }

    // P2-4: Heuristic — true when text contains CSS-like tokens
    private static bool LooksLikeCssSource(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var hits = 0;
        if (Regex.IsMatch(text, @"[-\w]+\s*:\s*[^;{}]+")) hits++;
        if (Regex.IsMatch(text, @"[.#]?[-\w]+\s*\{", RegexOptions.None)) hits++;
        if (Regex.IsMatch(text, @"-webkit-|-moz-|-ms-|-o-")) hits++;
        return hits >= 2;
    }

    // CSS-family extensions are the only place where dropping { } ; , : is a courtesy rather than
    // data loss. Everything else (C#, Python, JSON, Markdown, XAML) treats those characters as
    // content, so the tolerant strategy must not be reachable there.
    public static bool IsCssFamilyPath(string? path)
    {
        var ext = Path.GetExtension(path ?? string.Empty);
        return ext.Equals(".css", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".scss", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".sass", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".less", StringComparison.OrdinalIgnoreCase);
    }

    public static string ApplyReplacements(string original, List<(int Index, int Length, string NewText)> replacements)
    {
        if (replacements.Count == 0) return original;
        replacements.Sort((a, b) => b.Index.CompareTo(a.Index));
        var result = original;
        foreach (var (idx, len, newTxt) in replacements)
            result = result.Remove(idx, len).Insert(idx, newTxt);
        return result;
    }

    public static int GetLineNumberOf(string content, int charIndex)
    {
        int pos = 0;
        var ln = content.Replace("\r\n", "\n").Split('\n');
        for (int i = 0; i < ln.Length; i++)
        {
            pos += ln[i].Length + 1;
            if (pos > charIndex) return i + 1;
        }
        return ln.Length;
    }
}
