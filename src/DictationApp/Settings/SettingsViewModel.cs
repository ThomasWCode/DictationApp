using System.Collections.ObjectModel;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.Dictionary;
using DictationApp.Core.History;
using DictationApp.Core.Rules;
using DictationApp.Core.Settings;
using DictationApp.Core.Session;
using DictationApp.Windows.Audio;
using DictationApp.Windows.Startup;
using Microsoft.Extensions.Logging;

namespace DictationApp.Settings;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly ISettingsStore _store;
    private readonly ISecretStore _secrets;
    private readonly IHttpClientFactory _http;
    private readonly IAudioCaptureFactory _captures;
    private readonly HistoryMaintenance _maintenance;
    private readonly LlmPostProcessor _llm;
    private readonly DictationOrchestrator _orchestrator;
    private readonly WavPlayer _player;
    private readonly Shell _shell;
    private readonly ILogger<SettingsViewModel> _logger;
    private readonly SettingsEditTracker _edits = new();
    private IAudioCapture? _micTest;

    // General
    [ObservableProperty] private FlowBarMode _flowBarMode;
    [ObservableProperty] private bool _autostart;
    [ObservableProperty] private bool _checkForUpdates;
    [ObservableProperty] private string _gitHubToken = string.Empty;
    [ObservableProperty] private bool _hasGitHubToken;
    [ObservableProperty] private int _maxDictationMinutes;
    [ObservableProperty] private string _languageCodes = string.Empty;

    // API
    [ObservableProperty] private string _apiKey = string.Empty;
    [ObservableProperty] private bool _hasStoredKey;
    [ObservableProperty] private string _anthropicApiKey = string.Empty;
    [ObservableProperty] private bool _hasAnthropicKey;
    [ObservableProperty] private string _speechModel = AppSettings.SpeechModelPro;
    [ObservableProperty] private string _llmBaseUrl = AppSettings.DefaultLlmBaseUrl;
    [ObservableProperty] private string _llmModel = AppSettings.DefaultLlmModel;
    [ObservableProperty] private string _llmFallbackModels = string.Empty;
    [ObservableProperty] private string _testKeyStatus = string.Empty;
    [ObservableProperty] private bool _testingKey;

    // Hotkey
    [ObservableProperty] private string _hotkeyText = HotkeyChord.Default.ToString();
    [ObservableProperty] private bool _acceptInjectedKeys;
    [ObservableProperty] private string _hotkeyError = string.Empty;

    // Audio
    [ObservableProperty] private string? _selectedMicrophoneId;
    [ObservableProperty] private float _micLevel;
    [ObservableProperty] private bool _micTestRunning;
    [ObservableProperty] private string _micTestStatus = string.Empty;

    // Style
    [ObservableProperty] private Tone _defaultTone;
    [ObservableProperty] private CleanupLevel _defaultCleanupLevel;
    [ObservableProperty] private bool _rememberStyleChanges;

    // Dictionary
    [ObservableProperty] private string _newTerm = string.Empty;
    [ObservableProperty] private DictionaryTerm? _selectedTerm;
    [ObservableProperty] private string _replacements = string.Empty;
    private string _savedReplacements = string.Empty;

    // Rules
    [ObservableProperty] private AppRule? _selectedRule;
    [ObservableProperty] private string _previewProcess = "WhatsApp";
    [ObservableProperty] private string _previewUrl = string.Empty;
    [ObservableProperty] private string _previewInput = "By the way, see you tomorrow.";
    [ObservableProperty] private string _previewResult = string.Empty;

    // History & privacy
    [ObservableProperty] private bool _storeAudio;
    [ObservableProperty] private bool _keepMicrophoneReady;
    [ObservableProperty] private bool _keepMicrophoneListening;
    [ObservableProperty] private RetentionPolicy _historyRetention;
    [ObservableProperty] private RetentionPolicy _audioRetention;
    [ObservableProperty] private string _historyStatus = string.Empty;

    public SettingsViewModel(
        ISettingsStore store,
        ISecretStore secrets,
        IHttpClientFactory http,
        IAudioCaptureFactory captures,
        HistoryMaintenance maintenance,
        DictationOrchestrator orchestrator,
        LlmPostProcessor llm,
        WavPlayer player,
        Shell shell,
        ILogger<SettingsViewModel> logger)
    {
        _orchestrator = orchestrator;
        _llm = llm;
        _store = store;
        _secrets = secrets;
        _http = http;
        _captures = captures;
        _maintenance = maintenance;
        _player = player;
        _shell = shell;
        _logger = logger;
        Microphones = new ObservableCollection<AudioDeviceInfo>(AudioDeviceEnumerator.ListCaptureDevices());
        Microphones.Insert(0, new AudioDeviceInfo(string.Empty, "Default communications device", false));
        Load(store.Current);
        _store.Changed += OnStoreChanged;
    }

    public event Action? RequestClose;

    public ObservableCollection<AudioDeviceInfo> Microphones { get; }

    public ObservableCollection<DictionaryTerm> Dictionary { get; } = [];

    public ObservableCollection<AppRule> AppRules { get; } = [];

    public IReadOnlyList<string> SpeechModels { get; } =
        [AppSettings.SpeechModelPro, AppSettings.SpeechModelStandard, AppSettings.SpeechModelAgent, AppSettings.SpeechModelAgentManual];

    public IReadOnlyList<Tone> Tones { get; } = Enum.GetValues<Tone>();

    public IReadOnlyList<CleanupLevel> Levels { get; } = Enum.GetValues<CleanupLevel>();

    public IReadOnlyList<PasteMode> PasteModes { get; } = Enum.GetValues<PasteMode>();

    public IReadOnlyList<FlowBarMode> FlowBarModes { get; } = Enum.GetValues<FlowBarMode>();

    public IReadOnlyList<RetentionPolicy> RetentionPolicies { get; } = Enum.GetValues<RetentionPolicy>();

    public string SettingsPath => _store.FilePath;

    private void Load(AppSettings s)
    {
        FlowBarMode = s.FlowBarMode;
        HasGitHubToken = Decrypts(s.GitHubTokenProtected);
        Autostart = global::DictationApp.Windows.Startup.Autostart.IsEnabled() || s.Autostart;
        CheckForUpdates = s.CheckForUpdates;
        MaxDictationMinutes = s.MaxDictationMinutes;
        LanguageCodes = s.LanguageCodes ?? string.Empty;
        HasStoredKey = Decrypts(s.ApiKeyProtected);
        HasAnthropicKey = Decrypts(s.AnthropicApiKeyProtected);
        SpeechModel = s.SpeechModel;
        LlmBaseUrl = s.LlmBaseUrl;
        LlmModel = s.LlmModel;
        LlmFallbackModels = string.Join(", ", s.LlmFallbackModels);
        HotkeyText = s.Hotkey;
        AcceptInjectedKeys = s.AcceptInjectedKeys;
        SelectedMicrophoneId = s.MicrophoneDeviceId ?? string.Empty;
        DefaultTone = s.DefaultTone;
        DefaultCleanupLevel = s.DefaultCleanupLevel;
        RememberStyleChanges = s.RememberStyleChanges;
        StoreAudio = s.StoreAudio;
        KeepMicrophoneReady = s.KeepMicrophoneReady;
        KeepMicrophoneListening = s.KeepMicrophoneListening;
        HistoryRetention = s.HistoryRetention;
        AudioRetention = s.AudioRetention;
        Replacements = _savedReplacements = s.Replacements;
        Dictionary.Clear();
        foreach (var t in s.Dictionary.OrderByDescending(t => t.Starred).ThenBy(t => t.Term))
        {
            Dictionary.Add(t.Clone());
        }

        AppRules.Clear();
        foreach (var r in s.AppRules)
        {
            AppRules.Add(r.Clone());
        }

        _edits.Reset(s, Dictionary, AppRules);
    }

    /// <summary>
    /// A stored key counts only when it can be decrypted: one protected for another Windows user or PC (a copied data
    /// folder) is shown as missing, so it is entered again instead of failing at every dictation.
    /// </summary>
    private bool Decrypts(string? protectedValue) => !string.IsNullOrEmpty(protectedValue) && _secrets.Unprotect(protectedValue) is not null;

    /// <summary>Stops following changes made elsewhere; called when the window closes.</summary>
    public void Detach() => _store.Changed -= OnStoreChanged;

    /// <summary>
    /// Settings changed elsewhere while the window is open: "Correct last dictation" added terms, a remembered tone or
    /// level changed the defaults, a dictation updated use counts. The window shows new terms, and new defaults where the
    /// user has not changed them here, so it does not look as if a correction failed. Save merges either way.
    /// </summary>
    private void OnStoreChanged(AppSettings latest) => Application.Current?.Dispatcher.BeginInvoke(() =>
    {
        foreach (var term in latest.Dictionary)
        {
            if (Dictionary.Any(t => string.Equals(t.Term.Trim(), term.Term.Trim(), StringComparison.OrdinalIgnoreCase)) || _edits.Knows(term.Term))
            {
                continue;
            }

            var copy = term.Clone();
            Dictionary.Insert(0, copy);
            _edits.Track(copy);
        }

        if (DefaultTone == _edits.Tone)
        {
            DefaultTone = latest.DefaultTone;
        }

        if (DefaultCleanupLevel == _edits.Level)
        {
            DefaultCleanupLevel = latest.DefaultCleanupLevel;
        }

        _edits.TrackStyle(latest.DefaultTone, latest.DefaultCleanupLevel);
        if (latest.Replacements != _savedReplacements && CorrectionPairs.IsValid(Replacements))
        {
            Replacements = CorrectionPairs.ApplyEdits(_savedReplacements, Replacements, latest.Replacements);
            _savedReplacements = latest.Replacements;
        }
    });

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (!CorrectionPairs.IsValid(Replacements) || AppRules.Any(r => !CorrectionPairs.IsValid(r.Replacements)))
        {
            MessageBox.Show("Check Dictionary and App rules. Use one correction per line in the form misheard => intended.", "DictationApp");
            return;
        }

        if (AppRules.Any(r => string.IsNullOrWhiteSpace(r.ProcessGlob) == string.IsNullOrWhiteSpace(r.UrlHost)))
        {
            MessageBox.Show("Enter either a process name or a URL host in each app rule. Use separate rows for different targets.", "DictationApp");
            return;
        }

        if (!HotkeyChord.TryParse(HotkeyText, out var chord))
        {
            HotkeyError = "Unrecognised hotkey. Use names such as Ctrl+Win, Ctrl+Alt, F8 or CapsLock.";
            return;
        }

        HotkeyError = string.Empty;
        StopMicTest();
        var key = ApiKey.Trim();
        var anthropicKey = AnthropicApiKey.Trim();
        var gitHubToken = GitHubToken.Trim();

        // Only what was changed here is merged into the latest settings: terms added by a correction, a remembered
        // style change or updated use counts, made while this window was open, are kept.
        var edits = _edits.Diff(DefaultTone, DefaultCleanupLevel, chord.ToString(), Dictionary.ToList(), AppRules.ToList());
        try
        {
            await _store.UpdateAsync(s =>
            {
                s.FlowBarMode = FlowBarMode;
                if (gitHubToken.Length > 0)
                {
                    s.GitHubTokenProtected = _secrets.Protect(gitHubToken);
                }

                s.Autostart = Autostart;
                s.CheckForUpdates = CheckForUpdates;
                s.MaxDictationMinutes = Math.Clamp(MaxDictationMinutes, 1, 180);
                s.LanguageCodes = string.IsNullOrWhiteSpace(LanguageCodes) ? null : LanguageCodes.Trim();
                if (key.Length > 0)
                {
                    s.ApiKeyProtected = _secrets.Protect(key);
                }

                if (anthropicKey.Length > 0)
                {
                    s.AnthropicApiKeyProtected = _secrets.Protect(anthropicKey);
                }

                s.SpeechModel = SpeechModel;
                s.LlmBaseUrl = string.IsNullOrWhiteSpace(LlmBaseUrl) ? AppSettings.DefaultLlmBaseUrl : LlmBaseUrl.Trim();
                s.LlmModel = string.IsNullOrWhiteSpace(LlmModel) ? AppSettings.DefaultLlmModel : LlmModel.Trim();
                s.LlmFallbackModels = LlmFallbackModels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                s.AcceptInjectedKeys = AcceptInjectedKeys;
                s.MicrophoneDeviceId = string.IsNullOrEmpty(SelectedMicrophoneId) ? null : SelectedMicrophoneId;
                s.RememberStyleChanges = RememberStyleChanges;
                s.StoreAudio = StoreAudio;
                s.KeepMicrophoneReady = KeepMicrophoneReady;
                s.KeepMicrophoneListening = KeepMicrophoneListening;
                s.HistoryRetention = HistoryRetention;
                s.AudioRetention = AudioRetention;
                s.Replacements = CorrectionPairs.ApplyEdits(_savedReplacements, Replacements, s.Replacements);
                edits.ApplyTo(s); // default tone and level, hotkey, dictionary terms and app rules
            });

            try
            {
                global::DictationApp.Windows.Startup.Autostart.Set(Autostart, Environment.ProcessPath ?? string.Empty);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not update autostart");
            }

            ApiKey = string.Empty;
            AnthropicApiKey = string.Empty;
            GitHubToken = string.Empty;
            HasStoredKey = Decrypts(_store.Current.ApiKeyProtected);
            HasAnthropicKey = Decrypts(_store.Current.AnthropicApiKeyProtected);
            HasGitHubToken = Decrypts(_store.Current.GitHubTokenProtected);
            RequestClose?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Saving settings failed");
            MessageBox.Show("Could not save settings: " + ex.Message, "DictationApp", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        StopMicTest();
        RequestClose?.Invoke();
    }

    [RelayCommand]
    private async Task TestKeyAsync()
    {
        var key = ApiKey.Trim();
        if (key.Length == 0 && HasStoredKey)
        {
            key = _secrets.Unprotect(_store.Current.ApiKeyProtected!) ?? string.Empty;
        }

        if (key.Length == 0)
        {
            key = Environment.GetEnvironmentVariable(SettingsApiKeyProvider.EnvironmentVariable)?.Trim() ?? string.Empty;
        }

        var anthropicKey = AnthropicApiKey.Trim();
        if (anthropicKey.Length == 0 && HasAnthropicKey)
        {
            anthropicKey = _secrets.Unprotect(_store.Current.AnthropicApiKeyProtected!) ?? string.Empty;
        }

        if (anthropicKey.Length == 0)
        {
            anthropicKey = Environment.GetEnvironmentVariable(SettingsApiKeyProvider.LlmEnvironmentVariable)?.Trim() ?? string.Empty;
        }

        if (key.Length == 0 && anthropicKey.Length == 0)
        {
            TestKeyStatus = "Enter at least one key first.";
            return;
        }

        TestingKey = true;
        TestKeyStatus = "Testing…";
        var parts = new List<string>();
        try
        {
            using var client = _http.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(15);

            // 1. AssemblyAI streaming: a short-lived token proves the key is valid for transcription.
            if (key.Length == 0)
            {
                parts.Add("AssemblyAI: no key (transcription will not work).");
            }
            else
            {
                using var tokenReq = new HttpRequestMessage(HttpMethod.Get, "https://streaming.assemblyai.com/v3/token?expires_in_seconds=60");
                tokenReq.Headers.Authorization = new AuthenticationHeaderValue(key);
                using var tokenResp = await client.SendAsync(tokenReq);
                parts.Add(tokenResp.IsSuccessStatusCode ? "AssemblyAI: OK." : $"AssemblyAI: rejected (HTTP {(int)tokenResp.StatusCode}).");
            }

            // 2. Anthropic: a tiny message to every model of the chain proves the key and each model together, so a
            // fallback that would fail (retired, not allowed for the key) is found now rather than mid-dictation. The saved
            // cleanup endpoint is used as typed, saved or not.
            if (anthropicKey.Length == 0)
            {
                parts.Add("Anthropic: no key (only local formatting is available).");
            }
            else
            {
                var primary = string.IsNullOrWhiteSpace(LlmModel) ? AppSettings.DefaultLlmModel : LlmModel.Trim();
                var chain = new[] { primary }
                    .Concat(LlmFallbackModels.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var results = new List<string>();
                foreach (var model in chain)
                {
                    var (status, text) = await _llm.ProbeAsync(anthropicKey, model, CancellationToken.None, LlmBaseUrl);
                    results.Add(status == 200 ? $"{model} OK" : $"{model}: {text}");
                    if (status == 401)
                    {
                        break; // the key itself is rejected: every other model would say the same
                    }
                }

                parts.Add("Anthropic: " + string.Join("; ", results) + ".");
            }

            TestKeyStatus = string.Join(" ", parts);
        }
        catch (Exception ex)
        {
            TestKeyStatus = string.Join(" ", parts) + " Test failed: " + ex.Message;
        }
        finally
        {
            TestingKey = false;
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    [RelayCommand]
    private void UseDefaultChord() => HotkeyText = HotkeyChord.Default.ToString();

    [RelayCommand]
    private void UseAlternativeChord() => HotkeyText = HotkeyChord.Alternative.ToString();

    [RelayCommand]
    private void TestMicrophone()
    {
        if (MicTestRunning)
        {
            StopMicTest();
            return;
        }

        try
        {
            _micTest = _captures.CreateMicrophone(string.IsNullOrEmpty(SelectedMicrophoneId) ? null : SelectedMicrophoneId);
            var maxPeak = 0f;
            _micTest.FrameCaptured += frame =>
            {
                maxPeak = Math.Max(maxPeak, frame.Peak);
                Application.Current?.Dispatcher.BeginInvoke(() =>
                {
                    MicLevel = frame.Peak;
                    MicTestStatus = maxPeak < 0.001f ? "Listening… no signal yet" : $"Peak {maxPeak:P0}";
                });
            };
            _micTest.Faulted += ex => Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                MicTestStatus = "Microphone error: " + ex.Message;
                StopMicTest();
            });
            _micTest.Start();
            MicTestRunning = true;
            MicTestStatus = "Listening…";
        }
        catch (Exception ex)
        {
            MicTestStatus = ex is MicrophoneAccessDeniedException
                ? "Blocked by Windows privacy settings (ms-settings:privacy-microphone)."
                : "Could not start: " + ex.Message;
            StopMicTest();
        }
    }

    public void StopMicTest()
    {
        _micTest?.Dispose();
        _micTest = null;
        MicTestRunning = false;
        MicLevel = 0;
    }

    [RelayCommand]
    private void AddTerm()
    {
        var term = NewTerm.Trim();
        if (term.Length == 0 || term.Length > DictionaryTerm.MaxLength)
        {
            return;
        }

        if (Dictionary.Any(t => string.Equals(t.Term, term, StringComparison.OrdinalIgnoreCase)))
        {
            NewTerm = string.Empty;
            return;
        }

        Dictionary.Insert(0, new DictionaryTerm { Term = term, AddedAt = DateTimeOffset.UtcNow });
        NewTerm = string.Empty;
    }

    [RelayCommand]
    private void RemoveTerm(DictionaryTerm? term)
    {
        if (term is not null)
        {
            Dictionary.Remove(term);
        }
    }

    [RelayCommand]
    private void AddRule()
    {
        // Unset values inherit the process rule or Style defaults.
        var rule = new AppRule();
        AppRules.Add(rule);
        SelectedRule = rule;
    }

    partial void OnSelectedRuleChanged(AppRule? value) => RefreshPreviewTarget();

    public void RefreshPreviewTarget()
    {
        PreviewResult = "";
        if (SelectedRule is not { } value)
        {
            return;
        }

        var process = value.ProcessGlob?.Replace("*", "").Replace("?", "x");
        PreviewProcess = string.IsNullOrWhiteSpace(process) ? "chrome" : process;
        PreviewUrl = value.UrlHost ?? "";
    }

    [RelayCommand]
    private void Preview()
    {
        var context = ForegroundContext.Unknown with { ProcessName = PreviewProcess.Trim(), Url = PreviewUrl.Trim() };
        var rule = AppRulesResolver.Resolve(context, AppRules, DefaultTone, DefaultCleanupLevel, _store.Current.PasteMode);
        var request = new PostProcessRequest(rule.Level, rule.Tone, KeytermsSelector.Select(Dictionary), context.ProcessName,
            context.Url, rule.Hint, Concise: rule.Concise, RuleShortening: rule.Concise, Fast: rule.Fast, Acronyms: rule.Acronyms, ClipWords: rule.ClipWords,
            OmitPeriod: rule.OmitPeriod, Replacements: CorrectionPairs.Merge(Replacements, rule.Replacements));
        static string State(bool enabled) => enabled ? "on" : "off";
        PreviewResult = $"{rule.MatchedBy} · {rule.Tone} · {rule.Level} · {rule.PasteMode}\n" +
            $"Acronyms {State(rule.Acronyms)} · Clip words {State(rule.ClipWords)} · Omit period {State(rule.OmitPeriod)} · " +
            $"Concise {State(rule.Concise)} · Fast {State(rule.Fast)}\n" + WritingRules.Format(PreviewInput, request);
    }

    [RelayCommand]
    private void RemoveRule(AppRule? rule)
    {
        if (rule is not null)
        {
            AppRules.Remove(rule);
        }
    }

    [RelayCommand]
    private void ResetRules()
    {
        // The default is no rules at all: every app follows the Style defaults.
        AppRules.Clear();
    }

    /// <summary>
    /// Deletes everything History keeps: every record, every recording in the audio folder (including ones no record
    /// refers to, left by a crash or a failed save) and the logs. A recording still being written is kept and counted.
    /// </summary>
    [RelayCommand]
    private async Task DeleteAllHistoryAsync()
    {
        if (MessageBox.Show("Delete every dictation, every recording and the logs? This cannot be undone.", "DictationApp", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            _player.Stop(); // a recording being played in History cannot be deleted
            _orchestrator.CancelRetry(); // a running Retry must not stream and copy a deleted dictation
            var result = await _maintenance.DeleteAllAsync(CancellationToken.None);
            var kept = result.RecordingsKept + result.LogsKept;
            HistoryStatus = $"History cleared: {result.RecordingsRemoved} recordings and {result.LogsCleared} log files removed."
                + (kept > 0 ? $" {kept} files in use were kept." : string.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Delete all history failed");
            HistoryStatus = "Could not clear history: " + ex.Message;
        }
    }

    [RelayCommand]
    private void OpenDataFolder() => _shell.OpenDataFolder();
}
