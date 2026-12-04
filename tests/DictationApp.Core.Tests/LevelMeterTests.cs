using DictationApp.Core.Audio;

namespace DictationApp.Core.Tests;

/// <summary>The Flow bar's level bars: scaled to the speaking volume, still in a quiet room, and hard to throw off.</summary>
public class LevelMeterTests
{
    private static readonly float[] Syllables = [3f, 0f, -4f, 5f, -2f, -14f, 1f, -3f, 4f, -12f, 2f, -1f, -5f, 3f, -15f];
    private static readonly float[] Flutter = [0f, 2f, 1f, 3f, 0f, 1f, 2f];
    private const int RoomFrames = 5;
    private static readonly int SentenceFrames = Syllables.Length + RoomFrames;

    [Fact]
    public void The_same_speech_moves_the_bars_alike_at_any_microphone_volume()
    {
        // The same voice and room as a quiet microphone hears them, and 28 dB louder. The old fixed square-root scale
        // showed the quiet syllables at about a seventh of the bar's length.
        var quiet = Room(-58f, 10).Concat(Speak(-42f, -58f, 4)).ToList();
        var loud = Room(-30f, 10).Concat(Speak(-14f, -30f, 4)).ToList();
        var quietShown = Feed(new LevelMeter(), quiet);
        var loudShown = Feed(new LevelMeter(), loud);

        Assert.All(quietShown.Zip(loudShown), p => Assert.True(Math.Abs(p.First - p.Second) < 0.001f));
        var lastTwoSentences = quiet.Count - 2 * SentenceFrames;
        var syllables = Median(SyllablesOf(quiet.Skip(lastTwoSentences).ToList(), quietShown.Skip(lastTwoSentences).ToList(), -42f));
        Assert.True(syllables >= 0.6f, $"syllables fill most of the bars: {syllables}");
        Assert.All(quiet.Zip(quietShown).Where(p => p.First <= -55f), p => Assert.Equal(0f, p.Second));
    }

    [Fact]
    public void A_quiet_room_leaves_the_bars_still()
    {
        var meter = new LevelMeter();
        Feed(meter, Room(-55f, 10).Concat(Speak(-30f, -55f, 5)));
        Assert.All(Feed(meter, Room(-55f, 600)), h => Assert.Equal(0f, h));
    }

    [Fact]
    public void The_first_second_of_speech_sets_the_scale()
    {
        var heard = Room(-58f, 5).Concat(Sentence(-42f, -58f)).ToList();
        var shown = Feed(new LevelMeter(), heard);
        var syllables = Median(SyllablesOf(heard, shown, -42f));
        Assert.True(syllables >= 0.6f, $"the first sentence already fills the bars: {syllables}");
    }

    [Fact]
    public void A_click_before_the_first_words_does_not_set_the_scale()
    {
        // The chord's key clicks can reach the microphone, the first thing the meter hears above the room.
        var heard = Room(-58f, 5).Append(0f).Concat(Speak(-42f, -58f, 2)).ToList();
        var shown = Feed(new LevelMeter(), heard);
        var syllables = Median(SyllablesOf(heard.Skip(6).ToList(), shown.Skip(6).ToList(), -42f));
        Assert.True(syllables >= 0.4f, $"the first sentences still move the bars: {syllables}");
    }

    [Fact]
    public void A_long_sentence_without_a_pause_keeps_the_bars_moving()
    {
        // Three seconds of speech without a quiet frame is all the noise reading sees, and it takes the voice for noise.
        var meter = new LevelMeter();
        Feed(meter, Room(-58f, 10).Concat(Speak(-42f, -58f, 2)));
        float[] wobble = [3f, 0f, -4f, 5f, -2f, 1f, -3f, 4f, 2f, -1f];
        var unbroken = Enumerable.Range(0, 6).SelectMany(_ => wobble.Select(d => -42f + d));
        var lowest = Feed(meter, unbroken).Min();
        Assert.True(lowest >= 0.3f, $"six seconds without a pause still show: {lowest}");
    }

    [Fact]
    public void A_tap_or_cough_hardly_changes_the_scale()
    {
        var tapped = new LevelMeter();
        var untouched = new LevelMeter();
        var before = Room(-58f, 10).Concat(Speak(-42f, -58f, 3)).ToList();
        Feed(tapped, before);
        Feed(untouched, before);
        tapped.Add(1f);
        var next = Sentence(-42f, -58f).ToList();
        var difference = Feed(tapped, next).Zip(Feed(untouched, next)).Max(p => Math.Abs(p.First - p.Second));
        Assert.True(difference <= 0.08f, $"a full-scale tap moved the next sentence's bars by {difference}");
    }

    [Fact]
    public void A_stray_quiet_frame_does_not_let_the_room_move_the_bars()
    {
        var meter = new LevelMeter();
        Feed(meter, Room(-52f, 10).Concat(Speak(-30f, -52f, 3)));
        Feed(meter, [-66f]);
        Assert.All(Feed(meter, Room(-52f, 30)), h => Assert.Equal(0f, h));
    }

    [Fact]
    public void Digital_silence_is_neither_shown_nor_learned()
    {
        var meter = new LevelMeter();
        var twin = new LevelMeter();
        var before = Room(-55f, 10).Concat(Speak(-30f, -55f, 2)).ToList();
        Feed(meter, before);
        Feed(twin, before);

        // A microphone starting up, or a device switching, delivers frames of (almost) nothing.
        var silent = Enumerable.Range(0, 5).Select(_ => meter.Add(0f)).Concat(Enumerable.Range(0, 5).Select(_ => meter.Add(1e-5f))).ToList();
        Assert.All(silent, h => Assert.Equal(0f, h));
        var next = Speak(-30f, -55f, 2).ToList();
        Assert.All(Feed(meter, next).Zip(Feed(twin, next)), p => Assert.True(Math.Abs(p.First - p.Second) < 0.001f));
    }

    [Fact]
    public void A_noisier_room_is_picked_up_within_three_seconds()
    {
        var meter = new LevelMeter();
        Feed(meter, Room(-55f, 10).Concat(Speak(-30f, -55f, 4)));

        // One second of a room 20 dB noisier, then two sentences spoken up over it: the second one's pause shows nothing.
        var noisy = Room(-35f, 10).Concat(Speak(-15f, -35f, 2)).ToList();
        var shown = Feed(meter, noisy);
        Assert.All(shown.TakeLast(RoomFrames), h => Assert.Equal(0f, h));
        var secondSentence = noisy.Count - SentenceFrames;
        var syllables = Median(SyllablesOf(noisy.Skip(secondSentence).ToList(), shown.Skip(secondSentence).ToList(), -15f));
        Assert.True(syllables >= 0.6f, $"speech still fills the bars: {syllables}");
    }

    [Fact]
    public void Every_height_is_between_empty_and_full()
    {
        var shown = Feed(new LevelMeter(), Room(-50f, 10).Concat(Speak(-20f, -50f, 2)).Concat([0f, -1f, -79f, -81f, -40f]));
        Assert.All(shown, h => Assert.InRange(h, 0f, 1f));
    }

    [Fact]
    public void The_bars_stay_down_until_speech_is_heard()
    {
        // A noisy room before the first word: there is no speaking level yet to measure it against.
        Assert.All(Feed(new LevelMeter(), Room(-30f, 50)), h => Assert.Equal(0f, h));
        Assert.Equal(0f, new LevelMeter().Add(0.5f));
    }

    private static float Peak(float db) => MathF.Pow(10f, db / 20f);

    private static List<float> Feed(LevelMeter meter, IEnumerable<float> dbs) => dbs.Select(db => meter.Add(Peak(db))).ToList();

    /// <summary>Room noise, with the few dB of flutter a microphone shows in 100 ms peaks.</summary>
    private static IEnumerable<float> Room(float db, int frames) => Enumerable.Range(0, frames).Select(i => db + Flutter[i % Flutter.Length]);

    /// <summary>Two seconds of speech: syllables around <paramref name="speechDb"/>, dips between words, then a short pause.</summary>
    private static IEnumerable<float> Sentence(float speechDb, float roomDb) => Syllables.Select(s => speechDb + s).Concat(Room(roomDb, RoomFrames));

    private static IEnumerable<float> Speak(float speechDb, float roomDb, int sentences) => Enumerable.Range(0, sentences).SelectMany(_ => Sentence(speechDb, roomDb));

    /// <summary>The heights shown for the syllables near or above the speaking level (not the dips between words or the pauses).</summary>
    private static List<float> SyllablesOf(List<float> heard, List<float> shown, float speechDb) =>
        heard.Zip(shown).Where(p => p.First >= speechDb - 4f).Select(p => p.Second).ToList();

    private static float Median(List<float> values) => values.Order().ElementAt(values.Count / 2);
}
