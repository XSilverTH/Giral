#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Giral.Localization;

internal readonly struct PoKey : IEquatable<PoKey>
{
    public PoKey(string? context, string id)
    {
        Context = context;
        Id = id;
    }

    public string? Context { get; }
    public string Id { get; }

    public bool Equals(PoKey other) =>
        string.Equals(Context, other.Context, StringComparison.Ordinal) &&
        string.Equals(Id, other.Id, StringComparison.Ordinal);

    public override bool Equals(object? obj) => obj is PoKey other && Equals(other);

    public override int GetHashCode()
    {
        unchecked
        {
            var h1 = Context is null ? 0 : StringComparer.Ordinal.GetHashCode(Context);
            var h2 = StringComparer.Ordinal.GetHashCode(Id);
            return (h1 * 397) ^ h2;
        }
    }
}

internal sealed class PoEntry
{
    public PoEntry(
        string? context,
        string id,
        string? pluralId,
        string translation,
        IReadOnlyList<string> pluralTranslations,
        bool isFuzzy,
        int line)
    {
        Context = context;
        Id = id;
        PluralId = pluralId;
        Translation = translation;
        PluralTranslations = pluralTranslations;
        IsFuzzy = isFuzzy;
        Line = line;
    }

    public string? Context { get; }
    public string Id { get; }
    public string? PluralId { get; }
    public string Translation { get; }
    public IReadOnlyList<string> PluralTranslations { get; }
    public bool IsFuzzy { get; }
    public int Line { get; }

    public bool IsPlural => PluralId is not null;

    public bool IsTranslated
    {
        get
        {
            if (IsFuzzy)
                return false;
            if (!IsPlural)
                return Translation.Length > 0;
            if (PluralTranslations.Count == 0)
                return false;
            for (var i = 0; i < PluralTranslations.Count; i++)
            {
                if (PluralTranslations[i].Length == 0)
                    return false;
            }
            return true;
        }
    }
}

internal sealed class PoParseError
{
    public PoParseError(int line, string message)
    {
        Line = line;
        Message = message;
    }

    public int Line { get; }
    public string Message { get; }
}

internal readonly struct PlaceholderAnalysis
{
    public PlaceholderAnalysis(int arity, bool isValid, string? errorMessage)
    {
        Arity = arity;
        IsValid = isValid;
        ErrorMessage = errorMessage;
    }

    public int Arity { get; }
    public bool IsValid { get; }
    public string? ErrorMessage { get; }
}

internal sealed class PoCatalog
{
    private readonly Dictionary<PoKey, PoEntry> byKey;

    private PoCatalog(
        string? header,
        int nplurals,
        string? pluralExpression,
        List<PoEntry> entries,
        Dictionary<PoKey, PoEntry> byKey)
    {
        Header = header;
        Nplurals = nplurals;
        PluralExpression = pluralExpression;
        Entries = entries;
        this.byKey = byKey;
    }

    public string? Header { get; }
    public int Nplurals { get; }
    public string? PluralExpression { get; }
    public IReadOnlyList<PoEntry> Entries { get; }

    public bool TryGetEntry(string? context, string id, out PoEntry entry) =>
        byKey.TryGetValue(new PoKey(context, id), out entry!);

    public static PoCatalog? Parse(string content, out List<PoParseError> errors)
    {
        errors = new List<PoParseError>();
        if (content is null)
        {
            errors.Add(new PoParseError(1, "PO content cannot be null."));
            return null;
        }

        var lines = SplitLines(content);
        var entries = new List<PoEntry>();
        var byKey = new Dictionary<PoKey, PoEntry>();
        string? header = null;

        var i = 0;
        while (i < lines.Count)
        {
            var rawLine = lines[i].Trim();
            if (rawLine.Length == 0)
            {
                i++;
                continue;
            }

            var isFuzzy = false;
            var hasContent = false;
            while (i < lines.Count)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.Length == 0)
                {
                    if (hasContent)
                        break;
                    i++;
                    continue;
                }

                if (trimmed[0] == '#')
                {
                    if (trimmed.StartsWith("#,", StringComparison.Ordinal))
                    {
                        var flags = trimmed.Substring(2).Split(',');
                        for (var f = 0; f < flags.Length; f++)
                        {
                            if (string.Equals(flags[f].Trim(), "fuzzy", StringComparison.Ordinal))
                                isFuzzy = true;
                        }
                    }
                    else if (trimmed.StartsWith("#~", StringComparison.Ordinal))
                    {
                        // Obsolete entry; skip consecutive #~ lines.
                        while (i < lines.Count && lines[i].Trim().StartsWith("#~", StringComparison.Ordinal))
                            i++;
                        isFuzzy = false;
                        continue;
                    }
                    i++;
                    continue;
                }

                hasContent = true;
                break;
            }

            if (i >= lines.Count || !hasContent)
                break;

            var entryStartLine = i + 1;
            string? msgctxt = null;
            string? msgid = null;
            string? msgidPlural = null;
            string? msgstr = null;
            var pluralForms = new SortedDictionary<int, string>();
            var sawKeyword = false;

            while (i < lines.Count)
            {
                var trimmed = lines[i].Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                    break;

                if (TryReadDirective(lines, ref i, "msgctxt", errors, out var ctxValue))
                {
                    if (msgctxt is not null || msgid is not null)
                        errors.Add(new PoParseError(i, "Unexpected 'msgctxt' directive."));
                    msgctxt = ctxValue;
                    sawKeyword = true;
                }
                else if (TryReadDirective(lines, ref i, "msgid_plural", errors, out var pluralIdValue))
                {
                    if (msgid is null)
                        errors.Add(new PoParseError(i, "'msgid_plural' must follow 'msgid'."));
                    if (msgidPlural is not null)
                        errors.Add(new PoParseError(i, "Duplicate 'msgid_plural' directive."));
                    msgidPlural = pluralIdValue;
                    sawKeyword = true;
                }
                else if (TryReadDirective(lines, ref i, "msgid", errors, out var idValue))
                {
                    if (msgid is not null)
                        break; // Start of next entry without blank line separator.
                    msgid = idValue;
                    sawKeyword = true;
                }
                else if (TryReadPluralStrDirective(lines, ref i, errors, out var pluralIndex, out var pluralValue))
                {
                    if (msgid is null)
                        errors.Add(new PoParseError(i, "'msgstr[N]' must follow 'msgid'."));
                    if (pluralForms.ContainsKey(pluralIndex))
                        errors.Add(new PoParseError(i, $"Duplicate 'msgstr[{pluralIndex}]' directive."));
                    pluralForms[pluralIndex] = pluralValue;
                    sawKeyword = true;
                }
                else if (TryReadDirective(lines, ref i, "msgstr", errors, out var strValue))
                {
                    if (msgid is null)
                        errors.Add(new PoParseError(i, "'msgstr' must follow 'msgid'."));
                    if (msgstr is not null)
                        errors.Add(new PoParseError(i, "Duplicate 'msgstr' directive."));
                    msgstr = strValue;
                    sawKeyword = true;
                }
                else
                {
                    errors.Add(new PoParseError(i + 1, $"Unexpected PO syntax: '{trimmed}'."));
                    i++;
                }
            }

            if (!sawKeyword)
                continue;

            if (msgid is null)
            {
                errors.Add(new PoParseError(entryStartLine, "PO entry is missing 'msgid'."));
                continue;
            }

            if (msgidPlural is null && msgstr is null && pluralForms.Count == 0)
            {
                errors.Add(new PoParseError(entryStartLine, $"PO entry '{msgid}' is missing 'msgstr'."));
                continue;
            }

            if (msgidPlural is not null && msgstr is not null)
            {
                errors.Add(new PoParseError(entryStartLine, $"Plural PO entry '{msgid}' must use 'msgstr[N]' rather than 'msgstr'."));
                continue;
            }

            if (msgidPlural is null && pluralForms.Count > 0)
            {
                errors.Add(new PoParseError(entryStartLine, $"PO entry '{msgid}' uses 'msgstr[N]' without 'msgid_plural'."));
                continue;
            }

            if (msgctxt is null && msgid.Length == 0 && msgidPlural is null)
            {
                if (header is not null)
                    errors.Add(new PoParseError(entryStartLine, "Duplicate PO header entry."));
                else
                    header = msgstr ?? "";
                continue;
            }

            var pluralList = Array.Empty<string>();
            if (msgidPlural is not null)
            {
                if (pluralForms.Count > 0)
                {
                    var maxIdx = pluralForms.Keys.Max();
                    var arr = new string[maxIdx + 1];
                    for (var k = 0; k < arr.Length; k++)
                        arr[k] = pluralForms.TryGetValue(k, out var val) ? val : "";
                    pluralList = arr;
                }
            }

            var key = new PoKey(msgctxt, msgid);
            if (byKey.ContainsKey(key))
            {
                var ctxDesc = msgctxt is null ? "" : $" (context '{msgctxt}')";
                errors.Add(new PoParseError(entryStartLine, $"Duplicate PO entry for key '{msgid}'{ctxDesc}."));
                continue;
            }

            var entry = new PoEntry(
                msgctxt,
                msgid,
                msgidPlural,
                msgstr ?? "",
                pluralList,
                isFuzzy,
                entryStartLine);
            entries.Add(entry);
            byKey.Add(key, entry);
        }

        if (errors.Count > 0)
            return null;

        ParsePluralFormsHeader(header, out var nplurals, out var pluralExpr);
        return new PoCatalog(header, nplurals, pluralExpr, entries, byKey);
    }

    public static PlaceholderAnalysis AnalyzePlaceholders(string text)
    {
        if (string.IsNullOrEmpty(text))
            return new PlaceholderAnalysis(0, true, null);

        var maxIndex = -1;
        var hasPlaceholders = false;
        var hasSuspiciousBrace = false;
        string? suspiciousMessage = null;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (ch == '{')
            {
                if (i + 1 < text.Length && text[i + 1] == '{')
                {
                    i++;
                    continue;
                }

                var close = text.IndexOf('}', i + 1);
                if (close < 0)
                {
                    hasSuspiciousBrace = true;
                    suspiciousMessage ??= "Unclosed format placeholder '{'.";
                    break;
                }

                var inside = text.Substring(i + 1, close - i - 1);
                if (TryParsePlaceholderIndex(inside, out var index))
                {
                    hasPlaceholders = true;
                    if (index > maxIndex)
                        maxIndex = index;
                    i = close;
                }
                else
                {
                    hasSuspiciousBrace = true;
                    suspiciousMessage ??= $"Invalid format placeholder '{{{inside}}}'. Expected numeric placeholder like '{{0}}'.";
                    i = close;
                }
            }
            else if (ch == '}')
            {
                if (i + 1 < text.Length && text[i + 1] == '}')
                {
                    i++;
                    continue;
                }
                hasSuspiciousBrace = true;
                suspiciousMessage ??= "Unescaped closing brace '}' in format string.";
            }
        }

        if (hasPlaceholders && hasSuspiciousBrace)
            return new PlaceholderAnalysis(0, false, suspiciousMessage);

        if (!hasPlaceholders)
            return new PlaceholderAnalysis(0, true, null);

        return new PlaceholderAnalysis(maxIndex + 1, true, null);
    }

    public static string MergeWithSource(PoCatalog target, PoCatalog source)
    {
        var sb = new StringBuilder();
        var headerText = target.Header;
        if (string.IsNullOrEmpty(headerText))
            headerText = source.Header;
        if (string.IsNullOrEmpty(headerText))
            headerText = "Content-Type: text/plain; charset=UTF-8\nPlural-Forms: nplurals=2; plural=(n != 1);\n";
        else if (!HasCharsetHeader(headerText!))
            headerText = EnsureUtf8Header(headerText!);

        var targetNplurals = target.Nplurals > 0 ? target.Nplurals : (source.Nplurals > 0 ? source.Nplurals : 2);
        if (!HasPluralFormsHeader(headerText!) && HasPluralFormsHeader(source.Header ?? ""))
        {
            var pf = ExtractHeaderLine(source.Header!, "Plural-Forms");
            if (pf is not null)
            {
                if (!headerText!.EndsWith("\n", StringComparison.Ordinal))
                    headerText += "\n";
                headerText += pf + "\n";
                targetNplurals = source.Nplurals;
            }
        }

        WriteEntry(sb, null, "", null, headerText!, Array.Empty<string>());
        sb.AppendLine();

        var written = new HashSet<PoKey>();
        foreach (var entry in target.Entries)
        {
            var key = new PoKey(entry.Context, entry.Id);
            written.Add(key);

            if (entry.IsTranslated)
            {
                WriteEntry(sb, entry.Context, entry.Id, entry.PluralId, entry.Translation, entry.PluralTranslations);
                sb.AppendLine();
                continue;
            }

            if (source.TryGetEntry(entry.Context, entry.Id, out var fallback))
            {
                WriteFallbackEntry(sb, fallback, fallback.PluralId, targetNplurals);
                sb.AppendLine();
            }
        }

        foreach (var sourceEntry in source.Entries)
        {
            var key = new PoKey(sourceEntry.Context, sourceEntry.Id);
            if (written.Contains(key))
                continue;

            WriteFallbackEntry(sb, sourceEntry, sourceEntry.PluralId, targetNplurals);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public static int EvaluatePluralIndex(string? pluralExpression, int nplurals, long count)
    {
        if (nplurals <= 1)
            return 0;
        var n = count < 0 ? 0L : count;
        if (string.IsNullOrWhiteSpace(pluralExpression))
            return n == 1 ? 0 : 1;

        var parser = new PluralExpressionParser(pluralExpression!, n);
        if (parser.TryEvaluate(out var value))
        {
            var idx = (int)value;
            if (idx < 0) return 0;
            if (idx >= nplurals) return nplurals - 1;
            return idx;
        }
        return n == 1 ? 0 : 1;
    }

    public static void ParsePluralFormsHeader(string? header, out int nplurals, out string? pluralExpression)
    {
        nplurals = 2;
        pluralExpression = "n != 1";
        if (string.IsNullOrWhiteSpace(header))
            return;

        var line = ExtractHeaderLine(header!, "Plural-Forms");
        if (line is null)
            return;

        var parts = line.Substring("Plural-Forms:".Length).Split(';');
        foreach (var raw in parts)
        {
            var part = raw.Trim();
            if (part.StartsWith("nplurals=", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(part.Substring("nplurals=".Length).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 1)
                    nplurals = parsed;
            }
            else if (part.StartsWith("plural=", StringComparison.OrdinalIgnoreCase))
            {
                pluralExpression = part.Substring("plural=".Length).Trim();
            }
        }
    }

    private static void WriteFallbackEntry(StringBuilder sb, PoEntry source, string? pluralId, int targetNplurals)
    {
        if (!source.IsPlural && pluralId is null)
        {
            WriteEntry(sb, source.Context, source.Id, null, source.Translation, Array.Empty<string>());
            return;
        }

        var forms = new string[targetNplurals];
        var srcForms = source.PluralTranslations;
        for (var idx = 0; idx < targetNplurals; idx++)
        {
            if (srcForms.Count == 0)
                forms[idx] = source.Translation;
            else if (targetNplurals == 1)
                forms[0] = srcForms.Count > 1 && srcForms[1].Length > 0 ? srcForms[1] : srcForms[0];
            else
                forms[idx] = idx < srcForms.Count ? srcForms[idx] : srcForms[srcForms.Count - 1];
        }

        WriteEntry(sb, source.Context, source.Id, pluralId ?? source.PluralId, "", forms);
    }

    private static void WriteEntry(
        StringBuilder sb,
        string? context,
        string id,
        string? pluralId,
        string translation,
        IReadOnlyList<string> pluralTranslations)
    {
        if (context is not null)
        {
            sb.Append("msgctxt ");
            AppendQuoted(sb, context);
            sb.AppendLine();
        }

        sb.Append("msgid ");
        AppendQuoted(sb, id);
        sb.AppendLine();

        if (pluralId is not null)
        {
            sb.Append("msgid_plural ");
            AppendQuoted(sb, pluralId);
            sb.AppendLine();
            for (var idx = 0; idx < pluralTranslations.Count; idx++)
            {
                sb.Append("msgstr[").Append(idx.ToString(CultureInfo.InvariantCulture)).Append("] ");
                AppendQuoted(sb, pluralTranslations[idx]);
                sb.AppendLine();
            }
        }
        else
        {
            sb.Append("msgstr ");
            AppendQuoted(sb, translation);
            sb.AppendLine();
        }
    }

    private static void AppendQuoted(StringBuilder sb, string value)
    {
        if (!value.Contains('\n'))
        {
            sb.Append('"');
            AppendEscaped(sb, value);
            sb.Append('"');
            return;
        }

        sb.AppendLine("\"\"");
        var start = 0;
        while (start <= value.Length)
        {
            var nl = value.IndexOf('\n', start);
            if (nl < 0)
            {
                var tail = value.Substring(start);
                if (tail.Length > 0)
                {
                    sb.Append('"');
                    AppendEscaped(sb, tail);
                    sb.Append('"');
                }
                break;
            }

            var segment = value.Substring(start, nl - start + 1);
            sb.Append('"');
            AppendEscaped(sb, segment);
            sb.Append('"');
            start = nl + 1;
            if (start < value.Length)
                sb.AppendLine();
            else
                break;
        }
    }

    private static void AppendEscaped(StringBuilder sb, string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
    }

    private static bool HasCharsetHeader(string header) =>
        ExtractHeaderLine(header, "Content-Type") is { } ct &&
        ct.IndexOf("charset=", StringComparison.OrdinalIgnoreCase) >= 0;

    private static bool HasPluralFormsHeader(string header) =>
        ExtractHeaderLine(header, "Plural-Forms") is not null;

    private static string EnsureUtf8Header(string header)
    {
        if (!header.EndsWith("\n", StringComparison.Ordinal))
            header += "\n";
        return header + "Content-Type: text/plain; charset=UTF-8\n";
    }

    private static string? ExtractHeaderLine(string header, string name)
    {
        var prefix = name + ":";
        var lines = header.Split('\n');
        foreach (var raw in lines)
        {
            var trimmed = raw.TrimEnd('\r').Trim();
            if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return trimmed;
        }
        return null;
    }

    private static bool TryParsePlaceholderIndex(string inside, out int index)
    {
        index = 0;
        if (inside.Length == 0)
            return false;

        var end = 0;
        while (end < inside.Length && char.IsDigit(inside[end]))
            end++;

        if (end == 0)
            return false;

        if (end < inside.Length && inside[end] != ',' && inside[end] != ':')
            return false;

        return int.TryParse(inside.Substring(0, end), NumberStyles.None, CultureInfo.InvariantCulture, out index) && index >= 0;
    }

    private static List<string> SplitLines(string content)
    {
        var result = new List<string>();
        var start = 0;
        for (var i = 0; i < content.Length; i++)
        {
            if (content[i] == '\n')
            {
                var len = i > start && content[i - 1] == '\r' ? i - start - 1 : i - start;
                result.Add(content.Substring(start, len));
                start = i + 1;
            }
        }
        if (start <= content.Length)
        {
            var len = content.Length - start;
            if (len > 0 && content[content.Length - 1] == '\r')
                len--;
            result.Add(content.Substring(start, len));
        }
        return result;
    }

    private static bool TryReadDirective(
        List<string> lines,
        ref int index,
        string keyword,
        List<PoParseError> errors,
        out string value)
    {
        value = "";
        var trimmed = lines[index].Trim();
        if (!StartsWithKeyword(trimmed, keyword))
            return false;

        var remainder = trimmed.Substring(keyword.Length).Trim();
        value = ReadStringChain(lines, ref index, remainder, errors);
        return true;
    }

    private static bool TryReadPluralStrDirective(
        List<string> lines,
        ref int index,
        List<PoParseError> errors,
        out int pluralIndex,
        out string value)
    {
        pluralIndex = 0;
        value = "";
        var trimmed = lines[index].Trim();
        if (!trimmed.StartsWith("msgstr[", StringComparison.Ordinal))
            return false;

        var closeBracket = trimmed.IndexOf(']', 7);
        if (closeBracket < 0)
        {
            errors.Add(new PoParseError(index + 1, "Malformed 'msgstr[...]' directive."));
            index++;
            return true;
        }

        var numText = trimmed.Substring(7, closeBracket - 7).Trim();
        if (!int.TryParse(numText, NumberStyles.None, CultureInfo.InvariantCulture, out pluralIndex) || pluralIndex < 0)
        {
            errors.Add(new PoParseError(index + 1, $"Invalid plural index '{numText}'."));
            index++;
            return true;
        }

        var remainder = trimmed.Substring(closeBracket + 1).Trim();
        value = ReadStringChain(lines, ref index, remainder, errors);
        return true;
    }

    private static bool StartsWithKeyword(string trimmed, string keyword)
    {
        if (!trimmed.StartsWith(keyword, StringComparison.Ordinal))
            return false;
        if (trimmed.Length == keyword.Length)
            return true;
        var next = trimmed[keyword.Length];
        return char.IsWhiteSpace(next) || next == '"';
    }

    private static string ReadStringChain(
        List<string> lines,
        ref int index,
        string firstRemainder,
        List<PoParseError> errors)
    {
        var sb = new StringBuilder();
        var lineNumber = index + 1;
        if (!TryParseQuotedSegment(firstRemainder, lineNumber, errors, out var firstPart))
        {
            index++;
            return "";
        }
        sb.Append(firstPart);
        index++;

        while (index < lines.Count)
        {
            var nextTrimmed = lines[index].Trim();
            if (nextTrimmed.Length == 0 || nextTrimmed[0] != '"')
                break;
            if (!TryParseQuotedSegment(nextTrimmed, index + 1, errors, out var part))
                break;
            sb.Append(part);
            index++;
        }

        return sb.ToString();
    }

    private static bool TryParseQuotedSegment(
        string text,
        int lineNumber,
        List<PoParseError> errors,
        out string result)
    {
        result = "";
        if (text.Length < 2 || text[0] != '"')
        {
            errors.Add(new PoParseError(lineNumber, $"Expected quoted string literal, found '{text}'."));
            return false;
        }

        var sb = new StringBuilder(text.Length);
        var i = 1;
        var closed = false;
        while (i < text.Length)
        {
            var c = text[i];
            if (c == '"')
            {
                closed = true;
                i++;
                break;
            }

            if (c == '\\')
            {
                i++;
                if (i >= text.Length)
                {
                    errors.Add(new PoParseError(lineNumber, "Unterminated escape sequence in PO string."));
                    return false;
                }
                var esc = text[i];
                switch (esc)
                {
                    case '"': sb.Append('"'); i++; break;
                    case '\\': sb.Append('\\'); i++; break;
                    case 'n': sb.Append('\n'); i++; break;
                    case 'r': sb.Append('\r'); i++; break;
                    case 't': sb.Append('\t'); i++; break;
                    case 'a': sb.Append('\a'); i++; break;
                    case 'b': sb.Append('\b'); i++; break;
                    case 'f': sb.Append('\f'); i++; break;
                    case 'v': sb.Append('\v'); i++; break;
                    case 'x':
                        i++;
                        var hexStart = i;
                        while (i < text.Length && IsHexDigit(text[i]) && i - hexStart < 2)
                            i++;
                        if (i == hexStart)
                        {
                            errors.Add(new PoParseError(lineNumber, "Invalid '\\x' escape in PO string."));
                            return false;
                        }
                        sb.Append((char)Convert.ToInt32(text.Substring(hexStart, i - hexStart), 16));
                        break;
                    default:
                        if (esc >= '0' && esc <= '7')
                        {
                            var octStart = i;
                            while (i < text.Length && text[i] >= '0' && text[i] <= '7' && i - octStart < 3)
                                i++;
                            sb.Append((char)Convert.ToInt32(text.Substring(octStart, i - octStart), 8));
                        }
                        else
                        {
                            sb.Append(esc);
                            i++;
                        }
                        break;
                }
            }
            else
            {
                sb.Append(c);
                i++;
            }
        }

        if (!closed)
        {
            errors.Add(new PoParseError(lineNumber, "Unterminated PO string literal."));
            return false;
        }

        if (i < text.Length && text.Substring(i).Trim().Length > 0)
        {
            errors.Add(new PoParseError(lineNumber, $"Unexpected trailing characters after PO string: '{text.Substring(i).Trim()}'."));
            return false;
        }

        result = sb.ToString();
        return true;
    }

    private static bool IsHexDigit(char c) =>
        (c >= '0' && c <= '9') ||
        (c >= 'a' && c <= 'f') ||
        (c >= 'A' && c <= 'F');

    private sealed class PluralExpressionParser
    {
        private readonly string expr;
        private readonly long n;
        private int pos;

        public PluralExpressionParser(string expr, long n)
        {
            this.expr = expr;
            this.n = n;
        }

        public bool TryEvaluate(out long result)
        {
            result = 0;
            try
            {
                result = ParseTernary();
                SkipWhitespace();
                return pos == expr.Length;
            }
            catch
            {
                return false;
            }
        }

        private long ParseTernary()
        {
            var cond = ParseOr();
            SkipWhitespace();
            if (Match('?'))
            {
                var whenTrue = ParseTernary();
                Expect(':');
                var whenFalse = ParseTernary();
                return cond != 0 ? whenTrue : whenFalse;
            }
            return cond;
        }

        private long ParseOr()
        {
            var left = ParseAnd();
            while (MatchStr("||"))
            {
                var right = ParseAnd();
                left = (left != 0 || right != 0) ? 1 : 0;
            }
            return left;
        }

        private long ParseAnd()
        {
            var left = ParseEquality();
            while (MatchStr("&&"))
            {
                var right = ParseEquality();
                left = (left != 0 && right != 0) ? 1 : 0;
            }
            return left;
        }

        private long ParseEquality()
        {
            var left = ParseRelational();
            while (true)
            {
                if (MatchStr("=="))
                    left = left == ParseRelational() ? 1 : 0;
                else if (MatchStr("!="))
                    left = left != ParseRelational() ? 1 : 0;
                else
                    return left;
            }
        }

        private long ParseRelational()
        {
            var left = ParseAdditive();
            while (true)
            {
                if (MatchStr("<="))
                    left = left <= ParseAdditive() ? 1 : 0;
                else if (MatchStr(">="))
                    left = left >= ParseAdditive() ? 1 : 0;
                else if (Match('<'))
                    left = left < ParseAdditive() ? 1 : 0;
                else if (Match('>'))
                    left = left > ParseAdditive() ? 1 : 0;
                else
                    return left;
            }
        }

        private long ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (true)
            {
                if (Match('+'))
                    left += ParseMultiplicative();
                else if (Match('-'))
                    left -= ParseMultiplicative();
                else
                    return left;
            }
        }

        private long ParseMultiplicative()
        {
            var left = ParseUnary();
            while (true)
            {
                if (Match('*'))
                    left *= ParseUnary();
                else if (Match('/'))
                {
                    var right = ParseUnary();
                    left = right == 0 ? 0 : left / right;
                }
                else if (Match('%'))
                {
                    var right = ParseUnary();
                    left = right == 0 ? 0 : left % right;
                }
                else
                    return left;
            }
        }

        private long ParseUnary()
        {
            SkipWhitespace();
            if (Match('!'))
                return ParseUnary() == 0 ? 1 : 0;
            return ParsePrimary();
        }

        private long ParsePrimary()
        {
            SkipWhitespace();
            if (Match('('))
            {
                var inner = ParseTernary();
                Expect(')');
                return inner;
            }
            if (pos < expr.Length && expr[pos] == 'n' &&
                (pos + 1 >= expr.Length || !char.IsLetterOrDigit(expr[pos + 1])))
            {
                pos++;
                return n;
            }
            var start = pos;
            while (pos < expr.Length && char.IsDigit(expr[pos]))
                pos++;
            if (pos > start)
                return long.Parse(expr.Substring(start, pos - start), NumberStyles.None, CultureInfo.InvariantCulture);
            throw new InvalidOperationException("Invalid token in plural expression.");
        }

        private void SkipWhitespace()
        {
            while (pos < expr.Length && char.IsWhiteSpace(expr[pos]))
                pos++;
        }

        private bool Match(char ch)
        {
            SkipWhitespace();
            if (pos < expr.Length && expr[pos] == ch)
            {
                pos++;
                return true;
            }
            return false;
        }

        private bool MatchStr(string s)
        {
            SkipWhitespace();
            if (pos + s.Length <= expr.Length && string.CompareOrdinal(expr, pos, s, 0, s.Length) == 0)
            {
                pos += s.Length;
                return true;
            }
            return false;
        }

        private void Expect(char ch)
        {
            if (!Match(ch))
                throw new InvalidOperationException($"Expected '{ch}'.");
        }
    }
}
