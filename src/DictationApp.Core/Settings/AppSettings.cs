using System.Text.Json.Serialization;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.Dictionary;
using DictationApp.Core.History;
using DictationApp.Core.Rules;

namespace DictationApp.Core.Settings;

/// <summary>How much of the overlay to show while dictating.</summary>
public enum FlowBarMode
{
    /// <summary>State, live transcript, level meter and tone/level chips.</summary>
    Full,

    /// <summary>A tiny pill with only the microphone level.</summary>
    Minimal,

    /// <summary>No overlay at all.</summary>
    Hidden,
}

/// <summary>Everything the user can configure. Serialised to <c>%LOCALAPPDATA%\ThomasWCode\DictationApp\settings.json</c>.</summary>
public sealed class AppSettings
{
    public const string SpeechModelPro = "universal-3-5-pro";
    public const string SpeechModelStandard = "universal-streaming";
    public const string SpeechModelAgent = "assemblyai-stt-3-7-realtime-agent";
    public const string SpeechModelAgentManual = SpeechModelAgent + ":manual";
    public const string DefaultLlmBaseUrl = "https://api.anthropic.com";
    public const string DefaultLlmModel = "gpt-6-luna";
    public const string DefaultFallbackModel = "claude-haiku-5-5";

    public static bool IsOpenAiModel(string model) => string.Equals(model.Trim(), DefaultLlmModel, StringComparison.OrdinalIgnoreCase);

    public int SchemaVersion { get; set; } = 6;

    /// <summary>AssemblyAI key (transcription). DPAPI-protected, base64. Never the plaintext key.</summary>
    public string? ApiKeyProtected { get; set; }

    /// <summary>OpenAI key (cleanup and tone). DPAPI-protected, base64.</summary>
    public string? OpenAiApiKeyProtected { get; set; }

    /// <summary>Anthropic key (cleanup and tone). DPAPI-protected, base64.</summary>
    public string? AnthropicApiKeyProtected { get; set; }

    /// <summary>Optional GitHub token so the updater can read releases of a private repository. DPAPI-protected.</summary>
    public string? GitHubTokenProtected { get; set; }

    public string SpeechModel { get; set; } = SpeechModelAgentManual;

    /// <summary>Chord text such as "Ctrl+Win". Parsed by <see cref="HotkeyChord.Parse"/>.</summary>
    public string Hotkey { get; set; } = HotkeyChord.Default.ToString();

    /// <summary>WASAPI device ID, or null for the default communications device.</summary>
    public string? MicrophoneDeviceId { get; set; }

    public Tone DefaultTone { get; set; } = Tone.Neutral;

    public CleanupLevel DefaultCleanupLevel { get; set; } = CleanupLevel.Light;

    /// <summary>Anthropic API base URL (the Messages API is under it).</summary>
    public string LlmBaseUrl { get; set; } = DefaultLlmBaseUrl;

    public string LlmModel { get; set; } = DefaultLlmModel;

    /// <summary>Tried in order when the primary model is unavailable.</summary>
    public List<string> LlmFallbackModels { get; set; } = [DefaultFallbackModel];

    public bool StoreAudio { get; set; } = true;

    public RetentionPolicy HistoryRetention { get; set; } = RetentionPolicy.Days14;

    public RetentionPolicy AudioRetention { get; set; } = RetentionPolicy.Days14;

    /// <summary>Start with Windows. Installed builds register the Run key themselves when this is true.</summary>
    public bool Autostart { get; set; } = true;

    /// <summary>
    /// When true, changing the tone or cleanup level during a dictation (arrow keys or chips) is remembered:
    /// it updates the app rule that matched, or the global defaults when no rule matched.
    /// </summary>
    public bool RememberStyleChanges { get; set; } = true;

    public PasteMode PasteMode { get; set; } = PasteMode.CtrlV;

    /// <summary>
    /// Keep the microphone initialised between dictations so recording starts the moment the hotkey is pressed.
    /// Windows only shows the microphone as in use while a dictation records.
    /// </summary>
    public bool KeepMicrophoneReady { get; set; } = true;

    /// <summary>
    /// Keep the microphone running (not just initialised) for an hour after each dictation and after the app starts,
    /// so a DSP microphone has no power-up delay and the moment before the press is caught too. Shared mode: other apps
    /// can still use the microphone, but Windows shows it as in use meanwhile. Needs <see cref="KeepMicrophoneReady"/>.
    /// </summary>
    public bool KeepMicrophoneListening { get; set; }

    public int MaxDictationMinutes { get; set; } = 20;

    public FlowBarMode FlowBarMode { get; set; } = FlowBarMode.Full;

    public bool CheckForUpdates { get; set; } = true;

    public bool FirstRunCompleted { get; set; }

    /// <summary>Comma-separated language codes for the streaming session, or null for auto/English.</summary>
    public string? LanguageCodes { get; set; }

    /// <summary>Debug: treat injected key events (SendInput from other processes) as real. Off by default.</summary>
    public bool AcceptInjectedKeys { get; set; }

    public List<DictionaryTerm> Dictionary { get; set; } = [];

    public string Replacements { get; set; } = string.Empty;

    /// <summary>Per-app overrides. Empty by default: every app follows the Style defaults until the user adds one.</summary>
    public List<AppRule> AppRules { get; set; } = [];

    [JsonIgnore]
    public HotkeyChord HotkeyChord => HotkeyChord.TryParse(Hotkey, out var chord) ? chord : HotkeyChord.Default;

    [JsonIgnore]
    public bool HasApiKey => !string.IsNullOrEmpty(ApiKeyProtected);

    [JsonIgnore]
    public bool HasOpenAiKey => !string.IsNullOrEmpty(OpenAiApiKeyProtected);

    [JsonIgnore]
    public bool HasAnthropicKey => !string.IsNullOrEmpty(AnthropicApiKeyProtected);

    [JsonIgnore]
    public bool HasGitHubToken => !string.IsNullOrEmpty(GitHubTokenProtected);

    [JsonIgnore]
    public TimeSpan MaxDictationDuration => TimeSpan.FromMinutes(Math.Clamp(MaxDictationMinutes, 1, 180));

    public AppSettings Clone()
    {
        var copy = (AppSettings)MemberwiseClone();
        copy.LlmFallbackModels = [.. LlmFallbackModels];
        copy.Dictionary = Dictionary.Select(d => d.Clone()).ToList();
        copy.AppRules = AppRules.Select(r => r.Clone()).ToList();
        return copy;
    }
}
