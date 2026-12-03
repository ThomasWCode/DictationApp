using DictationApp.Core.Insertion;
using DictationApp.Core.Settings;

namespace DictationApp.Core.Abstractions;

public enum ArrowDirection
{
    Up,
    Down,
    Left,
    Right,
}

/// <summary>How a press of the chord ended, classified by the hotkey service from the physical key times.</summary>
public enum ChordRelease
{
    /// <summary>A hold was released, or a hands-free dictation was stopped: finish the dictation and insert it.</summary>
    Hold,

    /// <summary>A lone press shorter than the tap threshold that no second tap followed: cancel the dictation.</summary>
    Tap,

    /// <summary>
    /// A hold released within <see cref="HotkeyTiming.ShortenWindow"/> of a Tab press: finish the dictation and insert it
    /// shortened (the cleanup cuts what speaking added and keeps every detail; the phone's →| button).
    /// </summary>
    Shorten,
}

public static class HotkeyTiming
{
    /// <summary>After Tab is pressed while the chord is held, a release within this time finishes the dictation shortened.</summary>
    public static readonly TimeSpan ShortenWindow = TimeSpan.FromSeconds(2);
}

/// <summary>
/// Global hotkey source. Events are raised on a background thread and must not block.
/// Holding the chord dictates until release; two quick taps start a hands-free dictation that the next
/// press of the chord stops. While the chord is physically held, arrow keys and Escape are swallowed so
/// that OS shortcuts such as Win+Ctrl+Left (switch virtual desktop) do not fire mid-dictation; Tab then asks for the
/// dictation to be shortened, if the chord is let go within two seconds.
/// </summary>
public interface IHotkeyService
{
    event Action? ChordDown;

    /// <summary>
    /// The press that raised <see cref="ChordDown"/> ended. The classification comes from the physical key times, so it
    /// does not depend on how long the dictation's start-up work took.
    /// </summary>
    event Action<ChordRelease>? ChordUp;

    event Action? EscapePressed;

    event Action<ArrowDirection>? ArrowPressed;

    /// <summary>
    /// Tab went down while the chord was held (and was swallowed): a release within <see cref="HotkeyTiming.ShortenWindow"/>
    /// finishes the dictation shortened (<see cref="ChordRelease.Shorten"/>). Raised so the bar can say so meanwhile.
    /// </summary>
    event Action? ShortenPressed;

    /// <summary>
    /// A key that reaches the app went down in the window given (the foreground window), and what it leaves before the
    /// caret: a character (with the character itself when the keyboard layout says which), Backspace, a space or a line
    /// break (Enter, Shift+Enter or Ctrl+Enter: a new line, or a message sent). Keys whose effect the key alone does not
    /// tell (Tab, which usually moves the focus, the arrows, Delete, shortcuts with Ctrl, Alt or Win, Enter with Alt or Win
    /// among them, function keys) raise nothing, nor do modifiers, the chord, keys swallowed while the chord is held and
    /// injected keys.
    /// </summary>
    event Action<nint, TypedKey, char?>? KeyTyped;

    bool IsChordHeld { get; }

    /// <summary>When false the hook keeps running but no events are raised (tray "Pause hotkey").</summary>
    bool Enabled { get; set; }

    void Configure(HotkeyChord chord);
}
