using System.Text;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.History;
using DictationApp.Core.Settings;
using DictationApp.Core.Transcription;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DictationApp.Core.Tests;

public class HotkeyChordTests
{
    [Theory]
    [InlineData("Ctrl+Win", "Ctrl+Win")]
    [InlineData("win + ctrl", "Ctrl+Win")]
    [InlineData("Control+Alt", "Ctrl+Alt")]
    [InlineData("F8", "F8")]
    [InlineData("CapsLock", "CapsLock")]
    [InlineData("Ctrl+Shift+D", "Ctrl+Shift+D")]
    public void Parses_and_normalises(string input, string expected)
    {
        Assert.Equal(expected, HotkeyChord.Parse(input).ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("Ctrl+Bogus")]
    [InlineData("Ctrl+Shift+Alt+Win")]
    public void Rejects_invalid(string input)
    {
        Assert.False(HotkeyChord.TryParse(input, out _));
    }

    [Fact]
    public void Left_right_variants_normalise_to_generic()
    {
        Assert.Equal(HotkeyChord.VkControl, HotkeyChord.Normalise(HotkeyChord.VkRControl));
        Assert.Equal(HotkeyChord.VkLWin, HotkeyChord.Normalise(HotkeyChord.VkRWin));
        Assert.Equal(HotkeyChord.Default, new HotkeyChord([HotkeyChord.VkRWin, HotkeyChord.VkLControl]));
        Assert.True(HotkeyChord.Default.ContainsWin);
        Assert.False(HotkeyChord.Alternative.ContainsWin);
    }
}

public class SessionOptionsTests
{
    [Fact]
    public void Builds_query_string_with_all_parameters()
    {
        var q = new SessionOptions
        {
            SpeechModel = "universal-3-5-pro",
            Keyterms = ["LSHTM", "isoniazid"],
            Prompt = "Medical dictation",
            LanguageCodes = "en",
            MinTurnSilenceMs = 400,
            MaxTurnSilenceMs = 1536,
            VadThreshold = 0.2,
            InactivityTimeoutSeconds = 30,
        }.BuildQueryString();

        Assert.StartsWith("?sample_rate=16000&speech_model=universal-3-5-pro&encoding=pcm_s16le&format_turns=true", q);
        Assert.Contains("prompt=Medical%20dictation", q);
        Assert.Contains("keyterms_prompt=%5B%22LSHTM%22%2C%22isoniazid%22%5D", q);
        Assert.Contains("language_codes=en", q);
        Assert.Contains("min_turn_silence=400", q);
        Assert.Contains("max_turn_silence=1536", q);
        Assert.Contains("vad_threshold=0.2", q);
        Assert.Contains("inactivity_timeout=30", q);
    }

    [Fact]
    public void Prompt_is_only_sent_to_pro_and_truncated()
    {
        var std = new SessionOptions { SpeechModel = "universal-streaming", Prompt = "x" }.BuildQueryString();
        Assert.DoesNotContain("prompt=", std);

        var longPrompt = new string('p', 2000);
        var pro = new SessionOptions { SpeechModel = AppSettings.SpeechModelPro, Prompt = longPrompt }.BuildQueryString();
        var value = pro.Split("prompt=")[1].Split('&')[0];
        Assert.Equal(SessionOptions.MaxPromptLength, value.Length);
    }
}

public class StreamingMessageParserTests
{
    [Fact]
    public void Parses_begin_turn_termination_and_error()
    {
        var begin = StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"type\":\"Begin\",\"id\":\"abc\",\"expires_at\":1700000000}"));
        Assert.IsType<BeginMessage>(begin);
        Assert.Equal("abc", ((BeginMessage)begin!).Id);

        var turn = StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"type\":\"Turn\",\"turn_order\":3,\"turn_is_formatted\":true,\"end_of_turn\":true,\"transcript\":\"hi there\",\"utterance\":\"Hi there.\",\"end_of_turn_confidence\":0.93,\"words\":[{\"start\":0,\"end\":100,\"text\":\"hi\",\"confidence\":0.9,\"word_is_final\":true}]}"));
        var t = Assert.IsType<TurnMessage>(turn);
        Assert.Equal(3, t.TurnOrder);
        Assert.True(t.TurnIsFormatted);
        Assert.Equal("Hi there.", t.BestText);
        Assert.Single(t.Words!);

        var term = StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"type\":\"Termination\",\"audio_duration_seconds\":10.5,\"session_duration_seconds\":12}"));
        Assert.Equal(10.5, ((TerminationMessage)term!).AudioDurationSeconds);

        var error = StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"error\":\"Invalid API key\"}"));
        Assert.Equal("Invalid API key", ((ErrorMessage)error!).Error);

        // Typed error frames fail the session too, whatever shape the detail has.
        Assert.Equal("Invalid API key", Assert.IsType<ErrorMessage>(StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"type\":\"Error\",\"error\":\"Invalid API key\"}"))).Error);
        Assert.Contains("1008", Assert.IsType<ErrorMessage>(StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"type\":\"Error\",\"error\":{\"code\":1008}}"))).Error);
        Assert.Equal("unknown error", Assert.IsType<ErrorMessage>(StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"type\":\"Error\"}"))).Error);

        Assert.Null(StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("{\"type\":\"SpeechStarted\"}")));
        Assert.Null(StreamingMessageParser.Parse(Encoding.UTF8.GetBytes("[]")));
    }
}

public sealed class JsonSettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "DictationAppTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Concurrent_updates_are_never_lost()
    {
        var path = Path.Combine(_dir, "settings.json");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        await store.UpdateAsync(s => s.Dictionary.Add(new Core.Dictionary.DictionaryTerm { Term = "LSHTM" }));

        // Read-modify-write racing on thread-pool threads, like a remembered style change and a dictionary bump.
        await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => store.UpdateAsync(s => s.Dictionary[0].UseCount++))));

        Assert.Equal(50, store.Current.Dictionary[0].UseCount);
        Assert.Equal(50, new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance).Current.Dictionary[0].UseCount);
    }

    [Fact]
    public async Task Round_trips_and_notifies()
    {
        var path = Path.Combine(_dir, "settings.json");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        AppSettings? changed = null;
        store.Changed += s => changed = s;

        await store.UpdateAsync(s =>
        {
            s.Hotkey = "Ctrl+Alt";
            s.DefaultTone = Tone.Casual;
            s.Dictionary.Add(new Core.Dictionary.DictionaryTerm { Term = "LSHTM", Starred = true });
            s.HistoryRetention = RetentionPolicy.Forever;
        });

        Assert.NotNull(changed);
        Assert.True(File.Exists(path));
        Assert.Contains("\"Casual\"", await File.ReadAllTextAsync(path)); // enums as strings

        var reloaded = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        Assert.Equal("Ctrl+Alt", reloaded.Current.Hotkey);
        Assert.Equal(Tone.Casual, reloaded.Current.DefaultTone);
        Assert.Equal(RetentionPolicy.Forever, reloaded.Current.HistoryRetention);
        Assert.Single(reloaded.Current.Dictionary);
        Assert.Equal(HotkeyChord.Alternative, reloaded.Current.HotkeyChord);
    }

    [Fact]
    public void Corrupt_file_is_moved_aside_and_defaults_used()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        File.WriteAllText(path, "{ not json");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        Assert.Equal(HotkeyChord.Default.ToString(), store.Current.Hotkey);
        Assert.False(File.Exists(path));
        Assert.Single(Directory.GetFiles(_dir, "settings.json.corrupt-*"));
    }

    [Fact]
    public void Api_key_provider_prefers_stored_key_then_environment()
    {
        var store = Substitute.For<ISettingsStore>();
        var secrets = Substitute.For<ISecretStore>();
        store.Current.Returns(new AppSettings { ApiKeyProtected = "blob" });
        secrets.Unprotect("blob").Returns(" stored ");
        string? process = "env-key";
        var provider = new SettingsApiKeyProvider(store, secrets)
        {
            ReadEnvironment = (name, target) =>
            {
                Assert.Equal("ASSEMBLYAI_API_KEY", name);
                Assert.Equal(EnvironmentVariableTarget.Process, target);
                return process;
            },
        };
        Assert.Equal("stored", provider.GetApiKey());

        secrets.Unprotect("blob").Returns((string?)null);
        Assert.Equal("env-key", provider.GetApiKey());
        process = null;
        Assert.Null(provider.GetApiKey());
    }

    [Fact]
    public void Anthropic_key_is_resolved_separately_from_the_assemblyai_key()
    {
        var store = Substitute.For<ISettingsStore>();
        var secrets = Substitute.For<ISecretStore>();
        store.Current.Returns(new AppSettings { ApiKeyProtected = "a", AnthropicApiKeyProtected = "g" });
        secrets.Unprotect("a").Returns("assemblyai");
        secrets.Unprotect("g").Returns("sk-ant-stored");
        string? user = "user-value";
        string? process = "process-value";
        var provider = new SettingsApiKeyProvider(store, secrets)
        {
            ReadEnvironment = (name, target) =>
            {
                Assert.Equal("CLAUDE_DICTATIONAPP_API_KEY", name);
                return target == EnvironmentVariableTarget.User ? user : process;
            },
        };
        Assert.Equal("assemblyai", provider.GetApiKey());
        Assert.Equal("sk-ant-stored", provider.GetLlmApiKey());

        store.Current.Returns(new AppSettings());
        Assert.Equal("user-value", provider.GetLlmApiKey());
        user = null;
        Assert.Equal("process-value", provider.GetLlmApiKey());
        process = null;
        Assert.Null(provider.GetLlmApiKey());
    }

    [Fact]
    public void Openai_key_prefers_encrypted_settings_then_user_then_process_without_using_other_credentials()
    {
        var store = Substitute.For<ISettingsStore>();
        var secrets = Substitute.For<ISecretStore>();
        store.Current.Returns(new AppSettings { OpenAiApiKeyProtected = "encrypted", AnthropicApiKeyProtected = "other" });
        secrets.Unprotect("encrypted").Returns(" stored ");
        secrets.Unprotect("other").Returns("other-provider");
        string? user = " user ";
        string? process = "process";
        var provider = new SettingsApiKeyProvider(store, secrets)
        {
            ReadEnvironment = (name, target) =>
            {
                Assert.Equal("DICTATIONAPP_OPENAI_API_KEY", name);
                return target == EnvironmentVariableTarget.User ? user : process;
            },
        };

        Assert.Equal("stored", provider.GetOpenAiApiKey());
        secrets.Unprotect("encrypted").Returns((string?)null);
        Assert.Equal("user", provider.GetOpenAiApiKey());
        user = null;
        Assert.Equal("process", provider.GetOpenAiApiKey());
        process = null;
        Assert.Null(provider.GetOpenAiApiKey());
        Assert.Equal("other-provider", provider.GetLlmApiKey());
    }

    [Fact]
    public async Task Cleanup_probes_isolate_keys_endpoints_and_authentication_failures()
    {
        var calls = new List<(string Key, string Model, string? Endpoint)>();
        var status = await CleanupKeyTester.TestAsync("custom", "another, gpt-6-luna, GPT-6-LUNA", "https://proxy.example",
            "first-provider", "other-provider", (key, model, ct, endpoint) =>
            {
                calls.Add((key, model, endpoint));
                return Task.FromResult<(int?, string)>((model == "custom" ? 401 : 200, key));
            });
        Assert.Equal(2, calls.Count);
        Assert.Equal(("other-provider", "custom", (string?)"https://proxy.example"), calls[0]);
        Assert.Equal(("first-provider", "gpt-6-luna", (string?)null), calls[1]);
        Assert.Contains("key rejected", status);
        Assert.Contains("gpt-6-luna OK", status);
        Assert.DoesNotContain("provider", status);
    }

    [Theory]
    [InlineData(null, "second", "claude-haiku-5-5")]
    [InlineData("first", null, "gpt-6-luna")]
    public async Task Cleanup_probes_work_with_either_key(string? openAi, string? anthropic, string expected)
    {
        var calls = new List<string>();
        var status = await CleanupKeyTester.TestAsync("", AppSettings.DefaultFallbackModel, "", openAi, anthropic,
            (key, model, ct, endpoint) =>
            {
                calls.Add(model);
                throw new InvalidOperationException("confidential");
            });
        Assert.Equal(expected, Assert.Single(calls));
        Assert.DoesNotContain("confidential", status);
        Assert.Contains("key missing", status);
    }

    [Fact]
    public void New_settings_and_sessions_use_manual_turns()
    {
        var store = new JsonSettingsStore(Path.Combine(_dir, "settings.json"), NullLogger<JsonSettingsStore>.Instance);
        Assert.Equal(AppSettings.SpeechModelAgentManual, store.Current.SpeechModel);
        Assert.True(new SessionOptions().Manual);
    }

    [Theory]
    [InlineData(AppSettings.SpeechModelPro, AppSettings.SpeechModelAgentManual)]
    [InlineData(AppSettings.SpeechModelStandard, AppSettings.SpeechModelStandard)]
    [InlineData(AppSettings.SpeechModelAgent, AppSettings.SpeechModelAgent)]
    [InlineData(AppSettings.SpeechModelAgentManual, AppSettings.SpeechModelAgentManual)]
    [InlineData("custom", "custom")]
    public async Task Schema_v6_changes_only_the_previous_speech_default_and_only_once(string original, string expected)
    {
        var path = Path.Combine(_dir, "settings.json");
        await new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance).SaveAsync(new AppSettings
        {
            SchemaVersion = 5,
            SpeechModel = original,
            LlmModel = "custom",
            LlmFallbackModels = [],
        });

        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        Assert.Equal(6, store.Current.SchemaVersion);
        Assert.Equal(expected, store.Current.SpeechModel);
        Assert.Equal("custom", store.Current.LlmModel);
        Assert.Empty(store.Current.LlmFallbackModels);
        Assert.Contains("\"SchemaVersion\": 6", await File.ReadAllTextAsync(path));

        await store.UpdateAsync(s => s.SpeechModel = AppSettings.SpeechModelPro);
        var reloaded = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        Assert.Equal(AppSettings.SpeechModelPro, reloaded.Current.SpeechModel);
    }

    [Fact]
    public async Task Schema_v1_settings_migrate_to_the_current_models()
    {
        Directory.CreateDirectory(_migrationDir);
        var path = Path.Combine(_migrationDir, "settings.json");
        await File.WriteAllTextAsync(path, "{ \"SchemaVersion\": 1, \"LlmModel\": \"gemini-2.5-flash-lite\", \"LlmFallbackModels\": [\"gemini-2.5-flash\"], \"HotkeyMode\": \"Hold\" }");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        Assert.Equal(6, store.Current.SchemaVersion);
        Assert.Equal(AppSettings.DefaultLlmModel, store.Current.LlmModel);
        Assert.Equal(AppSettings.DefaultLlmBaseUrl, store.Current.LlmBaseUrl);
        Assert.Equal("gpt-6-luna", store.Current.LlmModel);
        Assert.Equal("claude-haiku-5-5", Assert.Single(store.Current.LlmFallbackModels));
        Assert.Equal(FlowBarMode.Full, store.Current.FlowBarMode);

        // Written back at once, so the next start does not migrate the old file again.
        Assert.Contains("\"SchemaVersion\": 6", await File.ReadAllTextAsync(path));
        Directory.Delete(_migrationDir, recursive: true);
    }

    [Fact]
    public async Task Schema_v3_settings_move_cleanup_from_groq_to_current_models()
    {
        Directory.CreateDirectory(_migrationDir);
        var path = Path.Combine(_migrationDir, "settings.json");
        await File.WriteAllTextAsync(path, "{ \"SchemaVersion\": 3, \"GroqApiKeyProtected\": \"old\", \"LlmBaseUrl\": \"https://api.groq.com/openai/v1/\", \"LlmModel\": \"openai/gpt-oss-120b\", \"LlmFallbackModels\": [\"qwen/qwen3.8-27b\"], \"DefaultTone\": \"Formal\" }");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        Assert.Equal(6, store.Current.SchemaVersion);
        Assert.Equal("https://api.anthropic.com", store.Current.LlmBaseUrl);
        Assert.Equal("gpt-6-luna", store.Current.LlmModel);
        Assert.Equal("claude-haiku-5-5", Assert.Single(store.Current.LlmFallbackModels));
        Assert.False(store.Current.HasAnthropicKey);
        Assert.Equal(Tone.Formal, store.Current.DefaultTone);
        Assert.DoesNotContain("groq", await File.ReadAllTextAsync(path), StringComparison.OrdinalIgnoreCase);
        Directory.Delete(_migrationDir, recursive: true);
    }

    [Theory]
    [InlineData("\"ShowFlowBar\": false", FlowBarMode.Hidden)]
    [InlineData("\"ShowFlowBar\": true", FlowBarMode.Full)]
    public async Task Schema_v1_show_flow_bar_maps_to_flow_bar_mode(string legacy, FlowBarMode expected)
    {
        Directory.CreateDirectory(_migrationDir);
        var path = Path.Combine(_migrationDir, "settings.json");
        await File.WriteAllTextAsync(path, "{ \"SchemaVersion\": 1, " + legacy + " }");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        Assert.Equal(expected, store.Current.FlowBarMode);
        Directory.Delete(_migrationDir, recursive: true);
    }

    [Fact]
    public async Task Schema_v4_custom_primary_keeps_its_empty_fallback_list()
    {
        Directory.CreateDirectory(_migrationDir);
        var path = Path.Combine(_migrationDir, "settings.json");
        await File.WriteAllTextAsync(path, "{ \"SchemaVersion\": 4, \"LlmModel\": \"claude-sonnet-5-5\", \"FlowBarMode\": \"Minimal\", \"ShowFlowBar\": false }");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        Assert.Equal("claude-sonnet-5-5", store.Current.LlmModel);
        Assert.Empty(store.Current.LlmFallbackModels);
        Assert.Equal(FlowBarMode.Minimal, store.Current.FlowBarMode);
        Directory.Delete(_migrationDir, recursive: true);
    }

    [Fact]
    public async Task Schema_v4_default_changes_once_and_preserves_protected_keys()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        await File.WriteAllTextAsync(path, """
            { "SchemaVersion": 4, "LlmModel": "claude-haiku-5-5", "LlmFallbackModels": [],
              "AnthropicApiKeyProtected": "protected" }
            """);
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        Assert.Equal(6, store.Current.SchemaVersion);
        Assert.Equal("gpt-6-luna", store.Current.LlmModel);
        Assert.Equal("claude-haiku-5-5", Assert.Single(store.Current.LlmFallbackModels));
        Assert.Equal("protected", store.Current.AnthropicApiKeyProtected);
        Assert.False(store.Current.HasOpenAiKey);
        await store.UpdateAsync(s =>
        {
            s.OpenAiApiKeyProtected = "second-protected";
            s.LlmModel = AppSettings.DefaultFallbackModel;
            s.LlmFallbackModels = [];
        });

        var reloaded = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        Assert.Equal("claude-haiku-5-5", reloaded.Current.LlmModel);
        Assert.Empty(reloaded.Current.LlmFallbackModels);
        Assert.Equal("second-protected", reloaded.Current.OpenAiApiKeyProtected);
    }

    [Theory]
    [InlineData("https://proxy.example", "")]
    [InlineData("https://api.anthropic.com", "custom")]
    public async Task Schema_v4_custom_endpoint_or_fallback_preserves_the_chain(string endpoint, string fallback)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "settings.json");
        var draft = new AppSettings
        {
            SchemaVersion = 4,
            LlmBaseUrl = endpoint,
            LlmModel = "claude-haiku-5-5",
            LlmFallbackModels = fallback.Length == 0 ? [] : [fallback],
        };
        await new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance).SaveAsync(draft);
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);
        Assert.Equal(6, store.Current.SchemaVersion);
        Assert.Equal(draft.LlmModel, store.Current.LlmModel);
        Assert.Equal(draft.LlmFallbackModels, store.Current.LlmFallbackModels);
        Assert.Equal(endpoint, store.Current.LlmBaseUrl);
    }

    [Fact]
    public async Task Schema_v2_seeded_app_rules_are_removed_and_user_rules_kept()
    {
        Directory.CreateDirectory(_migrationDir);
        var path = Path.Combine(_migrationDir, "settings.json");
        // As 0.2 wrote it: seeded rules (OUTLOOK's tone and level altered by "remember style", which still counts as
        // a seed), seeded rules the user customised (paste mode, hint, switched off), and one the user added.
        await File.WriteAllTextAsync(path, """
            { "SchemaVersion": 2, "AppRules": [
              { "ProcessGlob": "OUTLOOK", "Tone": "Casual", "Level": "High", "Hint": "This is an email.", "Enabled": true },
              { "UrlHost": "mail.google.com", "Tone": "Formal", "Level": "Medium", "Hint": "This is an email.", "Enabled": true },
              { "ProcessGlob": "ms-teams", "Tone": "Casual", "Level": "Light", "Hint": "This is a chat message.", "Enabled": true },
              { "ProcessGlob": "WINWORD", "Tone": "Formal", "Level": "Medium", "PasteMode": "CtrlShiftV", "Hint": "This is a document.", "Enabled": true },
              { "ProcessGlob": "slack", "Tone": "Casual", "Level": "Light", "Hint": "Keep it short.", "Enabled": true },
              { "ProcessGlob": "Code", "Tone": "Neutral", "Level": "None", "Hint": "This is a code editor.", "Enabled": false },
              { "ProcessGlob": "notepad", "Tone": "Formal", "Enabled": true }
            ] }
            """);
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        Assert.Equal(6, store.Current.SchemaVersion);
        Assert.Equal(["WINWORD", "slack", "Code", "notepad"], store.Current.AppRules.Select(r => r.ProcessGlob));
        Assert.Equal(Tone.Formal, store.Current.AppRules[^1].Tone);
        Directory.Delete(_migrationDir, recursive: true);
    }

    [Fact]
    public async Task Schema_v3_rules_are_not_migrated_again()
    {
        Directory.CreateDirectory(_migrationDir);
        var path = Path.Combine(_migrationDir, "settings.json");
        await File.WriteAllTextAsync(path, "{ \"SchemaVersion\": 3, \"AppRules\": [ { \"ProcessGlob\": \"OUTLOOK\", \"Tone\": \"Formal\", \"Enabled\": true } ] }");
        var store = new JsonSettingsStore(path, NullLogger<JsonSettingsStore>.Instance);

        // Added back by the user after the migration: it stays.
        Assert.Equal("OUTLOOK", Assert.Single(store.Current.AppRules).ProcessGlob);
        Directory.Delete(_migrationDir, recursive: true);
    }

    private readonly string _migrationDir = Path.Combine(Path.GetTempPath(), "DictationAppTests", Guid.NewGuid().ToString("N"));
}

public class CostEstimatorTests
{
    [Fact]
    public void Estimates_streaming_and_llm_costs()
    {
        Assert.Equal(0.0075m, CostEstimator.SttCost("universal-3-5-pro", TimeSpan.FromMinutes(1)));
        Assert.Equal(0.0025m, CostEstimator.SttCost("universal-streaming", TimeSpan.FromMinutes(1)));
        Assert.Equal(0.00015m, CostEstimator.LlmCost("claude-haiku-5-5", 1000, 100));
        Assert.Equal(0m, CostEstimator.LlmCost("unknown-model", 1000, 100));
        Assert.Equal(0m, CostEstimator.LlmCost(null, 1000, 100));
    }

    [Fact]
    public void Retention_policies_map_to_spans()
    {
        Assert.Equal(TimeSpan.FromHours(24), RetentionPolicy.Hours24.ToTimeSpan());
        Assert.Equal(TimeSpan.FromDays(14), RetentionPolicy.Days14.ToTimeSpan());
        Assert.Null(RetentionPolicy.Forever.ToTimeSpan());
    }
}
