using DictationApp.Core.Abstractions;
using DictationApp.Core.Insertion;
using DictationApp.Core.Settings;
using DictationApp.Windows.Native;
using Microsoft.Extensions.Logging;

namespace DictationApp.Windows.Insertion;

/// <summary>
/// Inserts text by pasting: snapshot clipboard → set our text → release held modifiers → bring the target to the
/// front and check it is there → read the characters before the caret → Ctrl+V (or Ctrl+Shift+V), checking Windows
/// accepted every keystroke → wait for the target to read the clipboard → read the characters before the caret again
/// → restore the snapshot. We never type character by character: paste is atomic, respects the target's own undo, and
/// handles thousands of characters in one step.
/// <para>
/// Nothing is claimed that was not checked. When the target cannot be brought to the front or the keystrokes are
/// refused, no paste is sent and the text stays on the clipboard (CopiedOnly). When the paste was sent but the
/// characters before the caret cannot be read, or did not change to end with the pasted text (an app that exposes no
/// text, a browser page with no field focused, a field that ignored the paste), the text is left on the clipboard as
/// well instead of restoring the previous contents
/// (<see cref="InsertionResult.LeftOnClipboard"/>): unsure whether it landed, the user can still paste it. A restore
/// that fails after a delivered paste does not turn it into a failure.
/// </para>
/// </summary>
public sealed class ClipboardPasteInserter : ITextInserter
{
    private static readonly int[] ModifierKeys =
    [
        HotkeyChord.VkLControl, HotkeyChord.VkRControl, HotkeyChord.VkLShift, HotkeyChord.VkRShift,
        HotkeyChord.VkLAlt, HotkeyChord.VkRAlt, HotkeyChord.VkLWin, HotkeyChord.VkRWin,
    ];

    private readonly ClipboardService _clipboard;
    private readonly IForegroundContextProvider _foreground;
    private readonly ILogger<ClipboardPasteInserter> _logger;

    public ClipboardPasteInserter(ClipboardService clipboard, IForegroundContextProvider foreground, ILogger<ClipboardPasteInserter> logger)
    {
        _clipboard = clipboard;
        _foreground = foreground;
        _logger = logger;
    }

    public async Task<InsertionResult> InsertAsync(string text, ForegroundContext target, PasteMode pasteMode, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new InsertionResult(InsertionOutcome.Inserted);
        }

        ClipboardSnapshot snapshot;
        try
        {
            snapshot = await _clipboard.PreparePasteAsync(text, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Paste insertion failed");
            return new InsertionResult(InsertionOutcome.Failed, ex.Message, PreserveClipboard: true);
        }

        bool Changed() => NativeMethods.GetClipboardSequenceNumber() != snapshot.Sequence;

        async Task<InsertionResult> UnconfirmedAsync(string reason, bool sent = false)
        {
            if (Changed())
            {
                return sent ? new InsertionResult(InsertionOutcome.Inserted, PreserveClipboard: true)
                    : new InsertionResult(InsertionOutcome.Failed, "The clipboard changed before the paste.", PreserveClipboard: true);
            }

            if (char.IsWhiteSpace(text[0]))
            {
                try
                {
                    await _clipboard.RestoreAsync(snapshot, text.TrimStart(), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not remove the joining whitespace from the clipboard");
                }
            }

            return new InsertionResult(sent ? InsertionOutcome.Inserted : InsertionOutcome.CopiedOnly, reason,
                LeftOnClipboard: sent, PreserveClipboard: true);
        }

        var app = string.IsNullOrEmpty(target.ProcessName) ? "the app" : target.ProcessName;
        var expected = target.WindowHandle != 0 ? target.WindowHandle : NativeMethods.GetForegroundWindow();
        if (expected == 0 || !NativeMethods.IsWindow(expected))
        {
            _logger.LogInformation("Paste target window is gone; text left on the clipboard");
            return await UnconfirmedAsync($"{app} was closed, text copied").ConfigureAwait(false);
        }

        var releasedModifiers = ReleaseHeldModifiers();
        var switchingFocus = NativeMethods.GetForegroundWindow() != expected;
        if (!EnsureForeground(expected, app))
        {
            return await UnconfirmedAsync($"Could not bring {app} to the front, text copied").ConfigureAwait(false);
        }

        if (releasedModifiers || switchingFocus)
        {
            await Task.Delay(30, ct).ConfigureAwait(false);
        }

        // The paste is confirmed only when this changes to end with the pasted text: text that already ends the same
        // way must not pass for a paste the target ignored.
        var beforePaste = _foreground.ReadTextBeforeCaret(target with { WindowHandle = expected });
        if (NativeMethods.GetForegroundWindow() != expected)
        {
            _logger.LogInformation("Focus left {Process} just before the paste; text left on the clipboard", app);
            return await UnconfirmedAsync($"Focus left {app} before the paste, text copied").ConfigureAwait(false);
        }

        if (Changed())
        {
            return new InsertionResult(InsertionOutcome.Failed, "The clipboard changed before the paste.", PreserveClipboard: true);
        }

        if (!SendPaste(pasteMode))
        {
            ReleaseHeldModifiers(); // a partial Ctrl+V may have left Ctrl or Shift down
            _logger.LogInformation("Windows blocked the paste keystrokes for {Process}; text left on the clipboard", app);
            return await UnconfirmedAsync($"Windows blocked the paste into {app}, text copied").ConfigureAwait(false);
        }

        try
        {
            var confirmed = await PasteVerification.WaitForConfirmationAsync(text, beforePaste, Changed,
                () => _foreground.ReadTextBeforeCaret(target with { WindowHandle = expected }), ct).ConfigureAwait(false);
            if (confirmed)
            {
                await _clipboard.RestoreAsync(snapshot, null, ct).ConfigureAwait(false);
                return new InsertionResult(InsertionOutcome.Inserted);
            }

            _logger.LogInformation("Paste into {Process} could not be confirmed", app);
            return await UnconfirmedAsync($"Could not confirm the paste into {app}. Text also copied.", sent: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The paste was delivered; only putting the previous clipboard back failed.
            _logger.LogWarning(ex, "Pasted, but the previous clipboard could not be restored");
            return new InsertionResult(InsertionOutcome.Inserted, "The previous clipboard contents could not be restored", LeftOnClipboard: true, PreserveClipboard: true);
        }
    }

    /// <summary>The user is still lifting fingers off the chord; a held Ctrl or Win would corrupt Ctrl+V.</summary>
    public static bool ReleaseHeldModifiers()
    {
        var ups = new List<NativeMethods.INPUT>();
        foreach (var vk in ModifierKeys)
        {
            if (NativeMethods.IsKeyDown(vk))
            {
                ups.Add(NativeMethods.KeyInput((ushort)vk, up: true));
            }
        }

        if (ups.Count > 0)
        {
            SendPasteKeys([.. ups]);
            Thread.Sleep(15);
        }

        return ups.Count > 0;
    }

    /// <summary>Sends the paste chord; false when Windows injected fewer keystrokes than asked (UIPI, secure desktop).</summary>
    public static bool SendPaste(PasteMode mode)
    {
        var inputs = mode == PasteMode.CtrlShiftV
            ?
            [
                NativeMethods.KeyInput(HotkeyChord.VkLControl, false),
                NativeMethods.KeyInput(HotkeyChord.VkLShift, false),
                NativeMethods.KeyInput((ushort)'V', false),
                NativeMethods.KeyInput((ushort)'V', true),
                NativeMethods.KeyInput(HotkeyChord.VkLShift, true),
                NativeMethods.KeyInput(HotkeyChord.VkLControl, true),
            ]
            : new[]
            {
                NativeMethods.KeyInput(HotkeyChord.VkLControl, false),
                NativeMethods.KeyInput((ushort)'V', false),
                NativeMethods.KeyInput((ushort)'V', true),
                NativeMethods.KeyInput(HotkeyChord.VkLControl, true),
            };
        return SendPasteKeys(inputs);
    }

    private static bool SendPasteKeys(NativeMethods.INPUT[] inputs)
    {
        // The low-level hook recognises our own events even when automation keys are accepted.
        for (var i = 0; i < inputs.Length; i++)
        {
            inputs[i].u.ki.dwExtraInfo = 0x44504354;
        }

        return NativeMethods.SendKeys(inputs) == inputs.Length;
    }

    /// <summary>True when <paramref name="hwnd"/> is the foreground window afterwards (Windows may refuse to switch).</summary>
    private bool EnsureForeground(nint hwnd, string app)
    {
        if (NativeMethods.GetForegroundWindow() == hwnd)
        {
            return true;
        }

        // The Flow bar or a toast may have been clicked; bring the original window back before pasting.
        var foreground = NativeMethods.GetForegroundWindow();
        var ourThread = NativeMethods.GetCurrentThreadId();
        var fgThread = NativeMethods.GetWindowThreadProcessId(foreground, out _);
        var attached = fgThread != 0 && fgThread != ourThread && NativeMethods.AttachThreadInput(ourThread, fgThread, true);
        try
        {
            if (NativeMethods.IsIconic(hwnd))
            {
                NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
            }

            NativeMethods.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached)
            {
                NativeMethods.AttachThreadInput(ourThread, fgThread, false);
            }
        }

        // SetForegroundWindow's own result is not trusted: what counts is whether the window is in front now.
        var ok = NativeMethods.GetForegroundWindow() == hwnd;
        if (!ok)
        {
            _logger.LogInformation("Windows refused to bring {Process} to the front; text left on the clipboard", app);
        }

        return ok;
    }
}
