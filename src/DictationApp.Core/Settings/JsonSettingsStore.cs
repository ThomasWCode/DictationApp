using System.Text.Json;
using System.Text.Json.Serialization;
using DictationApp.Core.Rules;
using Microsoft.Extensions.Logging;

namespace DictationApp.Core.Settings;

/// <summary>
/// JSON file store with atomic, durable writes (write a temp file, flush it to the disk, then replace). A corrupt file
/// is moved aside and defaults are used, so a bad edit never bricks the app.
/// </summary>
public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private readonly ILogger<JsonSettingsStore> _logger;
    private const int MoveAttempts = 6;

    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonSettingsStore(string filePath, ILogger<JsonSettingsStore> logger)
    {
        FilePath = filePath;
        _logger = logger;
        Current = Load();
    }

    public AppSettings Current { get; private set; }

    public string FilePath { get; }

    public event Action<AppSettings>? Changed;

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteAsync(settings, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(settings);
    }

    /// <summary>
    /// Read-modify-write under the gate: the copy is taken after any concurrent update has been written, so two
    /// updates racing (a remembered style change and a dictionary use count, say) can never overwrite each other.
    /// </summary>
    public async Task UpdateAsync(Action<AppSettings> mutate, CancellationToken ct = default)
    {
        AppSettings copy;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            copy = Current.Clone();
            mutate(copy);
            await WriteAsync(copy, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke(copy);
    }

    private async Task WriteAsync(AppSettings settings, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = FilePath + ".tmp";
        var json = JsonSerializer.SerializeToUtf8Bytes(settings, Options);

        // Flushed to the disk before it replaces the old file: after a power cut or a crash the rename could otherwise
        // reach the disk before the data, leaving an empty or partial settings.json (keys, dictionary and rules lost).
        await using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
        {
            await stream.WriteAsync(json, ct).ConfigureAwait(false);
            stream.Flush(flushToDisk: true);
        }

        // Replacing a file that was written moments ago can be refused while another process (antivirus, the search
        // indexer) still has it open; saves in quick succession hit that, so retry briefly before giving up.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Move(tmp, FilePath, overwrite: true);
                break;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < MoveAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(15 * attempt), ct).ConfigureAwait(false);
            }
        }

        Current = settings;
    }

    /// <summary>
    /// Older files used different model defaults. Check the original fields before applying new defaults.
    /// </summary>
    private AppSettings Migrate(AppSettings settings, JsonElement raw)
    {
        if (settings.SchemaVersion < 2)
        {
            settings.LlmBaseUrl = AppSettings.DefaultLlmBaseUrl;
            settings.LlmModel = AppSettings.DefaultLlmModel;
            settings.LlmFallbackModels = new AppSettings().LlmFallbackModels;
            if (raw.ValueKind == JsonValueKind.Object
                && raw.TryGetProperty("ShowFlowBar", out var showFlowBar)
                && showFlowBar.ValueKind == JsonValueKind.False)
            {
                settings.FlowBarMode = FlowBarMode.Hidden;
            }

            settings.SchemaVersion = 2;
            _logger.LogInformation("Migrated settings to schema v2 (Groq cleanup models, Flow bar mode {Mode})", settings.FlowBarMode);
        }

        // Schema 3: app rules start empty and every app follows the Style defaults. The rules earlier versions
        // seeded (Outlook formal, Teams casual, ...) are removed, including ones whose tone or level "Remember tone
        // and cleanup changes" altered on its own. A seeded rule whose paste mode, hint or on/off state the user
        // changed is kept, as is every rule for another app.
        if (settings.SchemaVersion < 3)
        {
            var before = settings.AppRules.Count;
            settings.AppRules = settings.AppRules.Where(r => !LegacyAppRules.IsUnmodifiedSeed(r)).ToList();
            settings.SchemaVersion = 3;
            _logger.LogInformation("Migrated settings to schema v3: removed {Removed} seeded app rules, kept {Kept}", before - settings.AppRules.Count, settings.AppRules.Count);
        }

        // Schema 4: cleanup moved from Groq to Anthropic. Groq's endpoint and model names mean nothing to the new API, so
        // they are replaced by the defaults; the Groq key goes with its member.
        if (settings.SchemaVersion < 4)
        {
            settings.LlmBaseUrl = AppSettings.DefaultLlmBaseUrl;
            settings.LlmModel = AppSettings.DefaultFallbackModel;
            settings.LlmFallbackModels = [];
            settings.SchemaVersion = 4;
            _logger.LogInformation("Migrated settings to schema v4: cleanup endpoint and models reset for Anthropic");
        }

        if (settings.SchemaVersion == 4)
        {
            // Restore the v4 defaults for omitted fields before checking for a custom model, proxy or fallback.
            if (!raw.TryGetProperty(nameof(AppSettings.LlmModel), out _))
            {
                settings.LlmModel = AppSettings.DefaultFallbackModel;
            }

            if (!raw.TryGetProperty(nameof(AppSettings.LlmFallbackModels), out _))
            {
                settings.LlmFallbackModels = [];
            }

            if (settings.LlmModel == AppSettings.DefaultFallbackModel && settings.LlmFallbackModels.Count == 0 &&
                settings.LlmBaseUrl == AppSettings.DefaultLlmBaseUrl)
            {
                settings.LlmModel = AppSettings.DefaultLlmModel;
                settings.LlmFallbackModels = [AppSettings.DefaultFallbackModel];
            }

            settings.SchemaVersion = 5;
            _logger.LogInformation("Migrated settings to schema v5");
        }

        if (settings.SchemaVersion == 5)
        {
            if (settings.SpeechModel == AppSettings.SpeechModelPro)
            {
                settings.SpeechModel = AppSettings.SpeechModelAgentManual;
            }

            settings.SchemaVersion = 6;
            _logger.LogInformation("Migrated settings to schema v6");
        }

        return settings;
    }

    private AppSettings Load()
    {
        if (!File.Exists(FilePath))
        {
            return new AppSettings();
        }

        try
        {
            var json = File.ReadAllText(FilePath);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, Options);
            if (settings is null)
            {
                throw new JsonException("settings.json deserialised to null");
            }

            using var raw = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var loadedVersion = settings.SchemaVersion;
            var migrated = Migrate(settings, raw.RootElement);
            if (migrated.SchemaVersion != loadedVersion)
            {
                // Written back at once, like Android, rather than re-migrating the old file at every start until
                // something else happens to save.
                try
                {
                    WriteAsync(migrated, CancellationToken.None).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _logger.LogWarning(ex, "Could not write the migrated settings back; they will be migrated again next time");
                }
            }

            return migrated;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            var backup = FilePath + ".corrupt-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            _logger.LogError(ex, "settings.json is unreadable; moving it to {Backup} and using defaults", backup);
            try
            {
                File.Move(FilePath, backup, overwrite: true);
            }
            catch (IOException moveEx)
            {
                _logger.LogWarning(moveEx, "Could not move corrupt settings file");
            }

            return new AppSettings();
        }
    }
}
