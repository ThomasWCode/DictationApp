using DictationApp.Core.Cleanup;

namespace DictationApp.Core.Tests;

public class QuantityCleanupTests
{
    private const string Packing = "Packing list: New line. Bullet point 2. Cables. New line. Bullet point 1. Charger. New line. Bullet point 3. Adapters.";
    private const string Expected = "Packing list:\n- 2 cables\n- 1 charger\n- 3 adapters";

    [Theory]
    [InlineData("Send 45 boxes— no, 54 boxes— to a depot on Friday. Do not send any on Thursday.")]
    [InlineData("Send forty-five boxes. No. Fifty-four boxes to a depot on Friday. Do not send any on Thursday.")]
    [InlineData("Send 45 boxes – sorry, 54 boxes – to a depot on Friday. Do not send any on Thursday.")]
    public void A_pause_around_a_correction_keeps_the_revised_count_and_the_later_negation(string raw)
    {
        const string answer = "Send 54 boxes to a depot on Friday. Do not send any on Thursday.";
        Assert.True(OutputValidator.Validate(raw, answer).IsValid);
        Assert.False(OutputValidator.Validate(raw, raw).IsValid);
        Assert.False(OutputValidator.Validate(raw, answer.Replace("54 boxes", "45 boxes, no, 54 boxes", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(raw, answer.Replace("54", "45", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(raw, answer.Replace("54", "55", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(raw, answer.Replace("Do not send", "Send", StringComparison.Ordinal)).IsValid);
    }

    [Fact]
    public void Corrections_do_not_swallow_a_sign_or_decimal()
    {
        const string raw = "Set the reading to 4.5 mg. No. -5.4 mg.";
        Assert.True(OutputValidator.Validate(raw, "Set the reading to -5.4 mg.").IsValid);
        Assert.False(OutputValidator.Validate(raw, "Set the reading to 5.4 mg.").IsValid);
        Assert.False(OutputValidator.Validate(raw, "Set the reading to -54 mg.").IsValid);
    }

    [Fact]
    public void Fast_lists_require_simple_counted_items()
    {
        var request = new PostProcessRequest(CleanupLevel.Medium, Tone.Neutral, [], "editor", null, null, Fast: true);
        Assert.True(WritingRules.CanFinishLocally(Packing, request));
        Assert.False(WritingRules.CanFinishLocally(Packing, request with { Fast = false }));
        Assert.False(WritingRules.CanFinishLocally(Packing, request with { Tone = Tone.Formal }));
        Assert.False(WritingRules.CanFinishLocally(Packing + " Actually, make that four.", request));
        Assert.False(WritingRules.CanFinishLocally("Bullet point two or three chargers. Bullet point 4 cables.", request));
    }

    [Fact]
    public void Bullet_counts_survive_local_and_remote_cleanup()
    {
        var request = new PostProcessRequest(CleanupLevel.Light, Tone.Neutral, [], "editor", null, null);
        Assert.Equal(Expected, WritingRules.Format(Packing, request));
        Assert.Equal("- 1 charger\n- 2 cables", SpokenCommandNormaliser.Normalise("Bullet point 1. Charger. Bullet point 2. Cables."));
        Assert.True(OutputValidator.Validate(Packing, Expected).IsValid);
        var model = OutputValidator.Validate(Packing, "Packing list:\n- 2. Cables.\n- 1. Charger.\n- 3. Adapters.");
        Assert.True(model.IsValid);
        Assert.Equal(Expected, model.Text);
        Assert.False(OutputValidator.Validate(Packing, Expected.Replace("2 cables", "2 adapters", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(Packing, Expected.Replace("1 charger", "charger", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(Packing, Expected.Replace("3 adapters", "4 adapters", StringComparison.Ordinal)).IsValid);
    }

    [Theory]
    [InlineData("- 2.5 metres\n- 1.5 metres")]
    [InlineData("1. First step\n2. Second step")]
    [InlineData("We bought 2. Cables were cheaper.")]
    public void Bullet_repair_leaves_other_numbers_alone(string text) =>
        Assert.Equal(text, ListFormatter.Format(text));

    [Fact]
    public void Inline_numbered_lists_keep_decimal_quantities()
    {
        const string raw = "1. Buy 2.5 metres. 2. Cut 1.5 metres.";
        const string formatted = "1. Buy 2.5 metres.\n2. Cut 1.5 metres.";
        Assert.Equal(formatted, ListFormatter.Format(raw));
        Assert.True(OutputValidator.Validate(raw, formatted).IsValid);
        Assert.False(OutputValidator.Validate(raw, formatted.Replace("2.5", "25", StringComparison.Ordinal)).IsValid);
    }
}
