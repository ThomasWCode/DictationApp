using DictationApp.Windows.Audio;

namespace DictationApp.Windows.Tests;

public class WarmMicrophoneTests
{
    [Theory]
    [InlineData(null, false, true)]
    [InlineData("chosen", true, true)] // the chosen microphone is not connected: the default stands in for it
    [InlineData("chosen", false, false)]
    public void A_default_or_stand_in_microphone_follows_a_change_of_the_Windows_default(string? requestedId, bool isFallback, bool follows) =>
        Assert.Equal(follows, WarmMicrophone.FollowsDefault(requestedId, isFallback));

    [Fact]
    public void The_pre_roll_holds_what_came_so_far_until_it_fills()
    {
        var ring = new PreRollBuffer(8);
        ring.Add([1, 2, 3, 9], 3);
        Assert.Equal([1, 2, 3], ring.ToArray());
        Assert.Empty(new PreRollBuffer(8).ToArray());
    }

    [Fact]
    public void The_pre_roll_keeps_the_newest_bytes_oldest_first_across_the_wrap()
    {
        var ring = new PreRollBuffer(5);
        ring.Add([1, 2, 3], 3);
        ring.Add([4, 5, 6, 7], 4);
        Assert.Equal([3, 4, 5, 6, 7], ring.ToArray());

        // A packet bigger than the buffer: only its tail is kept.
        ring.Add([10, 11, 12, 13, 14, 15, 16], 7);
        Assert.Equal([12, 13, 14, 15, 16], ring.ToArray());

        // Exactly full lands back at the start.
        ring.Add([20, 21, 22, 23, 24], 5);
        Assert.Equal([20, 21, 22, 23, 24], ring.ToArray());
    }
}
