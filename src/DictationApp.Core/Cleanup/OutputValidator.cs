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

    /// <summary>Shortened (Tab while holding the chord), a long rambling dictation may legitimately come back much shorter.</summary>
    public const double MinLengthRatioConcise = 0.15;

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

    public static ValidationResult Validate(string rawInput, string? modelOutput, bool concise = false, bool abbreviations = false)
    {
        if (modelOutput is null)
        {
            return new ValidationResult(false, string.Empty, "empty");
        }

        var text = ListFormatter.JoinBulletQuantities(Strip(modelOutput));
        if (text.Length == 0)
        {
            return new ValidationResult(false, text, "empty");
        }

        // Curly apostrophes count as straight ones ("I’m sorry" got through once), and an opening the speaker began
        // with themselves ("Sorry I'm late", "I can't make it" written out as "I cannot") is theirs, not the model's.
        var output = Words(text);
        var spoken = Words(rawInput);
        foreach (var prefix in BannedPrefixes)
        {
            var phrase = Words(prefix);
            if (StartsWith(output, phrase) && !SpeakerOpensWith(spoken, phrase))
            {
                return new ValidationResult(false, text, "banned-prefix:" + prefix);
            }
        }

        // Compare equivalent spellings for word overlap and list items. Keep the actual reply intact.
        var source = BritishSpelling.ForComparison(SpokenCommandNormaliser.Normalise(rawInput));
        var answer = BritishSpelling.ForComparison(text);
        if (concise || abbreviations)
        {
            source = ExpandShortenings(source);
            answer = ExpandShortenings(answer);
        }

        var before = DetailGuard.Canonical(source);
        var after = DetailGuard.Canonical(answer);
        var inputLen = Math.Max(1, before.Length);
        var ratio = (double)after.Length / inputLen;
        if (inputLen >= 20 && ratio > MaxLengthRatio)
        {
            return new ValidationResult(false, text, $"too-long:{ratio:0.00}");
        }

        if (inputLen >= 20 && ratio < (concise ? MinLengthRatioConcise : MinLengthRatio))
        {
            return new ValidationResult(false, text, $"too-short:{ratio:0.00}");
        }

        // Shortened, the speaker's "oh my god" may come back as "omg": both sides are compared written out, so a
        // transcript that already says "omg" or names Eve still matches itself.
        var overlapOf = WordOverlap(before, after);
        if (overlapOf is { } overlap && overlap < MinWordOverlap)
        {
            return new ValidationResult(false, text, $"not-the-transcript:{overlap:0.00}");
        }

        var issue = DetailGuard.Check(source, answer);
        return new ValidationResult(issue is null, text, issue);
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

    /// <summary>Words that may come before what the speaker meant to start with ("um, sorry I'm late").</summary>
    private static readonly HashSet<string> OpeningFillers = new(StringComparer.Ordinal) { "um", "umm", "uh", "er", "erm", "ah", "oh", "so", "well", "like", "okay", "ok" };

    /// <summary>Contractions written out, so "can't" and "cannot" (Formal tone's rewrite) are the same words.</summary>
    private static readonly (Regex Pattern, string Replacement)[] Contractions =
    [
        (new Regex(@"\bcan'?t\b|\bcannot\b"), "can not"),
        (new Regex(@"\bwon'?t\b"), "will not"),
        (new Regex(@"\bshan'?t\b"), "shall not"),
        (new Regex(@"\b(\w+)n't\b"), "$1 not"),
        (new Regex(@"\bi'?m\b"), "i am"),
        (new Regex(@"\b(\w+)'re\b"), "$1 are"),
        (new Regex(@"\b(\w+)'ve\b"), "$1 have"),
        (new Regex(@"\b(\w+)'ll\b"), "$1 will"),
        (new Regex(@"\b(\w+)'d\b"), "$1 would"),
    ];

    /// <summary>
    /// The abbreviations and clipped words the shorten prompt asks for, and ones the model was seen to use. Not those
    /// that are also words ("sat", "sun", "min"): written out, a faithful answer would look less like the transcript.
    /// </summary>
    private static readonly Dictionary<string, string> Shortenings = new(StringComparer.Ordinal)
    {
        ["omg"] = "oh my god", ["btw"] = "by the way", ["tbh"] = "to be honest", ["idk"] = "i do not know",
        ["imo"] = "in my opinion", ["fyi"] = "for your information", ["ngl"] = "not going to lie", ["tbf"] = "to be fair",
        ["eve"] = "evening", ["tmrw"] = "tomorrow", ["prob"] = "probably", ["mins"] = "minutes", ["tues"] = "tuesday",
        ["weds"] = "wednesday", ["thurs"] = "thursday",
    };

    private static readonly Regex Shortening = new(@"\b(?i:" + string.Join("|", Shortenings.Keys) + @")\b");

    /// <summary><paramref name="text"/> with each shortening written out, for comparing a shortened answer with the transcript.</summary>
    public static string ExpandShortenings(string text) => Shortening.Replace(text, m => Shortenings[m.Value.ToLowerInvariant()]);

    /// <summary>True when the transcript, past its opening fillers (or with them), starts with <paramref name="phrase"/>.</summary>
    private static bool SpeakerOpensWith(List<string> spoken, List<string> phrase) =>
        StartsWith(spoken, phrase) || StartsWith(spoken.SkipWhile(OpeningFillers.Contains).ToList(), phrase);

    private static bool StartsWith(List<string> words, List<string> phrase) =>
        phrase.Count > 0 && words.Count >= phrase.Count && words.Take(phrase.Count).SequenceEqual(phrase, StringComparer.Ordinal);

    private static string Normalise(string s) => s.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'');

    internal static List<string> Words(string s)
    {
        var text = Normalise(s);
        foreach (var (pattern, replacement) in Contractions)
        {
            text = pattern.Replace(text, replacement);
        }

        text = CjkPattern().Replace(text.Replace("'", string.Empty, StringComparison.Ordinal), " $1 ");
        return WordPattern().Matches(text).Select(m => m.Value).ToList();
    }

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

    /// <summary>Chinese and Japanese characters, each counted as a word: those scripts have no spaces between words.</summary>
    [GeneratedRegex(@"([\u3040-\u30FF\u3400-\u4DBF\u4E00-\u9FFF\uF900-\uFAFF])")]
    private static partial Regex CjkPattern();
}
