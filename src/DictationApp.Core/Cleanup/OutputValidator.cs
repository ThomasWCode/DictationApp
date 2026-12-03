using System.Text.RegularExpressions;

namespace DictationApp.Core.Cleanup;

public sealed record ValidationResult(bool IsValid, string Text, string? Reason);

/// <summary>
/// Pure. Guards against the classic small-model failures: wrapping output in quotes or fences, prefacing
/// with "Here is", answering or refusing instead of cleaning, or truncating. Rejected output falls back to raw text.
/// </summary>
public static partial class OutputValidator
{
    public const double MaxLengthRatio = 2.5;
    public const double MinLengthRatio = 0.4;

    /// <summary>
    /// Below this share of the output's words found in the transcript, the output is an answer or a refusal, not a
    /// cleanup. Real cleanups keep at least 80% (328 of them on the phone, Medium); the answers and refusals that were
    /// inserted kept 20-56%.
    /// </summary>
    public const double MinWordOverlap = 0.5;

    /// <summary>Outputs shorter than this many words are not judged by overlap: one changed word swings it too far.</summary>
    public const int MinWordsForOverlap = 4;

    private static readonly string[] BannedPrefixes =
    [
        "here is", "here's", "here are", "sure", "certainly", "of course", "okay, here", "ok, here",
        "the cleaned", "cleaned text:", "cleaned transcript", "output:", "as an ai", "i'm sorry", "i am sorry",
        "sorry", "i can't", "i cannot", "i'm unable", "i am unable", "unfortunately", "i won't",
    ];

    public static ValidationResult Validate(string rawInput, string? modelOutput)
    {
        if (modelOutput is null)
        {
            return new ValidationResult(false, string.Empty, "empty");
        }

        var text = Strip(modelOutput);
        if (text.Length == 0)
        {
            return new ValidationResult(false, text, "empty");
        }

        // Curly apostrophes count as straight ones ("I’m sorry" got through once), and an opening the speaker said
        // themselves ("Sorry I'm late") is theirs, not the model's.
        var lower = Normalise(text);
        var spoken = " " + string.Join(' ', Words(rawInput)) + " ";
        foreach (var prefix in BannedPrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal) && !spoken.Contains(" " + string.Join(' ', Words(prefix)) + " ", StringComparison.Ordinal))
            {
                return new ValidationResult(false, text, "banned-prefix:" + prefix);
            }
        }

        var inputLen = Math.Max(1, rawInput.Trim().Length);
        var ratio = (double)text.Length / inputLen;
        if (inputLen >= 20 && ratio > MaxLengthRatio)
        {
            return new ValidationResult(false, text, $"too-long:{ratio:0.00}");
        }

        if (inputLen >= 20 && ratio < MinLengthRatio)
        {
            return new ValidationResult(false, text, $"too-short:{ratio:0.00}");
        }

        if (WordOverlap(rawInput, text) is { } overlap && overlap < MinWordOverlap)
        {
            return new ValidationResult(false, text, $"not-the-transcript:{overlap:0.00}");
        }

        return new ValidationResult(true, text, null);
    }

    /// <summary>
    /// The share of <paramref name="output"/>'s words that appear in <paramref name="rawInput"/>, or null when the output
    /// is too short to judge. An answer or a refusal is in the model's own words; a cleanup keeps the speaker's.
    /// </summary>
    public static double? WordOverlap(string rawInput, string output)
    {
        var words = Words(output);
        if (words.Count < MinWordsForOverlap)
        {
            return null;
        }

        var spoken = Words(rawInput).ToHashSet(StringComparer.Ordinal);
        return (double)words.Count(spoken.Contains) / words.Count;
    }

    private static string Normalise(string s) => s.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'');

    private static List<string> Words(string s) =>
        WordPattern().Matches(Normalise(s).Replace("'", string.Empty, StringComparison.Ordinal)).Select(m => m.Value).ToList();

    /// <summary>Removes code fences, surrounding quotes and leading labels.</summary>
    public static string Strip(string output)
    {
        var text = output.Trim();
        var fence = CodeFence().Match(text);
        if (fence.Success)
        {
            text = fence.Groups["body"].Value.Trim();
        }

        if (text.Length >= 2 && ((text[0] == '"' && text[^1] == '"') || (text[0] == '“' && text[^1] == '”') || (text[0] == '\'' && text[^1] == '\'')))
        {
            text = text[1..^1].Trim();
        }

        return text.Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    [GeneratedRegex(@"^```[a-zA-Z]*\s*\n(?<body>[\s\S]*?)\n?```\s*$")]
    private static partial Regex CodeFence();

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex WordPattern();
}
