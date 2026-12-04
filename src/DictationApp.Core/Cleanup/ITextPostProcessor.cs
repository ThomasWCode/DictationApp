namespace DictationApp.Core.Cleanup;

public sealed record PostProcessRequest(
    CleanupLevel Level,
    Tone Tone,
    IReadOnlyList<string> Keyterms,
    string AppName,
    string? Url,
    string? AppHint,
    string? ModelOverride = null,
    string? PauseMarkedTranscript = null,
    bool Concise = false);

/// <param name="ConfigurationProblem">
/// A settings problem that will recur on every dictation (rejected key, a model the key may not use, an unknown or
/// retired model), set even when a fallback model covered for it, so the user can be told once.
/// </param>
public sealed record PostProcessResult(
    string Text,
    bool Applied,
    string? Model,
    string? FailureReason,
    int? PromptTokens = null,
    int? CompletionTokens = null,
    string? ConfigurationProblem = null,
    int? CacheReadTokens = null,
    int? CacheWriteTokens = null)
{
    public static PostProcessResult Passthrough(string text) => new(text, false, null, null);
}

public interface ITextPostProcessor
{
    Task<PostProcessResult> ProcessAsync(string rawTranscript, PostProcessRequest request, CancellationToken ct);

    /// <summary>Makes the connection ready while the user speaks, so the call after the release does not pay for it.</summary>
    Task WarmUpAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>Spoken-command normalisation only; no network.</summary>
public sealed class PassthroughPostProcessor : ITextPostProcessor
{
    public Task<PostProcessResult> ProcessAsync(string rawTranscript, PostProcessRequest request, CancellationToken ct) =>
        Task.FromResult(PostProcessResult.Passthrough(SpokenCommandNormaliser.Normalise(rawTranscript)));
}

/// <summary>Sends None+Neutral to the passthrough (no network call) and everything else, shortening included, to the LLM.</summary>
public sealed class PostProcessorRouter(PassthroughPostProcessor passthrough, LlmPostProcessor llm) : ITextPostProcessor
{
    public static bool NeedsLlm(CleanupLevel level, Tone tone) => level != CleanupLevel.None || tone != Tone.Neutral;

    public Task<PostProcessResult> ProcessAsync(string rawTranscript, PostProcessRequest request, CancellationToken ct) =>
        NeedsLlm(request.Level, request.Tone) || request.Concise
            ? llm.ProcessAsync(rawTranscript, request, ct)
            : passthrough.ProcessAsync(rawTranscript, request, ct);

    /// <summary>Warmed whatever the style: the app rule that decides it is only known once the window lookup returns.</summary>
    public Task WarmUpAsync(CancellationToken ct) => llm.WarmUpAsync(ct);
}
