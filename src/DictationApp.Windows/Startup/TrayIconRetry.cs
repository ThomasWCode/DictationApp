namespace DictationApp.Windows.Startup;

/// <summary>
/// When to try the tray icon again after Windows refuses it.
/// <para>
/// Found on the user's laptop (2026-12-11): the logon task starts the app in the same second as Explorer, and 6 s
/// later the taskbar was not yet there to take the icon. H.NotifyIcon throws when Windows refuses an icon, and that
/// ended start-up with an error box. The app now starts without the icon, works from the hotkey, and adds the icon
/// when the taskbar takes it.
/// </para>
/// </summary>
public static class TrayIconRetry
{
    /// <summary>Failed attempts that are followed by another one a second later: the first half minute.</summary>
    public const int QuickAttempts = 30;

    /// <summary>Failed attempts in all before giving up: five minutes after the first.</summary>
    public const int MaxAttempts = 84;

    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Slow = TimeSpan.FromSeconds(5);

    /// <summary>The wait before the next attempt, or null to stop trying.</summary>
    /// <param name="failures">How many attempts have failed so far, this one included.</param>
    public static TimeSpan? DelayAfter(int failures) => failures switch
    {
        <= QuickAttempts => Quick,
        <= MaxAttempts => Slow,
        _ => null,
    };
}
