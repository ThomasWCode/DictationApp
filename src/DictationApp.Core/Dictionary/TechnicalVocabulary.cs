using System.Text.RegularExpressions;

namespace DictationApp.Core.Dictionary;

/// <summary>Context changes the order of saved terms. No text from the context becomes a term.</summary>
internal static class TechnicalVocabulary
{
    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private const string Start = @"(?<![\p{L}\p{N}_/.@:#=+\x5c-])";
    private const string End = @"(?![\p{L}\p{N}_/@=+\x5c(-]|[.:][\p{L}\p{N}_])";
    private static readonly Regex FileName = new(@"^[\p{L}\p{N}_-]+(?:\.[\p{L}\p{N}_-]+)*\.[a-zA-Z][a-zA-Z0-9]*$");
    private static readonly Regex Boundary = new(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])|[-_]+");
    private static readonly Regex Dot = new(@"[ \t]+dot[ \t]+", IgnoreCase);
    private static readonly Regex Separator = new(@"[^\p{L}\p{N}]+");
    private static readonly Regex CodeContext = new(@"\b(?:code|vscode|cursor|studio|terminal|powershell|pwsh|termux|github|gitlab|pnpm|gradle|filename)\b", IgnoreCase);
    private static readonly Regex BuiltIn = new(Start + @"(?:(?:p[ .-]*n[ .-]*p[ .-]*m|pmpn)[ \t-]*(build|dev)|(?:whisper|wispr)[ \t-]*flow)" + End, IgnoreCase);

    private static string Words(string text) =>
        " " + Separator.Replace(Boundary.Replace(Dot.Replace(text, "."), " "), " ").Trim() + " ";

    internal static Func<string, int> Ranker(string? context)
    {
        if (string.IsNullOrWhiteSpace(context))
        {
            return _ => 0;
        }

        var words = Words(context);
        var technical = CodeContext.IsMatch(words);
        return term => words.Contains(Words(term), StringComparison.OrdinalIgnoreCase) ? 2
            : technical && FileName.IsMatch(term) ? 1 : 0;
    }

    // Preserve the dot count and extension. A spoken alias that fits two saved names stays as dictated.
    private static string FileKey(string text) => Regex.Replace(Dot.Replace(text, "."), @"[ \t_-]+", "");

    private static string FilePattern(string file)
    {
        var parts = file.Split('.');
        var patterns = parts.Select(part => string.Join(@"[ \t_-]*", Boundary.Split(part).Select(Regex.Escape))).ToArray();
        if (parts[^1].Length is >= 2 and <= 4)
        {
            patterns[^1] = string.Join(@"[ \t]*", parts[^1].ToCharArray());
        }

        return string.Join(@"(?:\.|[ \t]+dot[ \t]+)", patterns);
    }

    // The model sometimes adds backticks around a single reference. Leave the speaker's code untouched.
    internal static string RestoreInline(string literal, string? local, IReadOnlyDictionary<string, string> exact)
    {
        if (local is null || literal[0] != '`' || literal[1] == '`' || local.Contains(literal, StringComparison.Ordinal))
        {
            return literal;
        }

        var reference = Protect(literal[1..^1], exact, value => value);
        return local.Contains(reference, StringComparison.Ordinal) ? $"`{reference}`" : literal;
    }

    internal static string Protect(string text, IReadOnlyDictionary<string, string> exact, Func<string, string> protect)
    {
        if (text.Contains('.') || Dot.IsMatch(text))
        {
            var files = exact.Keys.Where(t => FileName.IsMatch(t)).GroupBy(FileKey, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.Single(), StringComparer.OrdinalIgnoreCase);
            if (files.Count != 0)
            {
                var pattern = string.Join("|", files.Values.OrderByDescending(f => f.Length).Select(FilePattern));
                text = Regex.Replace(text, Start + "(?:" + pattern + ")" + End, m =>
                    protect(exact.GetValueOrDefault(m.Value) ?? files.GetValueOrDefault(FileKey(m.Value), m.Value)), IgnoreCase);
            }
        }

        return BuiltIn.Replace(text, m =>
        {
            var canonical = m.Groups[1].Success ? "pnpm " + m.Groups[1].Value.ToLowerInvariant() : "Wispr Flow";
            return protect(exact.GetValueOrDefault(m.Value) ?? exact.GetValueOrDefault(canonical, canonical));
        });
    }

    internal static bool PreservesReferences(string before, string after, IReadOnlyList<string> terms)
    {
        var names = terms.Where(t => FileName.IsMatch(t) || BuiltIn.IsMatch(t)).Concat(["pnpm build", "pnpm dev"]);
        if (before.Contains("Wispr Flow", StringComparison.Ordinal))
        {
            names = names.Append("Wispr Flow");
        }

        var pattern = Start + "(?:" + string.Join("|", names.Select(Regex.Escape)) + ")" + End;
        IEnumerable<string> References(string text) => Regex.Matches(text, pattern).Select(m => m.Value);
        return References(before).SequenceEqual(References(after));
    }
}
