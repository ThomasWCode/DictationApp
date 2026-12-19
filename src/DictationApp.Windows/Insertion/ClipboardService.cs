using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using DictationApp.Core.Abstractions;
using DictationApp.Windows.Native;
using Microsoft.Extensions.Logging;

namespace DictationApp.Windows.Insertion;

internal sealed record ClipboardSnapshot(Dictionary<uint, byte[]> Data, uint Sequence);

/// <summary>
/// All clipboard access runs on a fresh STA thread (WPF's Clipboard requires STA) with retries, because
/// another process may briefly hold the clipboard open and the Win32 call then fails with
/// CLIPBRD_E_CANT_OPEN.
/// </summary>
public sealed class ClipboardService : IClipboard
{
    // These formats all use movable global memory. Bitmap and metafile handles cannot be copied as bytes.
    private static readonly string[] RoundTripFormats =
    [
        DataFormats.UnicodeText, DataFormats.Text, DataFormats.Html, DataFormats.Rtf, DataFormats.Dib, DataFormats.FileDrop,
        DataFormats.Locale, "PNG",
    ];

    private readonly ILogger<ClipboardService> _logger;

    public ClipboardService(ILogger<ClipboardService> logger)
    {
        _logger = logger;
    }

    public Task SetTextAsync(string text, CancellationToken ct = default) =>
        RunStaAsync(() =>
        {
            Retry(() => Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), copy: true));
            return true;
        }, ct);

    public Task<string?> GetTextAsync(CancellationToken ct = default) =>
        RunStaAsync(() => Retry(() => Clipboard.ContainsText() ? Clipboard.GetText() : null), ct);

    // The sequence comparison and the write have to share one native clipboard lock. WPF's SetDataObject
    // acquires its own lock, so another copy could otherwise land during a retry and be silently overwritten.
    internal Task<ClipboardSnapshot> PreparePasteAsync(string text, CancellationToken ct)
    {
        var initial = NativeMethods.GetClipboardSequenceNumber();
        return RunStaAsync(() =>
        {
            var data = new Dictionary<uint, byte[]>();
            using var owner = ClipboardOwner();
            WithClipboard(owner.Handle, () =>
            {
                if (initial != NativeMethods.GetClipboardSequenceNumber())
                {
                    throw new InvalidOperationException("The clipboard changed before the paste.");
                }

                foreach (var name in RoundTripFormats)
                {
                    var format = (uint)DataFormats.GetDataFormat(name).Id;
                    if (!IsClipboardFormatAvailable(format))
                    {
                        continue;
                    }

                    var handle = GetClipboardData(format);
                    var size = checked((int)GlobalSize(handle));
                    var source = GlobalLock(handle);
                    if (source == 0)
                    {
                        throw new InvalidOperationException($"Could not preserve clipboard format {name}.");
                    }

                    try
                    {
                        var bytes = new byte[size];
                        Marshal.Copy(source, bytes, 0, size);
                        data.Add(format, bytes);
                    }
                    finally
                    {
                        GlobalUnlock(handle);
                    }
                }

                if (data.Count == 0 && CountClipboardFormats() != 0)
                {
                    throw new InvalidOperationException("The previous clipboard format cannot be restored.");
                }

                ct.ThrowIfCancellationRequested();
                Replace(TextData(text));
            });

            // Windows may add synthesised formats when the lock closes. Read the sequence afterwards and
            // check ownership while this unique, short-lived window still exists.
            var sequence = NativeMethods.GetClipboardSequenceNumber();
            if (GetClipboardOwner() != owner.Handle)
            {
                throw new InvalidOperationException("The clipboard changed before the paste.");
            }

            return new ClipboardSnapshot(data, sequence);
        }, ct);
    }

    internal Task RestoreAsync(ClipboardSnapshot snapshot, string? fallbackText, CancellationToken ct) =>
        RunStaAsync(() =>
        {
            using var owner = ClipboardOwner();
            WithClipboard(owner.Handle, () =>
            {
                if (NativeMethods.GetClipboardSequenceNumber() == snapshot.Sequence)
                {
                    Replace(fallbackText is null ? snapshot.Data : TextData(fallbackText));
                }
                else
                {
                    _logger.LogInformation("The clipboard changed after paste, leaving it alone");
                }
            });
            return true;
        }, ct);

    private static HwndSource ClipboardOwner() => new(new HwndSourceParameters("Clipboard")
    {
        ParentWindow = -3, // HWND_MESSAGE
        WindowStyle = 0,
    });

    private static Dictionary<uint, byte[]> TextData(string text) => new()
    {
        [13] = Encoding.Unicode.GetBytes(text + '\0'), // CF_UNICODETEXT
    };

    private static void WithClipboard(nint owner, Action work)
    {
        Retry(() =>
        {
            if (!OpenClipboard(owner))
            {
                throw new ExternalException("Clipboard unavailable.");
            }
        });
        try
        {
            work();
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static void Replace(Dictionary<uint, byte[]> data)
    {
        var handles = new Dictionary<uint, nint>();
        try
        {
            // Allocate everything before emptying the clipboard.
            foreach (var (format, bytes) in data)
            {
                var handle = GlobalAlloc(2, (nuint)bytes.Length); // GMEM_MOVEABLE
                handles.Add(format, handle);
                var target = GlobalLock(handle);
                if (target == 0)
                {
                    throw new Win32Exception();
                }

                try
                {
                    Marshal.Copy(bytes, 0, target, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(handle);
                }
            }

            if (!EmptyClipboard())
            {
                throw new Win32Exception();
            }

            foreach (var (format, handle) in handles)
            {
                if (SetClipboardData(format, handle) == 0)
                {
                    throw new Win32Exception();
                }

                handles.Remove(format); // Windows owns the handle now
            }
        }
        finally
        {
            foreach (var handle in handles.Values)
            {
                GlobalFree(handle);
            }
        }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern int CountClipboardFormats();
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint handle);
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);

    private static T Retry<T>(Func<T> action)
    {
        Exception? last = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                return action();
            }
            catch (Exception ex) when (ex is COMException or ExternalException)
            {
                last = ex;
                Thread.Sleep(20 + attempt * 10);
            }
        }

        throw last ?? new InvalidOperationException("Clipboard unavailable");
    }

    private static void Retry(Action action) => Retry(() =>
    {
        action();
        return true;
    });

    private static Task<T> RunStaAsync<T>(Func<T> work, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                if (ct.IsCancellationRequested)
                {
                    tcs.TrySetCanceled(ct);
                    return;
                }

                tcs.TrySetResult(work());
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        })
        { IsBackground = true, Name = "ClipboardSTA" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }
}
