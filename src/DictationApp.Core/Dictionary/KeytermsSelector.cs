namespace DictationApp.Core.Dictionary;

/// <summary>
/// Pure. AssemblyAI accepts at most 100 keyterms of at most 50 characters. When the dictionary is larger,
/// starred terms win, then context matches, usage, recency and addition time.
/// </summary>
public static class KeytermsSelector
{
    public const int MaxTerms = 100;

    public static IReadOnlyList<string> Select(IEnumerable<DictionaryTerm> terms, int maxTerms = MaxTerms,
        int maxLength = DictionaryTerm.MaxLength, string? context = null)
    {
        var rank = TechnicalVocabulary.Ranker(context);
        return terms
            .Where(t => !string.IsNullOrWhiteSpace(t.Term))
            .Select(t => (Term: t, Text: t.Term.Trim()))
            .Where(x => x.Text.Length <= maxLength)
            .GroupBy(x => x.Text, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderByDescending(x => x.Term.Starred)
            .ThenByDescending(x => rank(x.Text))
            .ThenByDescending(x => x.Term.UseCount)
            .ThenByDescending(x => x.Term.LastUsedAt ?? DateTimeOffset.MinValue)
            .ThenByDescending(x => x.Term.AddedAt)
            .Take(maxTerms)
            .Select(x => x.Text)
            .ToArray();
    }
}
