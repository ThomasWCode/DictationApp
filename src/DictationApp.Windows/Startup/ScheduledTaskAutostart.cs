using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;

namespace DictationApp.Windows.Startup;

/// <summary>
/// A Task Scheduler task that starts the app as the user logs on. Per-user, no elevation needed (schtasks with an XML
/// definition whose logon trigger and principal are the current user).
/// <para>
/// Windows holds back Run-key programs after logon (16–31 s measured on the user's laptop), and a press before the
/// app was running did nothing. A logon task starts at once. Its defaults would harm a tray app, so the definition
/// sets them: no stop after 72 hours, no refusal to start or stop on battery, normal priority (a task runs below
/// normal by default), and a second start while it runs is ignored.
/// </para>
/// </summary>
public static class ScheduledTaskAutostart
{
    private static readonly TimeSpan SchtasksTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Task names are machine-wide, so the user's name keeps two accounts on one PC apart.</summary>
    public static string TaskName => "DictationApp autostart (" + Environment.UserName + ")";

    public static bool IsEnabled() => Schtasks("/Query", "/TN", TaskName).ExitCode == 0;

    /// <summary>True when the task exists and starts <paramref name="executablePath"/>.</summary>
    public static bool IsRegisteredFor(string executablePath)
    {
        var (code, output) = Schtasks("/Query", "/TN", TaskName, "/XML");
        return code == 0 && output.Contains("<Command>" + SecurityElement.Escape(executablePath) + "</Command>", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Creates (or replaces) the task, or deletes it. Returns false if schtasks refused.</summary>
    public static bool Set(bool enabled, string executablePath)
    {
        if (!enabled)
        {
            var (code, _) = Schtasks("/Delete", "/TN", TaskName, "/F");
            return code == 0 || !IsEnabled();
        }

        var file = Path.Combine(Path.GetTempPath(), "dictationapp-autostart-" + Environment.ProcessId + ".xml");
        try
        {
            File.WriteAllText(file, BuildXml(WindowsIdentity.GetCurrent().Name, executablePath), System.Text.Encoding.Unicode);
            return Schtasks("/Create", "/XML", file, "/TN", TaskName, "/F").ExitCode == 0;
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>The task definition (Task Scheduler schema 1.2).</summary>
    internal static string BuildXml(string userId, string executablePath)
    {
        var user = SecurityElement.Escape(userId);
        var command = SecurityElement.Escape(executablePath);
        var directory = SecurityElement.Escape(Path.GetDirectoryName(executablePath) ?? string.Empty);
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts DictationApp when you sign in to Windows. Turn it off in DictationApp's Settings › General.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{user}</UserId>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{user}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>LeastPrivilege</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>5</Priority>
                <Enabled>true</Enabled>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{command}</Command>
                  <Arguments>--minimized</Arguments>
                  <WorkingDirectory>{directory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static (int ExitCode, string Output) Schtasks(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "schtasks.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info);
        if (process is null)
        {
            return (-1, string.Empty);
        }

        var output = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(SchtasksTimeout))
        {
            process.Kill();
            return (-1, string.Empty);
        }

        return (process.ExitCode, output.Result);
    }
}

/// <summary>
/// Starts the app with Windows: through the logon task, which runs at once, or through the Run key if Task Scheduler
/// refuses (a policy that blocks it, say). Only one of the two is left in place.
/// </summary>
public static class Autostart
{
    public static bool IsEnabled() => ScheduledTaskAutostart.IsEnabled() || RunKeyAutostart.IsEnabled();

    /// <summary>Registers or removes autostart; returns how it starts now ("logon task", "Run key" or "off").</summary>
    public static string Set(bool enabled, string executablePath)
    {
        if (!enabled)
        {
            ScheduledTaskAutostart.Set(false, executablePath);
            RunKeyAutostart.Set(false, executablePath);
            return "off";
        }

        if (ScheduledTaskAutostart.Set(true, executablePath))
        {
            RunKeyAutostart.Set(false, executablePath);
            return "logon task";
        }

        RunKeyAutostart.Set(true, executablePath);
        return "Run key";
    }

    /// <summary>
    /// Keeps an installed build registered for itself at each start, changing nothing when the logon task already
    /// points here (a Task Scheduler call, ~100 ms; called off the UI thread).
    /// </summary>
    public static string Ensure(string executablePath)
    {
        if (ScheduledTaskAutostart.IsRegisteredFor(executablePath))
        {
            RunKeyAutostart.Set(false, executablePath); // an older version's entry
            return "logon task";
        }

        return Set(true, executablePath);
    }
}
