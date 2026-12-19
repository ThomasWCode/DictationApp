namespace DictationApp.Core.Settings;

/// <summary>One literal pair per line. A more specific rule can override a single source phrase.</summary>
public static class CorrectionPairs
{
    public static string Merge(string? existing, string? overrides)
    {
        var pairs = Parse(existing);
        foreach (var (source, replacement) in Parse(overrides))
        {
            pairs[source] = replacement;
        }

        return Format(pairs);
    }

    /// <summary>Preserve corrections saved by the separate correction window while Settings was open.</summary>
    public static string ApplyEdits(string baseline, string edited, string latest)
    {
        var before = Parse(baseline);
        var after = Parse(edited);
        var pairs = Parse(latest);
        foreach (var source in before.Keys)
        {
            if (!after.ContainsKey(source))
            {
                pairs.Remove(source);
            }
        }

        foreach (var (source, replacement) in after)
        {
            if (!before.TryGetValue(source, out var original) || original != replacement)
            {
                pairs[source] = replacement;
            }
        }

        return Format(pairs);
    }

    public static bool IsValid(string? text) => Lines(text).All(line => Split(line) is not null);

    private static string[] Lines(string? text) =>
        (text ?? string.Empty).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static string[]? Split(string line) =>
        line.Split("=>", 2, StringSplitOptions.TrimEntries) is [{ Length: > 0 }, { Length: > 0 }] pair ? pair : null;

    private static Dictionary<string, string> Parse(string? text)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in Lines(text))
        {
            if (Split(line) is { } pair)
            {
                pairs[pair[0].Replace('’', '\'').Replace('‘', '\'')] = pair[1];
            }
        }

        return pairs;
    }

    private static string Format(Dictionary<string, string> pairs) =>
        string.Join("\n", pairs.Select(pair => $"{pair.Key} => {pair.Value}"));
}
