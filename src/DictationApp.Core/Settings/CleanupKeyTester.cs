namespace DictationApp.Core.Settings;

/// <summary>Tests the model list shown in Settings. A rejected key only stops probes for that provider.</summary>
public static class CleanupKeyTester
{
    public static async Task<string> TestAsync(string primary, string fallbacks, string endpoint,
        string? openAiKey, string? anthropicKey,
        Func<string, string, CancellationToken, string?, Task<(int? Status, string Text)>> probe,
        CancellationToken ct = default)
    {
        var models = fallbacks.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Prepend(string.IsNullOrWhiteSpace(primary) ? AppSettings.DefaultLlmModel : primary.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase);
        var results = new List<string>();
        var unavailable = new HashSet<string>();
        foreach (var model in models)
        {
            var openAi = AppSettings.IsOpenAiModel(model);
            var provider = openAi ? "OpenAI" : "Anthropic";
            var key = openAi ? openAiKey : anthropicKey;
            if (unavailable.Contains(provider))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(key))
            {
                results.Add($"{provider} key missing.");
                unavailable.Add(provider);
                continue;
            }

            try
            {
                var baseUrl = string.IsNullOrWhiteSpace(endpoint) ? AppSettings.DefaultLlmBaseUrl : endpoint.Trim();
                var (status, _) = await probe(key, model, ct, openAi ? null : baseUrl).ConfigureAwait(false);
                // A provider error body or exception message may contain credentials.
                var result = status switch
                {
                    200 => "OK",
                    401 => "key rejected",
                    403 => "model access denied",
                    404 => "model unavailable",
                    429 => "rate limited",
                    null => "connection failed or timed out",
                    _ => $"HTTP {status}",
                };
                results.Add($"{provider} {model} {result}.");
                if (status == 401)
                {
                    unavailable.Add(provider);
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                results.Add($"{provider} {model} test failed.");
            }
        }

        return string.Join(" ", results);
    }
}
