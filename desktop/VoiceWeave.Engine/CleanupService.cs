using VoiceWeave.Core;

namespace VoiceWeave.Engine;

public enum Tone { Formal, Casual, VeryCasual }

/// <summary>A text-cleanup model: raw dictated text in, tidy text out.</summary>
public interface ICleaner : IDisposable
{
    string Clean(string text, Tone tone);

    /// <param name="vocabulary">Names and terms the person uses, so the model can spell them their way. A cleaner that cannot use them ignores them.</param>
    string Clean(string text, Tone tone, IReadOnlyList<string>? vocabulary) => Clean(text, tone);
}

/// <summary>
/// Runs the cleanup model only when the text needs it, and refuses its output when it looks wrong:
/// empty, runaway, a protected name changed, or the model failed. The fallback is the input with filler noise stripped.
/// </summary>
public sealed class CleanupService(ICleaner cleaner)
{
    /// <summary>Most terms shown to the model, and the most characters they may take: every word costs time, and the model's window is small.</summary>
    public const int MaxVocabularyTerms = 20, MaxVocabularyChars = 240;

    /// <summary>When true the person's most recent terms go into the model's prompt (slower, but the model spells them their way).</summary>
    public Func<bool> UseVocabulary { get; set; } = () => false;

    /// <summary>When false the model is never asked: rules still fix numbers, times, addresses, capitals and full stops.</summary>
    public Func<bool> UseModel { get; set; } = () => true;

    /// <summary>The newest terms that fit: no commas or colons (they would break the list), no duplicates, within the limits.</summary>
    public static IReadOnlyList<string> PickVocabulary(IReadOnlyList<string> terms)
    {
        var picked = new List<string>();
        var chars = 0;
        for (var i = terms.Count - 1; i >= 0 && picked.Count < MaxVocabularyTerms; i--)
        {
            var term = terms[i].Trim();
            if (term.Length == 0 || term.IndexOfAny(new[] { ',', ':', '\n', '\r' }) >= 0) continue;
            if (picked.Contains(term, StringComparer.OrdinalIgnoreCase)) continue;
            if (chars + term.Length + 2 > MaxVocabularyChars) break;
            picked.Add(term);
            chars += term.Length + 2;
        }
        picked.Reverse(); // oldest first, as in the dictionary
        return picked;
    }

    /// <summary>The longest stretch handed to the model in one go (it was trained on sentences, and its window is small).</summary>
    public const int MaxPieceChars = 260;

    private static readonly System.Text.RegularExpressions.Regex SentenceBreak = new(@"(?<=[.?!…])\s+(?=\S)", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Cleans text of any length. Numbers, amounts, times, addresses and clear questions are written by <see cref="SpokenForms"/>;
    /// then each sentence goes to the model only if it still holds a filler or a correction, one sentence at a time, so a long
    /// dictation can neither overflow the model nor have its tail cut off. A sentence the model fails on stays as recognised.
    /// </summary>
    public string Run(string text, Tone tone, IReadOnlyList<string> protectedTerms)
    {
        var input = CleanupGate.StripNoise(CleanupGate.CollapseRepeats(text));
        if (input.Length == 0) return input;
        input = SpokenForms.Apply(input);

        var vocabulary = UseVocabulary() ? PickVocabulary(protectedTerms) : null;
        var parts = new List<string>();
        foreach (var sentence in SentenceBreak.Split(input))
        {
            var s = sentence.Trim();
            if (s.Length == 0) continue;
            parts.Add(CleanSentence(s, tone, protectedTerms, vocabulary is { Count: > 0 } ? vocabulary : null));
        }
        return string.Join(' ', parts);
    }

    private string CleanSentence(string sentence, Tone tone, IReadOnlyList<string> protectedTerms, IReadOnlyList<string>? vocabulary)
    {
        if (!UseModel() || !CleanupGate.NeedsModel(sentence)) return CleanupGate.Tidy(sentence, protectedTerms);
        var pieces = SplitLong(sentence);
        var cleaned = new List<string>(pieces.Count);
        for (var i = 0; i < pieces.Count; i++)
            cleaned.Add(CleanPiece(pieces[i], tone, protectedTerms, vocabulary, startsSentence: i == 0, endsSentence: i == pieces.Count - 1));
        return string.Join(' ', cleaned);
    }

    /// <summary>One sentence, or its parts when it is too long for the model: cut after commas, else at a word.</summary>
    internal static IReadOnlyList<string> SplitLong(string sentence)
    {
        var pieces = new List<string>();
        var rest = sentence;
        while (rest.Length > MaxPieceChars)
        {
            var cut = rest.LastIndexOf(", ", MaxPieceChars - 1, StringComparison.Ordinal);
            if (cut < MaxPieceChars / 3) cut = rest.LastIndexOf(' ', MaxPieceChars - 1);
            else cut += 1; // keep the comma with the first part
            if (cut <= 0) cut = MaxPieceChars;
            pieces.Add(rest[..cut].Trim());
            rest = rest[cut..].Trim();
        }
        if (rest.Length > 0) pieces.Add(rest);
        return pieces;
    }

    private string CleanPiece(string piece, Tone tone, IReadOnlyList<string> protectedTerms, IReadOnlyList<string>? vocabulary,
        bool startsSentence, bool endsSentence)
    {
        var fallback = Stitch(piece, piece, startsSentence, endsSentence, protectedTerms);
        string output;
        try { output = cleaner.Clean(piece, tone, vocabulary).Trim(); }
        catch (Exception e) when (e is InvalidOperationException or IOException or ObjectDisposedException or NotSupportedException)
        {
            return fallback;
        }

        if (output.Length == 0) return fallback;
        if (output.Length > piece.Length * 2 + 20) return fallback; // model rambled or followed an instruction in the text
        if (LooksTruncated(piece, output)) return fallback; // the answer stops long before the text does
        if (vocabulary is { Count: > 0 } && LeaksPrompt(piece, output)) return fallback; // it repeated the word list instead of the sentence
        if (!CleanupGate.ProtectedTermsIntact(piece, output, protectedTerms)) return fallback;
        return Stitch(piece, output, startsSentence, endsSentence, protectedTerms);
    }

    // A correction ("send it to john no wait to maria") really does shorten the text; nothing else should lose half of it.
    private static bool LooksTruncated(string input, string output)
    {
        var inWords = input.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        if (inWords < 8 || CleanupGate.HasCorrection(input)) return false;
        var outWords = output.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
        return outWords * 2 < inWords;
    }

    /// <summary>Makes a piece fit its place: a capital and a full stop at the sentence's ends, neither in the middle of one.</summary>
    private static string Stitch(string input, string text, bool startsSentence, bool endsSentence, IReadOnlyList<string> protectedTerms)
    {
        text = text.Trim();
        if (text.Length == 0) return text;
        if (startsSentence && endsSentence) return CleanupGate.Tidy(text, protectedTerms);
        if (startsSentence) text = CleanupGate.Capitalize(text, protectedTerms);
        else if (char.IsUpper(text[0]) && input.Length > 0 && char.IsLower(input[0]) && !StartsWithName(text, protectedTerms))
            text = char.ToLowerInvariant(text[0]) + text[1..];
        if (endsSentence) { if (char.IsLetterOrDigit(text[^1])) text += "."; }
        else if (text[^1] == '.') text = text[..^1];
        return text;
    }

    private static bool StartsWithName(string text, IReadOnlyList<string> protectedTerms)
    {
        var end = 0;
        while (end < text.Length && char.IsLetterOrDigit(text[end])) end++;
        var word = text[..end];
        return word == "I" || word.Skip(1).Any(char.IsUpper) || protectedTerms.Any(t => string.Equals(t, word, StringComparison.OrdinalIgnoreCase));
    }

    // The prompt's own labels must never come back in the answer unless the person actually said them.
    private static bool LeaksPrompt(string input, string output) =>
        (output.Contains("terms:", StringComparison.OrdinalIgnoreCase) && !input.Contains("terms:", StringComparison.OrdinalIgnoreCase)) ||
        (output.Contains("tone:", StringComparison.OrdinalIgnoreCase) && !input.Contains("tone:", StringComparison.OrdinalIgnoreCase));
}
