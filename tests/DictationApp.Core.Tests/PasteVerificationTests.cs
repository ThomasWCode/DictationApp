using DictationApp.Core.Insertion;
using Microsoft.Extensions.Time.Testing;

namespace DictationApp.Core.Tests;

public class PasteVerificationTests
{
    [Fact]
    public async Task Confirmation_returns_on_the_first_verified_read()
    {
        var clock = new FakeTimeProvider();
        var attempts = 0;
        var confirmation = PasteVerification.WaitForConfirmationAsync("text", "", () => false, () =>
        {
            attempts++;
            return "text";
        }, CancellationToken.None, clock);

        clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.True(await confirmation.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task A_copy_during_readback_prevents_restoration()
    {
        var clock = new FakeTimeProvider();
        var changed = false;
        var confirmation = PasteVerification.WaitForConfirmationAsync("text", "", () => changed, () =>
        {
            changed = true;
            return "text";
        }, CancellationToken.None, clock);

        clock.Advance(TimeSpan.FromMilliseconds(20));
        Assert.False(await confirmation.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task An_unreadable_target_keeps_the_clipboard_for_a_slow_paste()
    {
        var clock = new FakeTimeProvider();
        var confirmation = PasteVerification.WaitForConfirmationAsync("text", null, () => false,
            () => throw new InvalidOperationException(), CancellationToken.None, clock);
        clock.Advance(TimeSpan.FromMilliseconds(349));
        Assert.False(confirmation.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(await confirmation.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData("See you on Tuesday.", "Hi. ", "day.", true)]
    [InlineData("See you on Tuesday.", "Hi. ", "ay.￼", true)]   // a rich editor's paragraph object after the text
    [InlineData("First item\n- second", "", "cond", true)]      // line breaks turned into paragraphs
    [InlineData("Ok", "", "Ok", true)]
    [InlineData("Ok", "Ok", "OkOk", true)]
    [InlineData("See you on Tuesday.", "Hi. ", "abc", false)]   // the caret is somewhere else
    [InlineData("See you on Tuesday.", "", "", false)]          // an empty field: nothing arrived
    [InlineData("See you on Tuesday.", "Hi. ", null, false)]    // the control does not say, or focus moved
    [InlineData("See you on Tuesday.", null, "day.", false)]    // nothing to compare with
    [InlineData("That was the day.", "A good day.", "A good day.", false)] // ignored, though it ends the same way
    [InlineData("Ok", "Ok", "Ok", false)]
    public void A_paste_is_confirmed_only_by_a_change_that_ends_with_the_pasted_text(string pasted, string? before, string? after, bool confirmed)
    {
        Assert.Equal(confirmed, PasteVerification.LooksPasted(pasted, before, after));
    }
}
