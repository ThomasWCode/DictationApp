using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Anthropic;
using Anthropic.Core;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Dictionary;
using DictationApp.Core.Settings;
using DictationApp.Core.Transcription;
using Microsoft.Extensions.Logging;

namespace DictationApp.Core.Cleanup;

/// <summary>
/// Luna Fast and Anthropic Messages share validation and a 4 s per-model, 8 s total budget.
/// A missing or rejected key skips only that provider. Total failure returns locally formatted words.
/// <para>
/// The transcript goes in <c>&lt;transcript&gt;</c> tags, never as a bare request: a dictated prompt for another AI
/// ("give me a list of...") sent bare reads as a request to this model, which then answered or refused it ("Sorry, I
/// can't help with that") and the reply was inserted in place of the user's words.
/// </para>
/// </summary>
public sealed class LlmPostProcessor : ITextPostProcessor
{
    public const string HttpClientName = "llm";
    public static readonly TimeSpan PerAttemptTimeout = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long a connection stays warm after a call (connections idle longer may have been closed).</summary>
    public static readonly TimeSpan WarmWindow = TimeSpan.FromSeconds(30);

    private long _lastCallTicks;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IApiKeyProvider _keys;
    private readonly ISettingsStore _settings;
    private readonly ILogger<LlmPostProcessor> _logger;
    private readonly TimeProvider _time;
    private readonly LunaClient _luna;

    public LlmPostProcessor(
        IHttpClientFactory httpClientFactory,
        IApiKeyProvider keys,
        ISettingsStore settings,
        ILogger<LlmPostProcessor> logger,
        TimeProvider? time = null)
    {
        _httpClientFactory = httpClientFactory;
        _luna = new LunaClient(httpClientFactory);
        _keys = keys;
        _settings = settings;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>How each model is asked not to think (see <see cref="ThinkingFor"/>).</summary>
    public enum Thinking
    {
        Disabled,
        BetweenTools,
        EffortOnly,
        Default,
    }

    private static readonly string[] LegacyModels =
    [
        "claude-3", "claude-haiku-4", "claude-sonnet-4-5", "claude-sonnet-4-0", "claude-opus-4-0", "claude-opus-4-1", "claude-sonnet-4-2", "claude-opus-4-2",
    ];

    /// <summary>The transcript as the model receives it: data between tags, with no request of ours around it to answer.</summary>
    public static string UserMessage(string transcript) => $"<transcript>\n{transcript}\n</transcript>";

    /// <summary>Clamped completion budget: roughly 2× the input plus headroom.</summary>
    public static int MaxTokensFor(string input)
    {
        var approxTokens = Math.Max(1, input.Length / 4);
        return Math.Clamp(2 * approxTokens + 100, 200, 4000);
    }

    /// <summary>
    /// Haiku 5.5 and most current models accept thinking "disabled" with effort low; Sonnet 5.5 rejects "disabled" and
    /// takes "between_tools" instead; Opus 5.5 and the Fable models cannot turn thinking off, so only effort is lowered;
    /// older models (Haiku 4.5, Sonnet 4.5, Claude 3) think only when asked and reject effort, so neither is sent.
    /// </summary>
    public static Thinking ThinkingFor(string model)
    {
        var m = model.ToLowerInvariant();
        if (LegacyModels.Any(l => m.StartsWith(l, StringComparison.Ordinal)))
        {
            return Thinking.Default;
        }

        if (m.Contains("sonnet-5-5", StringComparison.Ordinal))
        {
            return Thinking.BetweenTools;
        }

        return m.Contains("opus-5-5", StringComparison.Ordinal) || m.Contains("fable", StringComparison.Ordinal) || m.Contains("mythos", StringComparison.Ordinal)
            ? Thinking.EffortOnly
            : Thinking.Disabled;
    }

    public IReadOnlyList<string> ModelChain(string? overrideModel)
    {
        var s = _settings.Current;
        var chain = new List<string>();
        if (!string.IsNullOrWhiteSpace(overrideModel))
        {
            chain.Add(overrideModel.Trim());
        }

        if (!string.IsNullOrWhiteSpace(s.LlmModel))
        {
            chain.Add(s.LlmModel.Trim());
        }

        chain.AddRange(s.LlmFallbackModels.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()));
        return chain.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public string BaseUrl
    {
        get
        {
            var url = _settings.Current.LlmBaseUrl?.Trim().TrimEnd('/');
            return !string.IsNullOrEmpty(url) && Uri.TryCreate(url, UriKind.Absolute, out _) ? url : AppSettings.DefaultLlmBaseUrl;
        }
    }

    public async Task<PostProcessResult> ProcessAsync(string rawTranscript, PostProcessRequest request, CancellationToken ct)
    {
        var fallback = WritingRules.Format(rawTranscript, request);
        var models = ModelChain(request.ModelOverride);
        if (models.Count == 0)
        {
            return new PostProcessResult(fallback, false, null, "no-model");
        }

        // The model sees where the speaker paused, so it can rejoin a sentence the transcriber ended at a pause to think.
        // Not at None, which keeps the transcript's punctuation even when a tone runs the LLM.
        // Marked only when turns were actually joined (the texts differ), and never when the speaker's own words contain
        // the marker, which would otherwise be treated as a pause and removed.
        var input = request.Level != CleanupLevel.None && request.PauseMarkedTranscript is { } marked &&
            !string.Equals(marked, rawTranscript, StringComparison.Ordinal) &&
            !rawTranscript.Contains(TranscriptAssembler.PauseMarker, StringComparison.OrdinalIgnoreCase) ? marked : rawTranscript;
        var pauseMarkers = !ReferenceEquals(input, rawTranscript);
        var systemPrompt = PromptBuilder.BuildSystemPrompt(new PromptContext(request.Level, request.Tone, request.Keyterms, request.AppName, request.Url, request.AppHint, pauseMarkers, request.Concise, request.RuleShortening));

        using var total = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var totalTimer = CancelAfter(total, TotalTimeout);
        var attempts = new List<string>(); // one reason per failed attempt: the trail kept when every model fails
        string? configurationProblem = null;
        var sw = Stopwatch.StartNew();
        var rejectedAnthropic = false;

        foreach (var model in models)
        {
            if (total.IsCancellationRequested)
            {
                break;
            }

            var luna = AppSettings.IsOpenAiModel(model);
            var key = luna ? _keys.GetOpenAiApiKey() : rejectedAnthropic ? null : _keys.GetLlmApiKey();
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(total.Token);
            using var attemptTimer = CancelAfter(attempt, PerAttemptTimeout);
            try
            {
                var reply = luna
                    ? await _luna.CompleteAsync(key, systemPrompt, UserMessage(input), MaxTokensFor(input), attempt.Token).ConfigureAwait(false)
                    : await ClaudeAsync(key, model, systemPrompt, input, attempt.Token).ConfigureAwait(false);
                var content = reply.Content;
                var stop = reply.Stop;
                if (stop is not null && !string.Equals(stop, "end_turn", StringComparison.Ordinal))
                {
                    // Cut off ("max_tokens"), refused ("refusal") or otherwise unfinished: the text may be missing its end or
                    // not be the user's words, which the length check cannot tell, so it is never inserted. Size only in the log.
                    attempts.Add($"{model}:incomplete-{stop}");
                    _logger.LogWarning("LLM output from {Model} not finished ({Stop}, {Output} output tokens, {Chars} chars); trying the next model", model, stop, reply.Output, content.Length);
                    continue;
                }

                // Markers removed first, so the checks see exactly the text that would be inserted.
                var validation = OutputValidator.Validate(rawTranscript, pauseMarkers ? TranscriptAssembler.RemovePauseMarkers(content) : content, request.Concise, request.Acronyms || request.ClipWords);
                if (validation.IsValid && WritingRules.IntroducesDisabledShortening(rawTranscript, validation.Text, request))
                {
                    validation = new ValidationResult(false, validation.Text, "disabled-shortening");
                }

                var text = validation.IsValid ? WritingRules.Finish(fallback, validation.Text, request, rawTranscript) : string.Empty;
                if (validation.IsValid && !TechnicalVocabulary.PreservesReferences(fallback, text, request.Keyterms))
                {
                    validation = new ValidationResult(false, validation.Text, "changed-reference");
                }

                if (!validation.IsValid)
                {
                    attempts.Add($"{model}:invalid-{validation.Reason}");
                    // Reason and size only: no dictated text in the log files.
                    _logger.LogWarning("LLM output from {Model} rejected ({Reason}, {Chars} chars)", model, validation.Reason, content.Length);
                    continue;
                }

                Volatile.Write(ref _lastCallTicks, _time.GetTimestamp());
                _logger.LogInformation("LLM cleanup via {Model} in {Elapsed} ms (level={Level}, tone={Tone}, pauses={Pauses}, stop={Stop}, tokens={Prompt}+{Completion}, cache read {Read} write {Write})", model, sw.ElapsedMilliseconds, request.Level, request.Tone, pauseMarkers, stop ?? "none", reply.Input, reply.Output, reply.Read, reply.Write);
                return new PostProcessResult(text, true, model, null, reply.Input, reply.Output, configurationProblem, reply.Read, reply.Write);
            }
            catch (HttpRequestException ex) when (luna && ex.StatusCode is not null)
            {
                var status = ex.StatusCode.Value;
                attempts.Add($"{model}:http-{(int)status}");
                configurationProblem ??= ConfigurationProblemFor(model, status, null);
                _logger.LogWarning("LLM {Model} returned {Status}", model, (int)status);
            }
            catch (AnthropicApiException ex)
            {
                var status = ex.StatusCode;
                attempts.Add($"{model}:http-{(int)status}");
                _logger.LogWarning("LLM {Model} returned {Status}", model, (int)status);
                configurationProblem ??= ConfigurationProblemFor(model, status, ex.ResponseBody);
                if (status is HttpStatusCode.Unauthorized)
                {
                    rejectedAnthropic = true;
                }

                // 403 model not allowed for this key, 429 rate limit, 404 unknown model, 5xx and 529 overload: next model
            }
            catch (Exception ex) when (ex is OperationCanceledException || (ex is AnthropicIOException && attempt.IsCancellationRequested))
            {
                if (ct.IsCancellationRequested)
                {
                    throw;
                }

                attempts.Add(total.IsCancellationRequested ? "total-timeout" : $"{model}:timeout");
                _logger.LogWarning("LLM {Model} timed out after {Elapsed} ms", model, sw.ElapsedMilliseconds);
            }
            catch (Exception ex) when (ex is AnthropicIOException or HttpRequestException or JsonException or IOException or AnthropicInvalidDataException)
            {
                var name = ex is AnthropicIOException { InnerException: { } inner } ? inner.GetType().Name : ex.GetType().Name;
                attempts.Add($"{model}:{name}");
                _logger.LogWarning("LLM {Model} failed ({Reason})", model, name);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Anything else the SDK throws: the user still gets their words (on Android a class missing after
                // shrinking surfaced this way).
                attempts.Add($"{model}:{ex.GetType().Name}");
                _logger.LogWarning("LLM {Model} failed unexpectedly ({Reason})", model, ex.GetType().Name);
            }
        }

        return new PostProcessResult(fallback, false, null, attempts.Count == 0 ? "no-llm-key" : string.Join("; ", attempts), ConfigurationProblem: configurationProblem);
    }

    /// <summary>
    /// A tiny request to <paramref name="model"/> with <paramref name="key"/> at <paramref name="endpoint"/> (as typed in
    /// Settings, saved or not; the saved one when null), for Settings' "Test keys": "OK", or what went wrong in a few
    /// words. Proves the key and each model of the chain together, so a fallback that would fail is found now rather than
    /// mid-dictation.
    /// </summary>
    public async Task<(int? Status, string Text)> ProbeAsync(string key, string model, CancellationToken ct, string? endpoint = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        try
        {
            if (AppSettings.IsOpenAiModel(model))
            {
                await _luna.CompleteAsync(key, "Reply OK", "OK", 16, timeout.Token).ConfigureAwait(false);
                return (200, "OK");
            }

            var p = new MessageCreateParams
            {
                Model = model,
                MaxTokens = 16,
                Messages = [new UserMessageParam { Content = "Reply OK" }],
                Thinking = ThinkingConfigFor(model),
                OutputConfig = OutputConfigFor(model),
            };
            await CreateClient(key, ProbeTimeout, endpoint).Messages.Create(p, timeout.Token).ConfigureAwait(false);
            return (200, "OK");
        }
        catch (HttpRequestException ex) when (ex.StatusCode is { } status)
        {
            return ((int)status, status == HttpStatusCode.Unauthorized ? "key rejected" : $"HTTP {(int)status}");
        }
        catch (AnthropicApiException ex)
        {
            return ((int)ex.StatusCode, (int)ex.StatusCode switch
            {
                401 => "key rejected",
                403 => "this key may not use the model (check the key's workspace in the Claude Console, or pick another)",
                404 => "model not found or retired; pick another",
                429 => "rate limited; try again later",
                529 => "Anthropic is overloaded; try again later",
                _ => $"HTTP {(int)ex.StatusCode}",
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, "timed out");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, "request failed");
        }
    }

    /// <summary>Warm the first available provider without generating text or sharing a transcript.</summary>
    public async Task WarmUpAsync(CancellationToken ct)
    {
        var last = Volatile.Read(ref _lastCallTicks);
        if (last != 0 && _time.GetElapsedTime(last) < WarmWindow)
        {
            return;
        }

        var model = ModelChain(null).FirstOrDefault(m => !string.IsNullOrWhiteSpace(
            AppSettings.IsOpenAiModel(m) ? _keys.GetOpenAiApiKey() : _keys.GetLlmApiKey()));
        if (model is null)
        {
            return;
        }

        Volatile.Write(ref _lastCallTicks, _time.GetTimestamp());
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProbeTimeout);
            if (AppSettings.IsOpenAiModel(model))
            {
                await _luna.WarmUpAsync(_keys.GetOpenAiApiKey()!, timeout.Token).ConfigureAwait(false);
                return;
            }

            await CreateClient(_keys.GetLlmApiKey()!, ProbeTimeout).Messages.CountTokens(
                new MessageCountTokensParams { Model = model, Messages = [new UserMessageParam { Content = "warm up" }] },
                timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogDebug("Warming the cleanup connection failed ({Reason})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// A failure that will repeat on every dictation until the settings change: the key is rejected (401), the key may
    /// not use this model (403), or the model does not exist or was retired (404, or 400 naming the model). Worth telling
    /// the user once even when a fallback model covered for it. Null for passing trouble (rate limits, overload, timeouts, 5xx).
    /// </summary>
    public static string? ConfigurationProblemFor(string model, HttpStatusCode status, string? body) => (int)status switch
    {
        401 when AppSettings.IsOpenAiModel(model) => "The OpenAI key was rejected. Check it in Settings › API.",
        403 when AppSettings.IsOpenAiModel(model) => "The OpenAI key cannot access Luna Fast. Check it in Settings › API.",
        401 => "The Anthropic key was rejected. Check it in Settings › API.",
        403 => $"The Anthropic key may not use {model}. Check the key's workspace in the Claude Console or pick another model in Settings › API.",
        404 => $"{model} is not available (unknown or retired). Pick another model in Settings › API.",
        400 when body is not null && body.Contains("model", StringComparison.OrdinalIgnoreCase) && (body.Contains("decommission", StringComparison.OrdinalIgnoreCase) || body.Contains("not_found", StringComparison.OrdinalIgnoreCase) || body.Contains("does not exist", StringComparison.OrdinalIgnoreCase)) =>
            $"{model} is not available (unknown or retired). Pick another model in Settings › API.",
        _ => null,
    };

    /// <summary>The SDK client on the app's named HttpClient, its own retries off: the model chain decides what happens next.</summary>
    private AnthropicClient CreateClient(string key, TimeSpan timeout, string? endpoint = null) => new(new ClientOptions
    {
        ApiKey = key,
        BaseUrl = string.IsNullOrWhiteSpace(endpoint) ? BaseUrl : endpoint.Trim().TrimEnd('/'),
        HttpClient = _httpClientFactory.CreateClient(HttpClientName),
        MaxRetries = 0,
        Timeout = timeout,
    });

    private static MessageCreateParams Params(string model, string systemPrompt, string transcript) => new()
    {
        Model = model,
        MaxTokens = MaxTokensFor(transcript),
        // Cached: the same app and settings send the same prompt, so the next dictation reads it at a tenth of the price
        // and a little faster (about 1,000 tokens, over Haiku 5.5's 512-token minimum).
        System = new List<TextBlockParam> { new() { Text = systemPrompt, CacheControl = new CacheControlEphemeral() } },
        Messages = [new UserMessageParam { Content = UserMessage(transcript) }],
        Thinking = ThinkingConfigFor(model),
        OutputConfig = OutputConfigFor(model),
    };

    private static ThinkingConfigParam? ThinkingConfigFor(string model) => ThinkingFor(model) switch
    {
        Thinking.Disabled => new ThinkingConfigDisabled(),
        Thinking.BetweenTools => new ThinkingConfigBetweenTools(),
        _ => null,
    };

    private static OutputConfig? OutputConfigFor(string model) =>
        ThinkingFor(model) == Thinking.Default ? null : new OutputConfig { Effort = Effort.Low };

    private static string? StopReasonOf(Message message) =>
        message.RawData.TryGetValue("stop_reason", out var raw) && raw.ValueKind == JsonValueKind.String ? raw.GetString() : null;

    private async Task<CleanupReply> ClaudeAsync(string key, string model, string prompt, string input, CancellationToken ct)
    {
        var client = CreateClient(key, PerAttemptTimeout);
        var message = await client.Messages.Create(Params(model, prompt, input), ct).ConfigureAwait(false);
        var content = string.Concat(message.Content.Select(b => b.Value).OfType<TextBlock>().Select(t => t.Text));
        return new CleanupReply(content, StopReasonOf(message), (int)message.Usage.InputTokens, (int)message.Usage.OutputTokens,
            (int)(message.Usage.CacheReadInputTokens ?? 0), (int)(message.Usage.CacheCreationInputTokens ?? 0));
    }

    /// <summary>TimeProvider-aware CancelAfter so tests can drive timeouts with a fake clock.</summary>
    private ITimer CancelAfter(CancellationTokenSource cts, TimeSpan after) =>
        _time.CreateTimer(
            static state =>
            {
                try
                {
                    ((CancellationTokenSource)state!).Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The attempt finished before the timer fired; nothing to cancel.
                }
            },
            cts,
            after,
            Timeout.InfiniteTimeSpan);
}
