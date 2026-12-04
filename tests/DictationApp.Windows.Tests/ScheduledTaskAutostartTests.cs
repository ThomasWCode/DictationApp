using System.Xml.Linq;
using DictationApp.Windows.Startup;

namespace DictationApp.Windows.Tests;

public class ScheduledTaskAutostartTests
{
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    private static XElement Task(string user = @"PC\someone", string exe = @"C:\Users\someone\AppData\Local\DictationApp\current\DictationApp.exe") =>
        XDocument.Parse(ScheduledTaskAutostart.BuildXml(user, exe)).Root!;

    private static string Value(XElement task, params string[] path) =>
        path.Aggregate(task, (e, name) => e.Element(Ns + name)!).Value;

    [Fact]
    public void Starts_the_app_minimised_at_the_users_own_logon_without_elevation()
    {
        var task = Task();
        Assert.Equal(@"PC\someone", Value(task, "Triggers", "LogonTrigger", "UserId"));
        Assert.Equal(@"PC\someone", Value(task, "Principals", "Principal", "UserId"));
        Assert.Equal("InteractiveToken", Value(task, "Principals", "Principal", "LogonType"));
        Assert.Equal("LeastPrivilege", Value(task, "Principals", "Principal", "RunLevel"));
        Assert.Equal(@"C:\Users\someone\AppData\Local\DictationApp\current\DictationApp.exe", Value(task, "Actions", "Exec", "Command"));
        Assert.Equal("--minimized", Value(task, "Actions", "Exec", "Arguments"));
        Assert.Equal(@"C:\Users\someone\AppData\Local\DictationApp\current", Value(task, "Actions", "Exec", "WorkingDirectory"));
        Assert.Null(task.Element(Ns + "Triggers")!.Element(Ns + "LogonTrigger")!.Element(Ns + "Delay"));
    }

    [Fact]
    public void Overrides_the_task_defaults_that_would_stop_or_slow_a_tray_app()
    {
        var task = Task();

        // Defaults: killed after 72 hours, not started or stopped on battery, below-normal priority (7).
        Assert.Equal("PT0S", Value(task, "Settings", "ExecutionTimeLimit"));
        Assert.Equal("false", Value(task, "Settings", "DisallowStartIfOnBatteries"));
        Assert.Equal("false", Value(task, "Settings", "StopIfGoingOnBatteries"));
        Assert.Equal("5", Value(task, "Settings", "Priority"));
        Assert.Equal("IgnoreNew", Value(task, "Settings", "MultipleInstancesPolicy"));
    }

    [Fact]
    public void Paths_and_names_with_xml_characters_are_escaped()
    {
        var task = Task(@"PC\a&b", @"C:\the user's <apps>\DictationApp.exe");
        Assert.Equal(@"PC\a&b", Value(task, "Principals", "Principal", "UserId"));
        Assert.Equal(@"C:\the user's <apps>\DictationApp.exe", Value(task, "Actions", "Exec", "Command"));
    }
}
