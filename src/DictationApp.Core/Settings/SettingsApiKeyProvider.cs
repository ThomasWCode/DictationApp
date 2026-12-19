using DictationApp.Core.Abstractions;

namespace DictationApp.Core.Settings;

/// <summary>Resolves API keys from settings (DPAPI) with environment-variable fallbacks for CLI use.</summary>
public sealed class SettingsApiKeyProvider(ISettingsStore settings, ISecretStore secrets) : IApiKeyProvider
{
    public const string EnvironmentVariable = "ASSEMBLYAI_API_KEY";
    public const string LlmEnvironmentVariable = "CLAUDE_DICTATIONAPP_API_KEY";
    public const string OpenAiEnvironmentVariable = "DICTATIONAPP_OPENAI_API_KEY";

    internal Func<string, EnvironmentVariableTarget, string?> ReadEnvironment { get; init; } = Environment.GetEnvironmentVariable;

    public string? GetApiKey() => Resolve(settings.Current.ApiKeyProtected, EnvironmentVariable);

    public string? GetLlmApiKey() => Resolve(settings.Current.AnthropicApiKeyProtected, LlmEnvironmentVariable);

    public string? GetOpenAiApiKey() => Resolve(settings.Current.OpenAiApiKeyProtected, OpenAiEnvironmentVariable);

    private string? Resolve(string? protectedValue, string environmentVariable)
    {
        if (!string.IsNullOrEmpty(protectedValue))
        {
            var key = secrets.Unprotect(protectedValue);
            if (!string.IsNullOrWhiteSpace(key))
            {
                return key.Trim();
            }
        }

        // A running tray app can predate a change to either cleanup key.
        var env = environmentVariable is OpenAiEnvironmentVariable or LlmEnvironmentVariable
            ? ReadEnvironment(environmentVariable, EnvironmentVariableTarget.User)
            : null;
        if (string.IsNullOrWhiteSpace(env))
        {
            env = ReadEnvironment(environmentVariable, EnvironmentVariableTarget.Process);
        }

        return string.IsNullOrWhiteSpace(env) ? null : env.Trim();
    }
}
