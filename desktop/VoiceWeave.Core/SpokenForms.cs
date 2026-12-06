using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace VoiceWeave.Core;

/// <summary>
/// The text fixes that need no language model: spoken numbers, amounts, times, e-mail addresses, web addresses and file
/// names written the way they are typed, and a question mark on clear questions. They take a few milliseconds, so the model
/// is left for what only it can do (dropping "you know", resolving "no wait" corrections).
/// </summary>
public static class SpokenForms
{
    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    public static string Apply(string text)
    {
        if (text.Length == 0) return text;
        text = Addresses(text);
        text = ClockTimes(text);
        text = Numbers(text);
        text = Figures(text);
        text = Questions(text);
        return text;
    }

    // ---- e-mail addresses, web addresses, file names -------------------------------------------------------------

    private const string Tld = "com|org|net|io|in|edu|gov|co|dev|app|ai|me|us|uk|info|biz|tech|xyz";
    private const string Ext = "py|js|ts|tsx|jsx|json|txt|md|cs|html|css|pdf|docx|xlsx|csv|yaml|yml|xml|sql|sh|zip|png|jpg|exe|log";
    private const string Word = @"[A-Za-z0-9_-]+";

    private static readonly Regex Email = new(
        $@"(?<![\p{{L}}\p{{N}}.@])({Word}(?:\s+(?:dot|underscore|dash)\s+{Word})*)\s+at\s+((?:{Word}\s+dot\s+)+(?:{Tld}))(?![\p{{L}}\p{{N}}])", Opts);
    private static readonly Regex Domain = new(
        $@"(?<![\p{{L}}\p{{N}}.@/])((?:{Word}\s+dot\s+)+(?:{Tld}))(?![\p{{L}}\p{{N}}])((?:\s+slash\s+[A-Za-z0-9._-]+)*)", Opts);
    private static readonly Regex FileName = new(
        $@"(?<![\p{{L}}\p{{N}}])({Word})\s+dot\s+({Ext})(?![\p{{L}}\p{{N}}])", Opts);

    private static string Join(string spoken) =>
        Regex.Replace(spoken, @"\s+(dot|underscore|dash|slash)\s+", m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "dot" => ".", "underscore" => "_", "dash" => "-", _ => "/",
        }, RegexOptions.IgnoreCase);

    private static string Addresses(string text)
    {
        text = Email.Replace(text, m => (Join(m.Groups[1].Value) + "@" + Join(m.Groups[2].Value)).ToLowerInvariant());
        text = Domain.Replace(text, m => (Join(m.Groups[1].Value) + Join(m.Groups[2].Value)).ToLowerInvariant());
        return FileName.Replace(text, m => m.Groups[1].Value + "." + m.Groups[2].Value.ToLowerInvariant());
    }

    // ---- times -----------------------------------------------------------------------------------------------------

    private const string HourWords = "one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve";
    private static readonly Regex HourMinute = new(
        $@"(?<![\p{{L}}\p{{N}}])({HourWords})\s+(fifteen|thirty|forty[\s-]five)(?=\s+[ap]\.?\s?m\b)", Opts);

    private static string ClockTimes(string text)
    {
        text = HourMinute.Replace(text, m =>
        {
            var minutes = m.Groups[2].Value.ToLowerInvariant() switch { "fifteen" => "15", "thirty" => "30", _ => "45" };
            return Digits(m.Groups[1].Value) + ":" + minutes;
        });
        return text;
    }

    private static string Digits(string word) => ParseNumber(new[] { word.ToLowerInvariant() })?.ToString(CultureInfo.InvariantCulture) ?? word;

    // ---- number words ----------------------------------------------------------------------------------------------

    private const string NumWord =
        "zero|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|thirteen|fourteen|fifteen|sixteen|seventeen|eighteen|nineteen|" +
        "twenty|thirty|forty|fifty|sixty|seventy|eighty|ninety|hundred|thousand|million|billion";

    private static readonly Regex NumberRun = new(
        $@"(?<![\p{{L}}\p{{N}}])(?:{NumWord})(?:(?:\s+and\s+|[\s-]+)(?:{NumWord}))*(?![\p{{L}}\p{{N}}])", Opts);

    // What may follow a small number for it to be worth writing in digits ("three pm", "five minutes").
    private static readonly Regex UnitAfter = new(
        @"^\s*(?:[ap]\.?\s?m\b|o'?clock\b|dollars?\b|bucks\b|euros?\b|pounds?\b|rupees\b|cents?\b|percent\b|minutes?\b|mins?\b|hours?\b|hrs?\b|seconds?\b|days?\b|weeks?\b|months?\b|years?\b|k\b|km\b|kg\b|gb\b|mb\b|times\b|x\b)", Opts);

    private static string Numbers(string text) => NumberRun.Replace(text, m =>
    {
        var words = Regex.Split(m.Value.ToLowerInvariant(), @"[\s-]+").ToArray();
        if (ParseNumber(words) is not { } n) return m.Value;
        var after = text[(m.Index + m.Length)..];
        if (n < 10 && !UnitAfter.IsMatch(after)) return m.Value; // a lone "one" or "two" is usually just a word
        return Format(n);
    });

    private static string Format(long n) => n >= 1000 ? n.ToString("N0", CultureInfo.InvariantCulture) : n.ToString(CultureInfo.InvariantCulture);

    private static readonly Dictionary<string, int> Small = new()
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7, ["eight"] = 8,
        ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14, ["fifteen"] = 15,
        ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20, ["thirty"] = 30, ["forty"] = 40,
        ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,
    };

    private static readonly Dictionary<string, long> Scales = new() { ["thousand"] = 1_000, ["million"] = 1_000_000, ["billion"] = 1_000_000_000 };

    /// <summary>
    /// One well-formed number ("two thousand five hundred and ten"), or null when the words are really several numbers
    /// ("twenty twenty five", "one two three") or start with a bare scale ("a hundred"), which are left as spoken.
    /// </summary>
    internal static long? ParseNumber(IReadOnlyList<string> words)
    {
        long total = 0, current = 0, lastScale = long.MaxValue;
        for (var i = 0; i < words.Count; i++)
        {
            var w = words[i];
            if (w == "and")
            {
                // only "hundred and five" / "thousand and five"
                if (i == 0 || i == words.Count - 1 || !(words[i - 1] == "hundred" || Scales.ContainsKey(words[i - 1]))) return null;
                continue;
            }
            if (Small.TryGetValue(w, out var v))
            {
                var tail = current % 100;
                if (v == 0) { if (words.Count != 1) return null; }
                else if (v < 10) { if (tail != 0 && tail < 20 || tail % 10 != 0) return null; }
                else if (v < 20) { if (tail != 0) return null; }
                else if (tail != 0) return null;
                current += v;
            }
            else if (w == "hundred")
            {
                if (current < 1 || current > 9) return null;
                current *= 100;
            }
            else if (Scales.TryGetValue(w, out var scale))
            {
                if (current == 0 || scale >= lastScale) return null;
                total += current * scale;
                current = 0;
                lastScale = scale;
            }
            else return null;
        }
        return total + current;
    }

    // ---- amounts and percentages written with digits ---------------------------------------------------------------

    private static readonly Regex Amount = new(@"(?<![\p{L}\p{N}$€£])(\d[\d,]*(?:\.\d+)?)\s+(dollars?|bucks|euros?|pounds?)(?![\p{L}\p{N}])", Opts);
    private static readonly Regex Percent = new(@"(?<![\p{L}\p{N}])(\d[\d,]*(?:\.\d+)?)\s+(?:percent|per cent)(?![\p{L}\p{N}])", Opts);
    private static readonly Regex Meridiem = new(@"(?<=\d)\s*([ap])\.?\s?m\b(\.?)", Opts);

    private static readonly Regex GluedSymbol = new(@"(?<=[\p{L}])(?=[$€£]\d)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static string Figures(string text)
    {
        text = GluedSymbol.Replace(text, " "); // the recogniser sometimes writes "for$2500"
        text = Amount.Replace(text, m =>
        {
            var unit = m.Groups[2].Value.ToLowerInvariant();
            var symbol = unit.StartsWith("euro") ? "€" : unit.StartsWith("pound") ? "£" : "$";
            return symbol + m.Groups[1].Value;
        });
        text = Percent.Replace(text, "$1%");
        return Meridiem.Replace(text, m =>
        {
            var mark = char.ToUpperInvariant(m.Groups[1].Value[0]) + "M";
            // "3 P. M. Send it": the dot after M also ended the sentence, so keep one when a new sentence follows.
            var rest = text[(m.Index + m.Length)..].TrimStart();
            var stop = m.Groups[2].Length > 0 && (rest.Length == 0 || char.IsUpper(rest[0])) ? "." : "";
            return " " + mark + stop;
        });
    }

    // ---- questions -------------------------------------------------------------------------------------------------

    private static readonly Regex Question = new(
        @"^[""'(]*(?:(?:can|could|would|will|should|is|are|was|were|have|has|had|do|does|did|am|may|might|shall)\s+(?:you|i|we|they|he|she|it|there|this|that|anyone|everyone|someone|somebody|anybody)\b" +
        @"|(?:what|when|where|why|how|who|which)\s+(?:is|are|was|were|do|does|did|can|could|would|will|should|has|have|had)\b" +
        @"|how\s+(?:long|many|much|often|far)\b)", Opts);

    private static readonly Regex SentenceBreak = new(@"(?<=[.?!…])\s+(?=\S)", RegexOptions.CultureInvariant);

    /// <summary>Ends a clear question with a question mark. Only the unmistakable shapes ("can you ...", "how long ...") are touched.</summary>
    private static string Questions(string text)
    {
        var sentences = SentenceBreak.Split(text);
        var sb = new StringBuilder();
        foreach (var raw in sentences)
        {
            var s = raw.Trim();
            if (s.Length == 0) continue;
            if (Question.IsMatch(s) && s[^1] != '?')
            {
                s = s[^1] is '.' or '!' or '…' ? s[..^1] + "?" : s + "?";
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(s);
        }
        return sb.ToString();
    }
}
