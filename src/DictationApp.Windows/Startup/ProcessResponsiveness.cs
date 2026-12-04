using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DictationApp.Windows.Startup;

/// <summary>
/// Keeps the app out of Windows' Efficiency mode (EcoQoS) and Idle priority.
/// <para>
/// Found on the user's laptop (2026-12-03): the app ran in Efficiency mode (execution speed throttled, priority class
/// Idle) about 0.3 s after each start, because H.NotifyIcon's <c>ForceCreate</c> turns it on by default (now turned
/// off in <c>TrayIcon</c>). At Idle priority on throttled cores, any other load can delay the keyboard hook and the
/// microphone thread, and a low-level hook that answers late is skipped by Windows, so the press is lost. This also
/// tells Windows never to throttle the process by its own choice, as a latency-sensitive app should.
/// </para>
/// </summary>
public static class ProcessResponsiveness
{
    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint PowerThrottlingExecutionSpeed = 0x1;

    /// <summary>Opts out of execution-speed throttling and lifts an Idle or below-normal priority to Normal.</summary>
    /// <returns>What it changed, for the log; null when nothing needed changing.</returns>
    public static string? Ensure()
    {
        var changes = new List<string>();
        var state = new PowerThrottlingState { Version = PowerThrottlingCurrentVersion };
        var self = GetCurrentProcess();
        var size = Marshal.SizeOf<PowerThrottlingState>();
        var throttled = GetProcessInformation(self, ProcessPowerThrottling, ref state, size)
            && (state.ControlMask & PowerThrottlingExecutionSpeed) != 0
            && (state.StateMask & PowerThrottlingExecutionSpeed) != 0;

        // ControlMask set with StateMask clear means "never throttle": the system stops choosing for the process.
        var optOut = new PowerThrottlingState { Version = PowerThrottlingCurrentVersion, ControlMask = PowerThrottlingExecutionSpeed, StateMask = 0 };
        if (SetProcessInformation(self, ProcessPowerThrottling, ref optOut, size) && throttled)
        {
            changes.Add("left Efficiency mode");
        }

        using var process = Process.GetCurrentProcess();
        if (process.PriorityClass is ProcessPriorityClass.Idle or ProcessPriorityClass.BelowNormal)
        {
            var was = process.PriorityClass;
            process.PriorityClass = ProcessPriorityClass.Normal;
            changes.Add($"priority {was} -> Normal");
        }

        return changes.Count == 0 ? null : string.Join(", ", changes);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(nint process, int informationClass, ref PowerThrottlingState information, int size);
}
