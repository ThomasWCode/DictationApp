using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace DictationApp.Core.Tests;

public class WritingRulesTests
{
    private static readonly PostProcessRequest Chat = new(
        CleanupLevel.Light, Tone.Casual, ["FYI"], "chat", null, "This is a chat message.",
        Fast: true, Acronyms: true, OmitPeriod: true, ClipWords: true,
        Replacements: "test word => old\nTest word => $1\nword => changed\nold => new");

    [Theory]
    [InlineData("Bullet point tea. Bullet point milk.", "- Tea\n- Milk")]
    [InlineData("This bullet point needs a full stop.", "This bullet point needs a full stop.")]
    [InlineData("Add a comma after the last word.", "Add a comma after the last word.")]
    [InlineData("First, buy milk. Second, post the letter.", "1. Buy milk.\n2. Post the letter.")]
    [InlineData("I won first prize and second place.", "I won first prize and second place.")]
    [InlineData("First prize is a book. Second prize is a pen.", "First prize is a book. Second prize is a pen.")]
    [InlineData("One, buy milk. Two, get bread.", "1. Buy milk.\n2. Get bread.")]
    [InlineData("I want one pen and two pencils.", "I want one pen and two pencils.")]
    [InlineData("Heading new line bullet point tea bullet point milk", "Heading\n- Tea\n- Milk")]
    public void Recognises_lists_and_literal_mentions(string raw, string expected) =>
        Assert.Equal(expected, SpokenCommandNormaliser.Normalise(raw));

    [Theory]
    [InlineData("By the way, I don’t know. To be honest, oh my god.", "btw, idk. tbh, omg")]
    [InlineData("OMG! Probably tomorrow evening.", "omg! prob tmrw eve")]
    [InlineData("Are we going tomorrow?", "Are we going tmrw?")]
    [InlineData("Well...", "Well...")]
    [InlineData("Use `I don't know` or \"by the way\" here.", "Use `I don't know` or \"by the way\" here")]
    [InlineData("Meet FYI at https://example.org/OMG with my-IDK-id and user@OMG.example today.", "Meet FYI at https://example.org/OMG with my-IDK-id and user@OMG.example today")]
    [InlineData("Test word and wordsmith.", "$1 and wordsmith")]
    public void Applies_rules_once_and_respects_protected_text(string raw, string expected) =>
        Assert.Equal(expected, WritingRules.Format(raw, Chat));

    [Fact]
    public void Rule_shortening_only_applies_enabled_options()
    {
        const string raw = "By the way, probably tomorrow evening.";
        var rule = Chat with { Concise = true, RuleShortening = true, Acronyms = false, ClipWords = false };
        Assert.Equal("By the way, probably tomorrow evening", WritingRules.Format(raw, rule));
        Assert.Equal("btw, probably tomorrow evening", WritingRules.Format(raw, rule with { Acronyms = true }));
        Assert.Equal("By the way, prob tmrw eve", WritingRules.Format(raw, rule with { ClipWords = true }));
        Assert.Equal("btw, prob tmrw eve", WritingRules.Format(raw, rule with { Acronyms = true, ClipWords = true }));
        Assert.True(WritingRules.IntroducesDisabledShortening(raw, "BTW, probably tomorrow evening.", rule));
        Assert.True(WritingRules.IntroducesDisabledShortening(raw, "By the way, prob tmrw eve.", rule));
        Assert.False(WritingRules.IntroducesDisabledShortening("FYI, see you.", "FYI, see you.", rule));
        Assert.False(WritingRules.IntroducesDisabledShortening(raw, "btw, prob tmrw eve.", rule with { RuleShortening = false }));
    }

    [Fact]
    public void Rule_shortening_keeps_words_whole_in_the_prompt_and_example()
    {
        var ctx = new PromptContext(CleanupLevel.Light, Tone.Casual, [], "chat", null, null, Concise: true);
        var manual = PromptBuilder.BuildSystemPrompt(ctx);
        Assert.Equal(manual, PromptBuilder.BuildSystemPrompt(ctx with { RuleShortening = false }));
        Assert.Contains("Output: omg, could you bring the speakers on Saturday eve?", manual);
        var automatic = PromptBuilder.BuildSystemPrompt(ctx with { RuleShortening = true });
        Assert.Contains("Keep EVERY detail", automatic);
        Assert.Contains("Output: Oh my god, could you bring the speakers on Saturday evening?", automatic);
        Assert.DoesNotContain("omg", automatic);
        Assert.DoesNotContain("tmrw", automatic);
    }

    [Fact]
    public void Clipping_requires_casual_tone_and_explicit_setting()
    {
        Assert.Equal("Tomorrow", WritingRules.Format("Tomorrow.", Chat with { Tone = Tone.Neutral }));
        Assert.Equal("Tomorrow", WritingRules.Format("Tomorrow.", Chat with { ClipWords = false }));
    }

    [Theory]
    [InlineData("Please do not send the order for 45 boxes.", "Please send the order for 54 boxes.")]
    [InlineData("Do not ship the small box.", "Do ship the small box.")]
    [InlineData("We will send the boxes.", "We won't send the boxes.")]
    [InlineData("Use 45 mg of powder.", "Use 45 g of powder.")]
    [InlineData("Meet on Monday.", "Meet on Tuesday.")]
    [InlineData("Monday, no, Tuesday.", "Monday.")]
    [InlineData("45. Keep the rest.", "54. Keep the rest.")]
    [InlineData("First, buy milk. Second, buy eggs.", "1. Buy eggs.\n2. Buy milk.")]
    [InlineData("First, buy milk. Second, buy eggs. Third, buy bread.", "1. Buy milk.\n2. Buy bread.")]
    [InlineData("Please pay 15.20 today.", "Please pay 15.02 today.")]
    [InlineData("Send 15, sorry 45 boxes.", "Send 15 boxes.")]
    [InlineData("First, buy milk. Second, post the letter.", "1. Buy milk.")]
    [InlineData("Bullet point tea. Bullet point milk. Bullet point sugar.", "- Tea\n- Sugar")]
    [InlineData("Send one hundred boxes.", "Send 1 box.")]
    [InlineData("Send one and two boxes.", "Send 3 boxes.")]
    [InlineData("Send one two boxes.", "Send 12 boxes.")]
    [InlineData("Send one hundred and two hundred boxes.", "Send 102 boxes.")]
    [InlineData("Send 100 and 20 boxes.", "Send 120 boxes.")]
    [InlineData("Ship 0,125 kg.", "Ship 125 kg.")]
    [InlineData("Ship 1,25 kg.", "Ship 125 kg.")]
    [InlineData("Pay £12,345.67 today.", "Pay £1234567 today.")]
    [InlineData("Use negative one hundred milligrams.", "Use 100 mg.")]
    [InlineData("Use 1000 mg.", "Use 1,000 g.")]
    [InlineData("Send 45 boxes, no, 54 boxes.", "Send 45 boxes.")]
    [InlineData("Send 45 boxes, no, 54 boxes.", "Send 55 boxes.")]
    [InlineData("Ship 45 kg, sorry, 54 kg.", "Ship 54 g.")]
    [InlineData("Send 45 boxes, no, 54 boxes.", "Send 45 and 54 boxes.")]
    public void Rejects_changed_details(string raw, string answer) =>
        Assert.False(OutputValidator.Validate(raw, answer).IsValid);

    [Theory]
    [InlineData("Do not ship the small box.", "Don't ship the small box.")]
    [InlineData("Use forty five kilograms of flour.", "Use 45 kg of flour.")]
    [InlineData("Monday, no, Tuesday.", "Tuesday.")]
    [InlineData("Please send 15, sorry 45 boxes.", "Please send 45 boxes.")]
    [InlineData("First, buy milk. Second, post the letter.", "1. Buy milk.\n2. Post the letter.")]
    [InlineData("Bullet point tea. Bullet point milk.", "1. Tea\n2. Milk")]
    [InlineData("Send 4 boxes. Scratch that. Send 7 boxes.", "Send 7 boxes.")]
    [InlineData("Send one hundred boxes.", "Send 100 boxes.")]
    [InlineData("Send 1000 boxes.", "Send 1,000 boxes.")]
    [InlineData("Ship one hundred and twenty-three kilograms.", "Ship 123 kg.")]
    [InlineData("Pack one thousand and five boxes.", "Pack 1,005 boxes.")]
    [InlineData("Send two billion three hundred million forty thousand and six boxes.", "Send 2,300,040,006 boxes.")]
    [InlineData("Pay £12,345.67 today.", "Pay £12345.67 today.")]
    [InlineData("Use negative one hundred milligrams.", "Use -100 mg.")]
    [InlineData("Send 45 boxes, no, 54 boxes.", "Send 54 boxes.")]
    [InlineData("Send forty five boxes, sorry, fifty four boxes.", "Send 54 boxes.")]
    [InlineData("Send 45 kg, I mean 54 kg.", "Send 54 kg.")]
    [InlineData("Use 45mg, no, 54g.", "Use 54 g.")]
    [InlineData("Send 45 kilograms, make that 54.", "Send 54 kg.")]
    [InlineData("Use one hundred kilograms, no, two hundred kilograms.", "Use 200 kg.")]
    [InlineData("Send one and two boxes.", "Send 1 and 2 boxes.")]
    [InlineData("Send one two boxes.", "Send 1 2 boxes.")]
    [InlineData("Send one hundred and two hundred boxes.", "Send 100 and 200 boxes.")]
    public void Accepts_equivalent_details(string raw, string answer) =>
        Assert.True(OutputValidator.Validate(raw, answer).IsValid);

    [Fact]
    public void A_dated_correction_only_retracts_the_repeated_phrase()
    {
        const string rest = " We still need the smaller room on Wednesday, though, so please don't cancel that booking." +
            " There are going to be 18 people on Tuesday and only 6 on Wednesday." +
            " If the larger room is unavailable on Tuesday, I'd rather move the meeting online than change the date.";
        const string raw = "For the meeting, can we use the smaller room on Tuesday? Sorry, I mean the larger room on Tuesday." + rest;
        const string corrected = "For the meeting, can we use the larger room on Tuesday?" + rest;

        Assert.True(OutputValidator.Validate(raw, corrected).IsValid);
        Assert.True(OutputValidator.Validate(raw, raw).IsValid);
        Assert.True(OutputValidator.Validate(raw, raw.Replace("don't", "do not", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(raw, raw.Replace("larger room on Tuesday.", "smaller room on Tuesday.", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(raw, "For the meeting, can we use the smaller room on Tuesday?" + rest).IsValid);
        Assert.False(OutputValidator.Validate(raw, corrected.Replace("smaller room", "larger room", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(raw, corrected.Replace("18 people on Tuesday", "18 people", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate(raw, corrected.Replace("6 on Wednesday", "8 on Wednesday", StringComparison.Ordinal)).IsValid);
        Assert.False(OutputValidator.Validate("Meet on Tuesday. Call on Tuesday.", "Meet on Tuesday. Call.").IsValid);
        Assert.False(OutputValidator.Validate("Use the smaller room on Tuesday. Sorry, I mean the later train on Tuesday.",
            "Use the later train on Tuesday.").IsValid);
    }

    [Fact]
    public void A_spoken_correction_replaces_the_quantity_but_an_unspoken_change_is_rejected()
    {
        const string raw = "By the way, please send the order for 45 boxes. Actually, make that 54 boxes.";
        Assert.Equal("btw, please send the order for 54 boxes", WritingRules.Finish(WritingRules.Format(raw, Chat), "Please send the order for 54 boxes.", Chat));
        Assert.True(OutputValidator.Validate(raw, "By the way, please send the order for 54 boxes.").IsValid);
        Assert.True(OutputValidator.Validate(raw, "btw, please send the order for 54 boxes.", abbreviations: true).IsValid);
        Assert.False(OutputValidator.Validate(raw, "By the way, please send the order for 45 boxes.").IsValid);
        Assert.False(OutputValidator.Validate("By the way, please send the order for 45 boxes.", "By the way, please send the order for 54 boxes.").IsValid);
    }

    [Fact]
    public async Task Only_fast_finished_replies_skip_the_model()
    {
        var settings = Substitute.For<ISettingsStore>();
        settings.Current.Returns(new AppSettings());
        var llm = new LlmPostProcessor(Substitute.For<IHttpClientFactory>(), Substitute.For<IApiKeyProvider>(),
            settings, NullLogger<LlmPostProcessor>.Instance);
        var router = new PostProcessorRouter(new PassthroughPostProcessor(), llm);
        var reply = await router.ProcessAsync("That’s my favorite color.", Chat, CancellationToken.None);
        Assert.True(reply.Local);
        Assert.Equal("That’s my favourite colour", reply.Text);

        foreach (var raw in new[] { "Thanks!", "Yes", "By the way, I don't know.", "See you tomorrow.", "No problem", "Is that all?" })
        {
            Assert.True((await router.ProcessAsync(raw, Chat, CancellationToken.None)).Local);
        }

        foreach (var raw in new[]
        {
            "I was thinking about", "Um, what do you mean?", "See you at 6, sorry, 7.", "First, check. Second, send.",
            "Yes. Let's go.", "No, I mean tomorrow.", "I I like it.", "Because that’s not the whole story.",
            "Monday, no, Tuesday.", "Red, no, blue.", "Meet on Friday.", "Meet at 7.",
            "Meet at ten.", "Item one, file it.", "Point one, file it.", "Heading colon next.",
            "Test semi colon done.", "Test open bracket done.", "Go to the bank, make that the shop.",
        })
        {
            Assert.Equal("no-llm-key", (await router.ProcessAsync(raw, Chat, CancellationToken.None)).FailureReason);
        }

        foreach (var request in new[]
        {
            Chat with { Level = CleanupLevel.None, Tone = Tone.Neutral, AppHint = "Use a greeting." },
            Chat with { Level = CleanupLevel.None, Tone = Tone.Neutral, ForceRemote = true },
            Chat with { Fast = false }, Chat with { ForceRemote = true }, Chat with { Concise = true },
            Chat with { Tone = Tone.Formal }, Chat with { Level = CleanupLevel.High },
            Chat with { PauseMarkedTranscript = "See [pause] you." }, Chat with { AppHint = "Use a greeting." },
        })
        {
            var result = await router.ProcessAsync("See you tomorrow.", request, CancellationToken.None);
            Assert.Equal("no-llm-key", result.FailureReason);
            Assert.Equal(request.Tone == Tone.Casual ? "See you tmrw" : "See you tomorrow", result.Text);
        }
    }
}
