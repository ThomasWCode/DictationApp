using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace DictationApp.Core.Tests;

public class LlmPostProcessorTests
{
    private static readonly PostProcessRequest Request = new(CleanupLevel.Light, Tone.Neutral, ["LSHTM"], "notepad", null, null);

    private delegate Task<HttpResponseMessage> Script(HttpRequestMessage request, int callNumber, CancellationToken ct);

    private sealed class ScriptedHandler(Script script) : HttpMessageHandler
    {
        public List<(string Model, string Body, string? Auth, Uri? Url)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            if (request.Method == HttpMethod.Get)
            {
                Calls.Add(("warmup", body, request.Headers.Authorization?.Parameter, request.RequestUri));
                return await script(request, Calls.Count, cancellationToken);
            }

            using var doc = JsonDocument.Parse(body);
            var model = doc.RootElement.GetProperty("model").GetString() ?? string.Empty;
            // The SDK sends the key as a bearer token (API version 2026-10-21) or, on older versions, as x-api-key.
            var auth = request.Headers.TryGetValues("x-api-key", out var k) ? k.First() : request.Headers.Authorization?.Parameter;
            Calls.Add((model, body, auth, request.RequestUri));
            return await script(request, Calls.Count, cancellationToken);
        }
    }

    private static HttpResponseMessage Ok(string content, int prompt = 100, int completion = 20, string? finish = "end_turn") =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                id = "msg_1",
                type = "message",
                role = "assistant",
                model = "m",
                content = new[] { new { type = "text", text = content } },
                stop_reason = finish,
                stop_sequence = (string?)null,
                usage = new { input_tokens = prompt, output_tokens = completion },
            }), Encoding.UTF8, "application/json"),
        };

    private static HttpResponseMessage Error(HttpStatusCode status, string type, string message = "x") =>
        new(status) { Content = new StringContent("{\"type\":\"error\",\"error\":{\"type\":\"" + type + "\",\"message\":\"" + message + "\"}}", Encoding.UTF8, "application/json") };

    private static (LlmPostProcessor Processor, ScriptedHandler Handler, FakeTimeProvider Clock) Create(
        Script script,
        string? apiKey = "sk-ant-test",
        string model = "claude-haiku-5-5",
        string? baseUrl = null,
        string? openAiKey = null,
        params string[] fallbacks)
    {
        var handler = new ScriptedHandler(script);
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler, disposeHandler: false));
        var keys = Substitute.For<IApiKeyProvider>();
        keys.GetOpenAiApiKey().Returns(openAiKey);
        keys.GetLlmApiKey().Returns(apiKey);
        keys.GetApiKey().Returns("assemblyai-key-unused-here");
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings { LlmModel = model, LlmFallbackModels = [.. fallbacks], LlmBaseUrl = baseUrl ?? AppSettings.DefaultLlmBaseUrl });
        var clock = new FakeTimeProvider();
        return (new LlmPostProcessor(factory, keys, settings, NullLogger<LlmPostProcessor>.Instance, clock), handler, clock);
    }

    private static string LunaResponse(string status = "completed", string type = "output_text", string text = "We should ship on Tuesday.") =>
        JsonSerializer.Serialize(new
        {
            status,
            output = new object[] { new { type = "reasoning" }, new { type = "message", status = "completed", role = "assistant", content = new[] { new { type, text } } } },
            usage = new { input_tokens = 110, input_tokens_details = new { cached_tokens = 10 }, output_tokens = 20 },
        });

    private const string Delta = "event: response.output_text.delta\ndata: {\"type\":\"response.output_text.delta\",\"delta\":\"We should ship\",\"sequence_number\":3}\n\n";

    private static string Completed(string response) =>
        "event: response.completed\r\ndata: {\"type\":\"response.completed\",\"sequence_number\":8,\r\ndata: \"response\":" + response + "}\r\n\r\n";

    private static HttpResponseMessage Luna(string? events = null) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(events ?? ": keepalive\n\n" + Delta + Completed(LunaResponse()), Encoding.UTF8, "text/event-stream"),
        };

    [Fact]
    public async Task Fast_luna_uses_tagged_input_without_storage_and_counts_cached_tokens_once()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Luna()), apiKey: null, model: "gpt-6-luna",
            baseUrl: "https://example.test/proxy", openAiKey: "open");
        const string raw = "um we should ship on Tuesday";
        var result = await p.ProcessAsync(raw, Request, default);
        Assert.True(result.Applied);
        Assert.Equal("gpt-6-luna", result.Model);
        Assert.Equal("We should ship on Tuesday.", result.Text);
        Assert.Equal(100, result.PromptTokens);
        Assert.Equal(20, result.CompletionTokens);
        Assert.Equal(10, result.CacheReadTokens);
        Assert.Equal(0.000040m, History.CostEstimator.LlmCost(result.Model, 100, 20, 10));
        var call = Assert.Single(handler.Calls);
        Assert.Equal("open", call.Auth);
        Assert.Equal("https://api.openai.com/v1/responses", call.Url!.ToString());
        using var doc = JsonDocument.Parse(call.Body);
        var body = doc.RootElement;
        Assert.Equal("fast", body.GetProperty("service_tier").GetString());
        Assert.Equal("none", body.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.Equal(LlmPostProcessor.UserMessage(raw), body.GetProperty("input").GetString());
    }

    [Fact]
    public async Task Luna_can_use_the_same_response_without_streaming()
    {
        var handler = new ScriptedHandler((_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(LunaResponse(), Encoding.UTF8, "application/json"),
        }));
        var factory = Substitute.For<IHttpClientFactory>();
        factory.CreateClient(Arg.Any<string>()).Returns(_ => new HttpClient(handler));
        var reply = await new LunaClient(factory, stream: false).CompleteAsync("open", "Clean", "we should ship on Tuesday", 200, default);

        Assert.Equal(new CleanupReply("We should ship on Tuesday.", "end_turn", 100, 20, 10, 0), reply);
        using var doc = JsonDocument.Parse(Assert.Single(handler.Calls).Body);
        Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("timeout")]
    [InlineData("cancel")]
    public async Task Luna_reads_until_completion_or_cancellation_without_waiting_for_eof(string outcome)
    {
        // Each write waits for the reader to consume it. Keep the connection open after the last event.
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        var (p, handler, clock) = Create((_, n, _) => Task.FromResult(n == 1
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) }
            : Ok("We should ship on Tuesday.")), model: "gpt-6-luna", openAiKey: "open", fallbacks: ["claude-haiku-5-5"]);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var task = p.ProcessAsync("um we should ship on Tuesday", Request, cancel.Token);
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Delta), cancel.Token);
        Assert.False(task.IsCompleted);
        if (outcome == "cancel")
        {
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Single(handler.Calls);
        }
        else
        {
            if (outcome == "timeout")
            {
                clock.Advance(LlmPostProcessor.PerAttemptTimeout);
            }
            else
            {
                await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Completed(LunaResponse())), cancel.Token);
            }

            var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(outcome == "timeout" ? "claude-haiku-5-5" : "gpt-6-luna", result.Model);
            Assert.Equal(outcome == "timeout" ? 2 : 1, handler.Calls.Count);
        }

        await pipe.Writer.CompleteAsync();
    }

    [Theory]
    [InlineData("401")]
    [InlineData("incomplete")]
    [InlineData("refusal")]
    [InlineData("changed-date")]
    [InlineData("malformed")]
    [InlineData("eof")]
    [InlineData("response.incomplete")]
    [InlineData("response.failed")]
    [InlineData("response.refusal.delta")]
    [InlineData("response.refusal.done")]
    [InlineData("response.cancelled")]
    [InlineData("error")]
    [InlineData("mismatch")]
    public async Task Failed_luna_uses_haiku_with_its_own_key(string failure)
    {
        var (p, handler, _) = Create((_, n, _) => Task.FromResult(n == 2 ? Ok("We should ship on Tuesday.") : failure switch
        {
            "401" => Error(HttpStatusCode.Unauthorized, "key"),
            "incomplete" => Luna(Completed(LunaResponse("incomplete"))),
            "refusal" => Luna(Completed(LunaResponse(type: "refusal"))),
            "changed-date" => Luna(Completed(LunaResponse(text: "We should ship on Friday."))),
            "malformed" => Luna("data: {\n\n" + Completed(LunaResponse())),
            "eof" => Luna(Delta + "data: {\"type\":\"response.output_text.done\",\"text\":\"We should ship on Tuesday.\"}\n\n"),
            "mismatch" => Luna(Completed(LunaResponse()).Replace("event: response.completed", "event: error")),
            _ => Luna(Delta + "data: {\"type\":\"" + failure + "\"}\n\n" + Completed(LunaResponse())),
        }), model: "gpt-6-luna", openAiKey: "open", fallbacks: ["claude-haiku-5-5"]);
        var result = await p.ProcessAsync("um we should ship on Tuesday", Request, default);
        Assert.Equal("claude-haiku-5-5", result.Model);
        Assert.Equal(["open", "sk-ant-test"], handler.Calls.Select(c => c.Auth));
        Assert.Equal("api.anthropic.com", handler.Calls[1].Url!.Host);
        if (failure == "401")
        {
            Assert.Contains("OpenAI", result.ConfigurationProblem);
        }
    }

    [Fact]
    public async Task Missing_openai_key_skips_luna()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("We should ship on Tuesday.")),
            model: "gpt-6-luna", fallbacks: ["claude-haiku-5-5"]);
        var result = await p.ProcessAsync("um we should ship on Tuesday", Request, default);
        Assert.Equal("claude-haiku-5-5", result.Model);
        Assert.Equal("sk-ant-test", Assert.Single(handler.Calls).Auth);
    }

    [Fact]
    public async Task Luna_warmup_and_probe_ignore_anthropic_endpoint()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Luna()), model: "gpt-6-luna", openAiKey: "open");
        await p.WarmUpAsync(default);
        await p.WarmUpAsync(default);
        Assert.Equal("/v1/models/gpt-6-luna", Assert.Single(handler.Calls).Url!.AbsolutePath);
        var probe = await p.ProbeAsync("open", "gpt-6-luna", default, "https://example.test");
        Assert.Equal(200, probe.Status);
        Assert.Equal("https://api.openai.com/v1/responses", handler.Calls[1].Url!.ToString());
    }

    [Fact]
    public async Task Calls_the_messages_api_with_the_key_and_returns_cleaned_text()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("I think we should ship on Tuesday.")));
        var result = await p.ProcessAsync("um I think we should ship on tuesday", Request, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("I think we should ship on Tuesday.", result.Text);
        Assert.Equal("claude-haiku-5-5", result.Model);
        Assert.Equal(100, result.PromptTokens);
        var call = Assert.Single(handler.Calls);
        Assert.Equal("sk-ant-test", call.Auth);
        Assert.Equal("https://api.anthropic.com/v1/messages", call.Url!.ToString());
        // Haiku 5.5 rejects temperature with a 400; thinking off and effort low keep it fast.
        Assert.DoesNotContain("temperature", call.Body);
        Assert.Contains("\"thinking\":{\"type\":\"disabled\"}", call.Body);
        Assert.Contains("\"effort\":\"low\"", call.Body);
        Assert.Contains("LSHTM", call.Body);
        // The transcript is data in tags, never a bare request the model could answer.
        Assert.Contains("<transcript>\\num I think we should ship on tuesday\\n</transcript>", call.Body.Replace("\\u003C", "<").Replace("\\u003E", ">"));
    }

    [Fact]
    public async Task Shortening_goes_to_the_model_even_at_none_and_neutral_and_comes_back_lowercased()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("Btw, the train is late at 8. TBH I'm glad, FYI.")));
        var router = new PostProcessorRouter(new PassthroughPostProcessor(), p);
        var request = new PostProcessRequest(CleanupLevel.None, Tone.Neutral, ["FYI"], "notepad", null, null, Concise: true);

        var result = await router.ProcessAsync("by the way the train is late at eight to be honest I'm glad for your information", request, CancellationToken.None);

        Assert.Single(handler.Calls);
        Assert.Contains("5. Shorten: ", handler.Calls[0].Body);
        Assert.True(result.Applied);
        Assert.Equal("btw, the train is late at 8. tbh I'm glad, FYI.", result.Text);
    }

    [Fact]
    public void Each_model_is_asked_not_to_think_in_the_way_it_accepts()
    {
        Assert.Equal(LlmPostProcessor.Thinking.Disabled, LlmPostProcessor.ThinkingFor("claude-haiku-5-5"));
        Assert.Equal(LlmPostProcessor.Thinking.BetweenTools, LlmPostProcessor.ThinkingFor("claude-sonnet-5-5"));
        Assert.Equal(LlmPostProcessor.Thinking.EffortOnly, LlmPostProcessor.ThinkingFor("claude-opus-5-5"));
        Assert.Equal(LlmPostProcessor.Thinking.Default, LlmPostProcessor.ThinkingFor("claude-haiku-4-5"));
    }

    [Fact]
    public async Task A_reply_to_a_dictated_prompt_is_rejected_and_the_words_kept()
    {
        const string prompt = "give me a list of the um the best ways to revise for an exam in two weeks";
        var (p, _, _) = Create((_, _, _) => Task.FromResult(Ok("I'm sorry, but I can't help with that here. My role is limited to cleaning up dictated text.")), model: "a", fallbacks: ["b"]);
        var result = await p.ProcessAsync(prompt, Request, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.StartsWith("a:invalid-banned-prefix", result.FailureReason);
    }

    [Fact]
    public async Task The_model_sees_the_pauses_and_no_marker_reaches_the_text()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("Typing into the box [pause] still adds a space.")));
        var request = Request with { PauseMarkedTranscript = "Typing into the box [pause] still adds a space." };

        var result = await p.ProcessAsync("Typing into the box. Still adds a space.", request, CancellationToken.None);

        Assert.Contains("Typing into the box [pause] still adds a space.", handler.Calls[0].Body);
        Assert.Contains("marks where the speaker stopped", handler.Calls[0].Body);
        Assert.Equal("Typing into the box still adds a space.", result.Text);
    }

    [Fact]
    public async Task Output_is_validated_after_pause_markers_are_removed()
    {
        // A banned prefix hidden behind a marker, then replies that are nothing but markers: all fall back.
        var (p, _, _) = Create((_, n, _) => Task.FromResult(Ok(n == 1 ? "[pause] Sure! Here is your text." : "[pause] [pause] [pause] [pause] [pause] [pause] [pause] [pause]")), fallbacks: ["b", "c"]);
        var request = Request with { PauseMarkedTranscript = "Typing into the box [pause] still adds a space." };

        var result = await p.ProcessAsync("Typing into the box. Still adds a space.", request, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("Typing into the box. Still adds a space.", result.Text);
    }

    [Fact]
    public async Task Literal_pause_markers_in_the_speakers_words_are_kept()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("Type [pause] where the recording stops.")));

        // One turn: nothing was joined, so the marked text equals the transcript and the words are left alone.
        var single = Request with { PauseMarkedTranscript = "Type [pause] where the recording stops." };
        var result = await p.ProcessAsync("Type [pause] where the recording stops.", single, CancellationToken.None);
        Assert.Equal("Type [pause] where the recording stops.", result.Text);
        Assert.DoesNotContain("marks where the speaker stopped", handler.Calls[0].Body);

        // Several turns, but the speaker said the marker: no markers are used at all.
        var joined = Request with { PauseMarkedTranscript = "Type [pause] here [pause] then stop." };
        await p.ProcessAsync("Type [pause] here. Then stop.", joined, CancellationToken.None);
        Assert.DoesNotContain("marks where the speaker stopped", handler.Calls[1].Body);
    }

    [Fact]
    public async Task Level_none_keeps_the_transcript_punctuation()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("Typing into the box. Still adds a space.")));
        var request = Request with { Level = CleanupLevel.None, Tone = Tone.Formal, PauseMarkedTranscript = "Typing into the box [pause] still adds a space." };

        await p.ProcessAsync("Typing into the box. Still adds a space.", request, CancellationToken.None);

        Assert.DoesNotContain("[pause]", handler.Calls[0].Body);
    }

    [Fact]
    public async Task Rate_limit_and_overload_move_to_the_next_model()
    {
        var (p, handler, _) = Create(
            (_, n, _) => Task.FromResult(n switch { 1 => Error((HttpStatusCode)429, "rate_limit_error"), 2 => Error((HttpStatusCode)529, "overloaded_error"), _ => Ok("Clean text here now.") }),
            model: "a",
            fallbacks: ["b", "c"]);
        var result = await p.ProcessAsync("some raw text here now", Request, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("c", result.Model);
        Assert.Equal(["a", "b", "c"], handler.Calls.Select(c => c.Model));
    }

    [Fact]
    public async Task Unauthorized_stops_the_chain_and_returns_raw()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Error(HttpStatusCode.Unauthorized, "authentication_error")), model: "a", fallbacks: ["b"]);
        var result = await p.ProcessAsync("raw period", Request, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("Raw.", result.Text);
        Assert.Single(handler.Calls);
        Assert.Contains("http-401", result.FailureReason);
        Assert.Contains("key was rejected", result.ConfigurationProblem);
    }

    [Fact]
    public async Task A_model_the_key_may_not_use_moves_to_the_next_and_is_reported()
    {
        // A 403 for a model the key's workspace may not use; the key itself is fine.
        var (p, handler, _) = Create((_, n, _) => Task.FromResult(n == 1 ? Error(HttpStatusCode.Forbidden, "permission_error", "model blocked") : Ok("Clean text here now.")), model: "a", fallbacks: ["b"]);
        var result = await p.ProcessAsync("some raw text here now", Request, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("b", result.Model);
        Assert.Equal(2, handler.Calls.Count);
        Assert.Contains("may not use a", result.ConfigurationProblem);
    }

    [Fact]
    public async Task An_unknown_model_is_a_configuration_problem_but_overload_is_not()
    {
        var (unknown, _, _) = Create((_, n, _) => Task.FromResult(n == 1 ? Error(HttpStatusCode.NotFound, "not_found_error", "model: a") : Ok("Clean text here now.")), model: "a", fallbacks: ["b"]);
        Assert.Contains("a is not available", (await unknown.ProcessAsync("some raw text here now", Request, CancellationToken.None)).ConfigurationProblem);

        var (overloaded, _, _) = Create((_, n, _) => Task.FromResult(n == 1 ? Error((HttpStatusCode)529, "overloaded_error", "Overloaded") : Ok("Clean text here now.")), model: "a", fallbacks: ["b"]);
        Assert.Null((await overloaded.ProcessAsync("some raw text here now", Request, CancellationToken.None)).ConfigurationProblem);
    }

    [Fact]
    public async Task An_answer_cut_off_at_the_token_limit_is_not_used_and_the_next_model_is_tried()
    {
        // Half the text passes the length check, so only the stop reason shows it is incomplete.
        const string raw = "please send the report to the team and do not publish it without approval";
        var (p, handler, _) = Create(
            (_, n, _) => Task.FromResult(n == 1
                ? Ok("Please send the report to the team and", completion: 200, finish: "max_tokens")
                : Ok("Please send the report to the team and do not publish it without approval.")),
            model: "a",
            fallbacks: ["b"]);
        var result = await p.ProcessAsync(raw, Request, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("b", result.Model);
        Assert.EndsWith("without approval.", result.Text);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task When_every_model_is_cut_off_the_raw_text_is_used_and_the_trail_kept()
    {
        var (p, _, _) = Create((_, _, _) => Task.FromResult(Ok("Some raw text", finish: "max_tokens")), model: "a", fallbacks: ["b"]);
        var result = await p.ProcessAsync("some raw text here now", Request, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("Some raw text here now", result.Text);
        Assert.Equal("a:incomplete-max_tokens; b:incomplete-max_tokens", result.FailureReason);
        Assert.Null(result.ConfigurationProblem);
    }

    [Fact]
    public async Task A_refusal_is_not_used_either()
    {
        var (p, _, _) = Create((_, n, _) => Task.FromResult(n == 1 ? Ok(string.Empty, finish: "refusal") : Ok("Some raw text here now.")), model: "a", fallbacks: ["b"]);
        var result = await p.ProcessAsync("some raw text here now", Request, CancellationToken.None);

        Assert.Equal("b", result.Model);
    }

    [Fact]
    public async Task Invalid_output_is_rejected_and_next_model_tried()
    {
        var (p, handler, _) = Create((_, n, _) => Task.FromResult(n == 1 ? Ok("Sure! Here you go: the text.") : Ok("The actual cleaned text goes here.")), model: "a", fallbacks: ["b"]);
        var result = await p.ProcessAsync("the actual cleaned text goes here", Request, CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal("b", result.Model);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task All_models_failing_returns_normalised_raw_with_reason()
    {
        var (p, _, _) = Create((_, _, _) => throw new HttpRequestException("offline"), model: "a", fallbacks: ["b"]);
        var result = await p.ProcessAsync("hello new line world", Request, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("Hello\nWorld", result.Text);
        Assert.Equal("a:HttpRequestException; b:HttpRequestException", result.FailureReason);
    }

    [Fact]
    public async Task Missing_anthropic_key_short_circuits()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("x")), apiKey: null);
        var result = await p.ProcessAsync("text", Request, CancellationToken.None);

        Assert.False(result.Applied);
        Assert.Equal("no-llm-key", result.FailureReason);
        Assert.Empty(handler.Calls);
    }

    [Fact]
    public async Task Custom_base_url_is_honoured()
    {
        var (p, handler, _) = Create((_, _, _) => Task.FromResult(Ok("Clean text here now.")), baseUrl: "https://example.test/proxy");
        await p.ProcessAsync("some raw text here now", Request, CancellationToken.None);
        Assert.Equal("https://example.test/proxy/v1/messages", handler.Calls[0].Url!.ToString());
    }

    [Fact]
    public async Task Per_attempt_timeout_moves_to_next_model()
    {
        var (p, handler, clock) = Create(
            async (_, n, ct) =>
            {
                if (n == 1)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }

                return Ok("Second model answered with text.");
            },
            model: "slow",
            fallbacks: ["fast"]);

        var task = p.ProcessAsync("second model answered with text", Request, CancellationToken.None);
        await Task.Delay(100);
        clock.Advance(LlmPostProcessor.PerAttemptTimeout + TimeSpan.FromMilliseconds(10));
        var result = await task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(result.Applied);
        Assert.Equal("fast", result.Model);
        Assert.Equal(2, handler.Calls.Count);
    }

    [Fact]
    public async Task Total_timeout_gives_up_with_raw_text()
    {
        var (p, _, clock) = Create(
            async (_, _, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return Ok("never");
            },
            model: "slow1",
            fallbacks: ["slow2", "slow3"]);

        var task = p.ProcessAsync("some words to clean up", Request, CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            await Task.Delay(100);
            clock.Advance(LlmPostProcessor.PerAttemptTimeout + TimeSpan.FromMilliseconds(10));
        }

        var result = await task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(result.Applied);
        Assert.Equal("Some words to clean up", result.Text);
    }

    [Fact]
    public void Max_tokens_is_clamped()
    {
        Assert.Equal(200, LlmPostProcessor.MaxTokensFor("hi"));
        Assert.Equal(4000, LlmPostProcessor.MaxTokensFor(new string('x', 40_000)));
        Assert.Equal(2 * 100 + 100, LlmPostProcessor.MaxTokensFor(new string('x', 400)));
    }

    [Fact]
    public void Model_chain_dedupes_and_honours_override()
    {
        var (p, _, _) = Create((_, _, _) => Task.FromResult(Ok("x")), model: "a", fallbacks: ["b", "a", " c "]);
        Assert.Equal(["z", "a", "b", "c"], p.ModelChain("z"));
        Assert.Equal(["a", "b", "c"], p.ModelChain(null));
    }
}
