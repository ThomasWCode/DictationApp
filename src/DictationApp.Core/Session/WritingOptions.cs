using System.Text.Json;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.History;
using DictationApp.Core.Rules;
using DictationApp.Core.Settings;

namespace DictationApp.Core.Session;

/// <summary>Snapshot the app-specific choices for replay. Personal vocabulary stays in Settings.</summary>
internal sealed record WritingOptions(string? Hint, bool Acronyms, bool ClipWords, bool OmitPeriod, bool Fast, string Replacements, bool RuleShortening = false)
{
    public static WritingOptions From(ResolvedRule rule) =>
        new(rule.Hint, rule.Acronyms, rule.ClipWords, rule.OmitPeriod, rule.Fast, rule.Replacements, rule.Concise);

    public static WritingOptions For(DictationRecord record)
    {
        if (record.WritingOptions is { } json)
        {
            try
            {
                if (JsonSerializer.Deserialize<WritingOptions>(json) is { } saved)
                {
                    return saved;
                }
            }
            catch (JsonException)
            {
                // Unreadable or legacy record: preserve its original tone and cleanup level.
            }
        }

        return new(null, false, false, false, false, "");
    }

    public string Save() => JsonSerializer.Serialize(this);

    public PostProcessRequest Request(DictationRecord record, AppSettings settings, IReadOnlyList<string> terms,
        string? pauses, bool concise, bool force = false, bool confirmed = true)
    {
        var level = concise && record.Level == CleanupLevel.None ? CleanupLevel.Medium : record.Level;
        var host = (ForegroundContext.Unknown with { Url = record.Url }).UrlHost;
        return new(level, record.Tone, terms, record.ProcessName ?? "", host, Hint,
            PauseMarkedTranscript: pauses, Concise: concise, Fast: confirmed && Fast, Acronyms: Acronyms,
            ClipWords: ClipWords, OmitPeriod: OmitPeriod,
            Replacements: CorrectionPairs.Merge(settings.Replacements, Replacements), ForceRemote: force,
            RuleShortening: RuleShortening);
    }
}
