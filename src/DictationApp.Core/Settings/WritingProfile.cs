using System.Text.Json;
using System.Text.Json.Serialization;
using DictationApp.Core.Dictionary;
using DictationApp.Core.Rules;

namespace DictationApp.Core.Settings;

/// <summary>The portable subset shared with Android. Never serialise the settings store into a profile.</summary>
public static class WritingProfile
{
    private sealed record TermEntry(string Term, bool Starred);
    private sealed record Profile(int Version, List<TermEntry> Terms, string Replacements, List<AppRule> Rules);

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) },
    };

    public static string Export(IEnumerable<DictionaryTerm> terms, string replacements, IEnumerable<AppRule> rules)
    {
        var profile = new Profile(1, terms.Select(t => new TermEntry(t.Term.Trim(), t.Starred)).ToList(), replacements, rules.ToList());
        Validate(profile);
        return JsonSerializer.Serialize(profile, Options);
    }

    /// <summary>Validate the whole file before changing the draft in Settings. Package-only targets belong to Android.</summary>
    public static (string Replacements, int Skipped) Import(string json, IList<DictionaryTerm> terms, string replacements, IList<AppRule> rules)
    {
        var profile = JsonSerializer.Deserialize<Profile>(json, Options) ?? throw new JsonException("Empty profile.");
        Validate(profile);
        var merged = CorrectionPairs.Merge(replacements, profile.Replacements);
        foreach (var entry in profile.Terms)
        {
            if (terms.FirstOrDefault(t => SettingsEditTracker.SameTerm(t.Term, entry.Term)) is { } existing)
            {
                existing.Starred |= entry.Starred;
            }
            else
            {
                terms.Add(new DictionaryTerm { Term = entry.Term.Trim(), Starred = entry.Starred });
            }
        }

        var skipped = 0;
        foreach (var rule in profile.Rules)
        {
            if (string.IsNullOrWhiteSpace(rule.DisplayTarget))
            {
                skipped++;
                continue;
            }

            var existing = rules.FirstOrDefault(r => Same(r.ProcessGlob, rule.ProcessGlob) && Same(r.UrlHost, rule.UrlHost));
            if (existing is null)
            {
                rules.Add(rule);
            }
            else
            {
                rules[rules.IndexOf(existing)] = rule;
            }
        }

        return (merged, skipped);
    }

    private static bool Same(string? left, string? right) =>
        string.Equals(left?.Trim() ?? "", right?.Trim() ?? "", StringComparison.OrdinalIgnoreCase);

    private static void Validate(Profile profile)
    {
        if (profile is not { Version: 1, Terms: not null, Rules: not null, Replacements: not null })
        {
            throw new JsonException("Expected a version 1 dictation profile with terms, replacements and rules.");
        }

        if (profile.Terms.Any(t => string.IsNullOrWhiteSpace(t?.Term) || t.Term.Trim().Length > DictionaryTerm.MaxLength))
        {
            throw new JsonException($"Terms must be between 1 and {DictionaryTerm.MaxLength} characters long.");
        }

        if (!CorrectionPairs.IsValid(profile.Replacements) || profile.Rules.Any(r => r?.Replacements is null || !CorrectionPairs.IsValid(r.Replacements)))
        {
            throw new JsonException("Use one correction per line in the form misheard => intended.");
        }

        if (profile.Rules.Any(r => !string.IsNullOrWhiteSpace(r.ProcessGlob) && !string.IsNullOrWhiteSpace(r.UrlHost)))
        {
            throw new JsonException("Use a separate rule for each process or URL host.");
        }
    }
}
