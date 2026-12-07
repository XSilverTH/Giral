using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Giral;

/// <summary>Reads compiled GNU gettext <c>.mo</c> catalogs for source-language fallback lookups.</summary>
internal sealed class MoCatalog
{
    private const uint MagicLittleEndian = 0x950412de;
    private const uint MagicBigEndian = 0xde120495;

    private readonly Dictionary<string, string[]> entries;
    private readonly int nplurals;
    private readonly string? pluralExpression;

    private MoCatalog(Dictionary<string, string[]> entries, int nplurals, string? pluralExpression)
    {
        this.entries = entries;
        this.nplurals = nplurals;
        this.pluralExpression = pluralExpression;
    }

    public string? SampleKey { get; private set; }

    public static MoCatalog? TryLoad(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length < 20)
                return null;

            var magicLe = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4));
            bool bigEndian;
            if (magicLe == MagicLittleEndian)
                bigEndian = false;
            else if (magicLe == MagicBigEndian)
                bigEndian = true;
            else
                return null;

            uint ReadU32(int offset) => bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

            var count = checked((int)ReadU32(8));
            var origTableOffset = checked((int)ReadU32(12));
            var transTableOffset = checked((int)ReadU32(16));
            if (count < 0 ||
                origTableOffset < 0 || origTableOffset + count * 8L > data.Length ||
                transTableOffset < 0 || transTableOffset + count * 8L > data.Length)
                return null;

            var entries = new Dictionary<string, string[]>(count, StringComparer.Ordinal);
            var nplurals = 2;
            string? pluralExpr = null;
            string? sampleKey = null;

            for (var i = 0; i < count; i++)
            {
                var origLen = checked((int)ReadU32(origTableOffset + i * 8));
                var origPos = checked((int)ReadU32(origTableOffset + i * 8 + 4));
                var transLen = checked((int)ReadU32(transTableOffset + i * 8));
                var transPos = checked((int)ReadU32(transTableOffset + i * 8 + 4));

                if (origLen < 0 || origPos < 0 || origPos + origLen > data.Length ||
                    transLen < 0 || transPos < 0 || transPos + transLen > data.Length)
                    continue;

                var orig = Encoding.UTF8.GetString(data, origPos, origLen);
                var trans = Encoding.UTF8.GetString(data, transPos, transLen);

                if (orig.Length == 0)
                {
                    ParseHeader(trans, out nplurals, out pluralExpr);
                    continue;
                }

                var nul = orig.IndexOf('\0');
                var lookupKey = nul >= 0 ? orig.Substring(0, nul) : orig;
                var forms = trans.Split('\0');
                entries[lookupKey] = forms;
                sampleKey ??= lookupKey;
            }

            return new MoCatalog(entries, nplurals, pluralExpr) { SampleKey = sampleKey };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OverflowException)
        {
            return null;
        }
    }

    public bool TryGetSingular(string lookupKey, out string value)
    {
        if (entries.TryGetValue(lookupKey, out var forms) && forms.Length > 0 && forms[0].Length > 0)
        {
            value = forms[0];
            return true;
        }
        value = "";
        return false;
    }

    public bool TryGetPlural(string lookupSingular, long count, out string value)
    {
        if (entries.TryGetValue(lookupSingular, out var forms) && forms.Length > 0)
        {
            var idx = SelectPluralIndex(count);
            if ((uint)idx >= (uint)forms.Length)
                idx = forms.Length - 1;
            if (forms[idx].Length > 0)
            {
                value = forms[idx];
                return true;
            }
        }
        value = "";
        return false;
    }

    public int SelectPluralIndex(long count) =>
        EvaluatePluralIndex(pluralExpression, nplurals, count);

    internal static int EvaluatePluralIndex(string? pluralExpression, int nplurals, long count)
    {
        if (nplurals <= 1)
            return 0;
        var n = count < 0 ? 0L : count;
        if (string.IsNullOrWhiteSpace(pluralExpression))
            return n == 1 ? 0 : 1;

        var parser = new PluralExpressionParser(pluralExpression, n);
        if (parser.TryEvaluate(out var result))
        {
            var idx = (int)result;
            if (idx < 0) return 0;
            if (idx >= nplurals) return nplurals - 1;
            return idx;
        }
        return n == 1 ? 0 : 1;
    }

    private static void ParseHeader(string header, out int nplurals, out string? pluralExpr)
    {
        nplurals = 2;
        pluralExpr = null;
        foreach (var raw in header.Split('\n'))
        {
            var line = raw.TrimEnd('\r').Trim();
            if (!line.StartsWith("Plural-Forms:", StringComparison.OrdinalIgnoreCase))
                continue;
            foreach (var rawPart in line.Substring("Plural-Forms:".Length).Split(';'))
            {
                var part = rawPart.Trim();
                if (part.StartsWith("nplurals=", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(part.Substring("nplurals=".Length).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1)
                        nplurals = n;
                }
                else if (part.StartsWith("plural=", StringComparison.OrdinalIgnoreCase))
                {
                    pluralExpr = part.Substring("plural=".Length).Trim();
                }
            }
        }
    }

    private sealed class PluralExpressionParser(string expr, long n)
    {
        private int pos;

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
