namespace DictationApp.Core.History;

/// <summary>
/// Best-effort USD estimate shown in History. AssemblyAI bills streaming for the time the session is open (not the
/// audio length), so callers pass the session duration from the Termination summary when there is one. Cleanup is
/// billed per token at the requested service tier's short-context price.
/// Unknown LLM models estimate as zero; an unknown speech model at the Universal-3.5 Pro rate.
/// </summary>
public static class CostEstimator
{
    private static readonly Dictionary<string, decimal> SttPerHour = new(StringComparer.OrdinalIgnoreCase)
    {
        [Settings.AppSettings.SpeechModelAgent] = 0.45m,
        [Settings.AppSettings.SpeechModelAgentManual] = 0.45m,
        ["universal-3-5-pro"] = 0.45m,
        ["universal-streaming"] = 0.15m,
    };

    // (input, output) USD per 1M tokens.
    private static readonly Dictionary<string, (decimal In, decimal Out)> LlmPerMillion = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-6-luna"] = (0.20m, 1m),
        ["claude-haiku-5-5"] = (0.10m, 0.50m),
        ["claude-sonnet-5-5"] = (2m, 10m),
        ["claude-opus-5-5"] = (4m, 20m),
        ["claude-haiku-4-5"] = (1m, 5m),
    };

    public static decimal SttCost(string speechModel, TimeSpan audioDuration)
    {
        var rate = SttPerHour.TryGetValue(speechModel, out var r) ? r : 0.45m;
        return Math.Round(rate * (decimal)audioDuration.TotalHours, 6);
    }

    /// <summary>Cache reads are billed at a tenth of the input price, cache writes at 1.25 times.</summary>
    public static decimal LlmCost(string? model, int? promptTokens, int? completionTokens, int? cacheReadTokens = null, int? cacheWriteTokens = null)
    {
        if (model is null || !LlmPerMillion.TryGetValue(model, out var price))
        {
            return 0m;
        }

        var input = (promptTokens ?? 0) + 0.1m * (cacheReadTokens ?? 0) + 1.25m * (cacheWriteTokens ?? 0);
        var cost = (input * price.In + (completionTokens ?? 0) * price.Out) / 1_000_000m;
        return Math.Round(cost, 6);
    }
}
