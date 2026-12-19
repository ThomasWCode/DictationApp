namespace DictationApp.Core.Abstractions;

/// <summary>Snapshot of where the user was when the chord went down.</summary>
public sealed record ForegroundContext(
    nint WindowHandle,
    int ProcessId,
    string ProcessName,
    string WindowTitle,
    string? Url,
    bool IsEditable,
    bool IsElevated,
    string EditableReason)
{
    public static ForegroundContext Unknown { get; } = new(0, 0, string.Empty, string.Empty, null, true, false, "unknown");

    /// <summary>Host part of <see cref="Url"/> in lower case, or null.</summary>
    public string? UrlHost
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Url))
            {
                return null;
            }

            var candidate = Url.Contains("://", StringComparison.Ordinal) ? Url : "https://" + Url;
            return Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ? uri.Host.ToLowerInvariant() : null;
        }
    }
}

public interface IForegroundContextProvider
{
    ForegroundContext Capture();

    /// <summary>
    /// The last few characters before the caret in the focused control of <paramref name="target"/>: "" at the start
    /// of a field or in an empty one, null when the control does not say or focus is no longer in that window (then
    /// the last insertion into the window decides the spacing).
    /// </summary>
    string? ReadTextBeforeCaret(ForegroundContext target) => null;
}

public enum PasteMode
{
    CtrlV,
    CtrlShiftV,
}

public enum InsertionOutcome
{
    Inserted,
    CopiedOnly,
    Failed,
}

/// <param name="Outcome">
/// Inserted: delivered into the target. CopiedOnly: not delivered, the text is on the clipboard for the user to paste.
/// Failed: not delivered and the clipboard could not be set either.
/// </param>
/// <param name="LeftOnClipboard">
/// Inserted, but the insertion could not be confirmed (or the previous clipboard could not be restored), so the text
/// was also left on the clipboard: unsure whether it landed, the user can still paste it.
/// </param>
/// <param name="PreserveClipboard">The inserter has handled the clipboard or another owner took it.</param>
public sealed record InsertionResult(InsertionOutcome Outcome, string? Reason = null, bool LeftOnClipboard = false, bool PreserveClipboard = false);

public interface ITextInserter
{
    Task<InsertionResult> InsertAsync(string text, ForegroundContext target, PasteMode pasteMode, CancellationToken ct);
}

public interface IClipboard
{
    Task SetTextAsync(string text, CancellationToken ct = default);

    Task<string?> GetTextAsync(CancellationToken ct = default);
}

public enum ToastKind
{
    Info,
    Success,
    Warning,
    Error,
}

public interface INotifier
{
    /// <param name="actionUri">Optional URI opened when the toast is clicked, e.g. <c>ms-settings:privacy-microphone</c>.</param>
    void Toast(string title, string message, ToastKind kind = ToastKind.Info, string? actionUri = null);
}

/// <summary>Reversible protection for secrets at rest (DPAPI on Windows).</summary>
public interface ISecretStore
{
    string Protect(string plaintext);

    /// <summary>Returns null when the value cannot be unprotected (different user, corrupt).</summary>
    string? Unprotect(string protectedValue);
}

public interface IApiKeyProvider
{
    /// <summary>AssemblyAI key for streaming transcription.</summary>
    string? GetApiKey();

    /// <summary>Anthropic key for cleanup and tone.</summary>
    string? GetLlmApiKey();

    /// <summary>OpenAI key for cleanup and tone. Optional for providers that only support Anthropic.</summary>
    string? GetOpenAiApiKey() => null;
}
