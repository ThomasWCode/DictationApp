using DictationApp.Windows.Startup;

namespace DictationApp.Windows.Tests;

public class TrayIconRetryTests
{
    [Fact]
    public void Tries_again_every_second_for_the_first_half_minute()
    {
        for (var failures = 1; failures <= 30; failures++)
        {
            Assert.Equal(TimeSpan.FromSeconds(1), TrayIconRetry.DelayAfter(failures));
        }
    }

    [Fact]
    public void Then_every_five_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(5), TrayIconRetry.DelayAfter(31));
        Assert.Equal(TimeSpan.FromSeconds(5), TrayIconRetry.DelayAfter(84));
    }

    [Fact]
    public void Gives_up_five_minutes_after_the_first_attempt()
    {
        var waited = TimeSpan.Zero;
        var failures = 1;
        while (TrayIconRetry.DelayAfter(failures) is { } delay)
        {
            waited += delay;
            failures++;
        }

        Assert.Equal(TimeSpan.FromMinutes(5), waited);
        Assert.Null(TrayIconRetry.DelayAfter(failures + 1));
    }
}
