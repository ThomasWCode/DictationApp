using DictationApp.Core.Cleanup;

namespace DictationApp.Core.Tests;

public class SpokenCommandNormaliserTests
{
    [Theory]
    [InlineData("send it by friday period thanks", "Send it by friday. Thanks")]
    [InlineData("first item new line second item", "First item\nSecond item")]
    [InlineData("intro new paragraph body", "Intro\n\nBody")]
    [InlineData("shopping bullet point milk bullet point eggs", "Shopping\n- Milk\n- Eggs")]
    [InlineData("really question mark", "Really?")]
    [InlineData("wait comma no", "Wait, no")]
    [InlineData("one exclamation mark two", "One! Two")]
    public void Applies_spoken_commands(string input, string expected)
    {
        Assert.Equal(expected, SpokenCommandNormaliser.Normalise(input));
    }

    [Fact]
    public void Scratch_that_drops_preceding_clause()
    {
        Assert.Equal("Meet on monday. Actually tuesday", SpokenCommandNormaliser.Normalise("meet on monday. we said wednesday scratch that actually tuesday"));
        Assert.Equal("Tuesday", SpokenCommandNormaliser.Normalise("monday scratch that tuesday"));
    }

    [Fact]
    public void Scratch_that_after_a_new_line_retracts_only_the_line_break()
    {
        // The line break is the last thing said, so it is what "scratch that" takes back; the sentence before it stays.
        Assert.Equal("Thanks", SpokenCommandNormaliser.Normalise("Thanks new line scratch that"));
        Assert.Equal("Dear Sam see you", SpokenCommandNormaliser.Normalise("Dear Sam new paragraph scratch that see you"));

        // The full stop said before "new paragraph" went with the line break, but the sentence itself stays.
        Assert.Equal("Dear Sam See you.", SpokenCommandNormaliser.Normalise("Dear Sam. New paragraph. Scratch that. See you."));
    }

    [Fact]
    public void Scratch_that_after_a_full_stop_drops_the_sentence_it_follows()
    {
        // The transcriber often ends the retracted sentence with a full stop; that sentence is the one retracted.
        Assert.Equal("Send it to Alice.", SpokenCommandNormaliser.Normalise("Send it to Bob. Scratch that. Send it to Alice."));
        Assert.Equal("First point. Third point.", SpokenCommandNormaliser.Normalise("First point. Second point. Scratch that. Third point."));
        Assert.Equal("Hello there. Send it to Alice.", SpokenCommandNormaliser.Normalise("Hello there. Send it to Bob, scratch that, send it to Alice."));
        Assert.Equal("Start from SCRATCH today.", SpokenCommandNormaliser.Normalise("Start from SCRATCH today."));
    }

    [Fact]
    public void Commands_are_case_insensitive_and_whole_words()
    {
        Assert.Equal("A periodic table", SpokenCommandNormaliser.Normalise("a periodic table"));
        Assert.Equal("Done.", SpokenCommandNormaliser.Normalise("done PERIOD"));
    }

    [Fact]
    public void Empty_input_gives_empty_output()
    {
        Assert.Equal(string.Empty, SpokenCommandNormaliser.Normalise("   "));
    }

    [Fact]
    public void Capitalises_sentence_starts()
    {
        Assert.Equal("Hello. How are you?", SpokenCommandNormaliser.Normalise("hello. how are you?"));
    }
}

public class ListFormatterTests
{
    [Fact]
    public void Numeric_markers_become_a_numbered_list()
    {
        var input = "Three things to do. 1. Buy milk. 2. Call mum. 3. Write the report.";
        Assert.Equal("Three things to do.\n1. Buy milk.\n2. Call mum.\n3. Write the report.", ListFormatter.Format(input));
    }

    [Fact]
    public void Spoken_number_words_become_a_numbered_list_and_joiners_are_dropped()
    {
        var input = "shopping list number one buy milk and number two call mum, then number three write the report";
        Assert.Equal("shopping list\n1. buy milk\n2. call mum\n3. write the report", ListFormatter.Format(input));
    }

    [Theory]
    [InlineData("version 1.2 is out and 3.4 follows")]
    [InlineData("my number one priority is sleep")]
    [InlineData("I have 2. They have 3.")]
    [InlineData("point one five percent")]
    public void Prose_with_numbers_is_left_alone(string input)
    {
        Assert.Equal(input, ListFormatter.Format(input));
    }

    [Fact]
    public void Requires_a_run_starting_at_one()
    {
        Assert.Equal("see 2. and 3. below", ListFormatter.Format("see 2. and 3. below"));
    }

    [Fact]
    public void Works_through_the_normaliser_with_capitalisation()
    {
        var input = "to do period number one buy milk number two call mum";
        Assert.Equal("To do.\n1. Buy milk\n2. Call mum", SpokenCommandNormaliser.Normalise(input));
    }

    [Fact]
    public void Parenthesis_and_colon_markers_are_accepted()
    {
        Assert.Equal("Steps\n1. open\n2. close", ListFormatter.Format("Steps 1) open 2) close"));
        Assert.Equal("1. first\n2. second", ListFormatter.Format("1: first 2: second"));
    }

    [Fact]
    public void Prompt_mentions_list_formatting()
    {
        var prompt = PromptBuilder.BuildSystemPrompt(new PromptContext(CleanupLevel.Light, Tone.Neutral, [], "app", null, null));
        Assert.Contains("numbered list", prompt);
        Assert.Contains("one item per line", prompt);
    }
}

public class PromptBuilderTests
{
    private static PromptContext Ctx(CleanupLevel level = CleanupLevel.Light, Tone tone = Tone.Neutral, params string[] terms) =>
        new(level, tone, terms, "OUTLOOK", "https://mail.google.com/mail/u/0/", "This is an email.");

    [Fact]
    public void Prompt_contains_level_tone_keyterms_and_context()
    {
        var prompt = PromptBuilder.BuildSystemPrompt(Ctx(CleanupLevel.Medium, Tone.Formal, "LSHTM", "isoniazid"));

        Assert.Contains(PromptBuilder.LevelInstruction(CleanupLevel.Medium), prompt);
        Assert.Contains(PromptBuilder.ToneInstruction(Tone.Formal), prompt);
        Assert.Contains("LSHTM, isoniazid", prompt);
        Assert.Contains("OUTLOOK", prompt);
        Assert.Contains("mail.google.com", prompt);
        Assert.Contains("This is an email.", prompt);
        Assert.Contains("Never add information", prompt);
        Assert.Contains("Example:", prompt);
    }

    [Fact]
    public void Prompt_asks_to_rejoin_sentences_split_at_pauses()
    {
        Assert.Contains("cut where the speaker paused", PromptBuilder.BuildSystemPrompt(Ctx()));

        // None keeps the transcript's punctuation even when a tone sends it to the LLM.
        Assert.DoesNotContain("cut where the speaker paused", PromptBuilder.BuildSystemPrompt(Ctx(CleanupLevel.None, Tone.Formal)));
    }

    [Fact]
    public void Prompt_explains_pause_markers_when_the_transcript_has_them()
    {
        var marked = PromptBuilder.BuildSystemPrompt(Ctx() with { PauseMarkers = true });

        Assert.Contains("\"[pause]\" marks where the speaker stopped", marked);
        Assert.Contains("Never output [pause]", marked);
        Assert.DoesNotContain("\"[pause]\" marks", PromptBuilder.BuildSystemPrompt(Ctx()));
        Assert.DoesNotContain("\"[pause]\" marks", PromptBuilder.BuildSystemPrompt(Ctx(CleanupLevel.None, Tone.Formal) with { PauseMarkers = true }));
    }

    [Fact]
    public void No_keyterms_says_none()
    {
        Assert.Contains("(none)", PromptBuilder.BuildSystemPrompt(Ctx()));
    }

    /// <summary>
    /// The golden copy of the prompt, word for word, shared with the Android app's test: a change to the wording shows up
    /// here and must be made in both apps.
    /// </summary>
    [Fact]
    public void Prompt_matches_the_golden_copy()
    {
        var actual = PromptBuilder.BuildSystemPrompt(new PromptContext(CleanupLevel.Medium, Tone.Formal, ["Kubernetes", "isoniazid"], "Gmail", "https://mail.google.com/", "This is an email.", PauseMarkers: true));
        var golden = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Golden", "system-prompt.txt"));
        Assert.Equal(golden.Replace("\r\n", "\n", StringComparison.Ordinal), actual.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(CleanupLevel.None)]
    [InlineData(CleanupLevel.Light)]
    [InlineData(CleanupLevel.Medium)]
    [InlineData(CleanupLevel.High)]
    public void Every_level_has_an_instruction_and_example(CleanupLevel level)
    {
        var prompt = PromptBuilder.BuildSystemPrompt(Ctx(level));
        Assert.Contains("Cleanup level: ", prompt);
        Assert.Contains("Input:", prompt);
        Assert.Contains("Output:", prompt);
    }
}

public class ShortenTests
{
    private static PromptContext Ctx(Tone tone) => new(CleanupLevel.Medium, tone, [], "WhatsApp", null, null, Concise: true);

    [Fact]
    public void Shorten_keeps_every_detail_and_clips_words_only_in_casual()
    {
        var neutral = PromptBuilder.BuildSystemPrompt(Ctx(Tone.Neutral));
        foreach (var part in new[] { "Keep EVERY detail", "\"oh my god\" -> \"omg\"", "always in lowercase", "Do not clip ordinary words", "never drop a detail" })
        {
            Assert.Contains(part, neutral);
        }

        Assert.DoesNotContain("Cleanup level:", neutral);
        Assert.DoesNotContain("±20%", neutral);
        Assert.DoesNotContain("\"evening\" -> \"eve\"", neutral);
        var casual = PromptBuilder.BuildSystemPrompt(Ctx(Tone.Casual));
        Assert.Contains("\"evening\" -> \"eve\"", casual);
        Assert.Contains("Saturday eve?", casual);
        Assert.Contains("\"you\", not \"u\"", casual);
    }

    [Fact]
    public void Shortened_abbreviations_are_always_lowercase() => Assert.Equal(
        "btw, the train is late. tbh I'm glad. omg! Bob and Tbilisi stay.",
        PromptBuilder.LowercaseAbbreviations("Btw, the train is late. TBH I'm glad. OMG! Bob and Tbilisi stay."));

    [Fact]
    public void Lowercasing_leaves_urls_identifiers_and_dictionary_terms_alone() => Assert.Equal(
        "See https://example.com/FYI and FYI.txt, user@OMG.org, my-IDK-id. FYI stays; btw goes.",
        PromptBuilder.LowercaseAbbreviations("See https://example.com/FYI and FYI.txt, user@OMG.org, my-IDK-id. FYI stays; BTW goes.", ["FYI"]));

    [Fact]
    public void Shortening_may_go_further_than_a_cleanup_but_not_into_an_answer()
    {
        const string rambling = "so um basically what I wanted to say was that you know the meeting is moved to thursday at three " +
            "and I mean it is in the same room as before so yeah that is pretty much it really I think";
        const string shortened = "The meeting is moved to Thursday at 3, same room as before.";
        Assert.False(OutputValidator.Validate(rambling, shortened).IsValid);
        Assert.True(OutputValidator.Validate(rambling, shortened, concise: true).IsValid);
        Assert.False(OutputValidator.Validate(rambling, "Sure, I can help you reschedule the meeting.", concise: true).IsValid);
    }

    [Fact]
    public void Shortened_abbreviations_count_as_the_speakers_words()
    {
        const string raw = "Oh my god, I don't know about tomorrow evening.";
        Assert.False(OutputValidator.Validate(raw, "omg, idk about tmrw eve.").IsValid);
        Assert.True(OutputValidator.Validate(raw, "omg, idk about tmrw eve.", concise: true).IsValid);
        Assert.False(OutputValidator.Validate(raw, "Sure, I can help you plan tomorrow evening.", concise: true).IsValid);
    }

    [Fact]
    public void A_transcript_that_already_abbreviates_or_names_eve_still_matches() =>
        Assert.True(OutputValidator.Validate("um so Eve texted omg omg omg back to Eve", "Eve texted omg omg omg back to Eve.", concise: true).IsValid);
}

public class PostProcessorRouterTests
{
    [Fact]
    public void None_neutral_needs_no_llm()
    {
        Assert.False(PostProcessorRouter.NeedsLlm(CleanupLevel.None, Tone.Neutral));
        Assert.True(PostProcessorRouter.NeedsLlm(CleanupLevel.None, Tone.Formal));
        Assert.True(PostProcessorRouter.NeedsLlm(CleanupLevel.Light, Tone.Neutral));
    }

    [Fact]
    public async Task Passthrough_normalises_commands_without_network()
    {
        var p = new PassthroughPostProcessor();
        var result = await p.ProcessAsync("hello period new line bye", new PostProcessRequest(CleanupLevel.None, Tone.Neutral, [], "app", null, null), CancellationToken.None);

        Assert.Equal("Hello.\nBye", result.Text);
        Assert.False(result.Applied);
        Assert.Null(result.Model);
    }
}

public class BritishSpellingTests
{
    private static readonly PostProcessRequest Request = new(CleanupLevel.None, Tone.Neutral, [], "Notes", null, null);

    [Fact]
    public void Local_prose_uses_British_spelling_without_guessing_the_meaning()
    {
        Assert.Equal("Organise the favourite COLOURS by centre. I travelled and synchronised the program.",
            WritingRules.Format("organize the favorite COLORS by center. I traveled and synchronized the program.", Request));
        Assert.Equal("Check the meter and the prize size.", WritingRules.Format("Check the meter and the prize size.", Request));
    }

    [Fact]
    public void Local_spelling_respects_language_and_possible_names()
    {
        Assert.Equal("Es un honor.", WritingRules.Format("Es un honor.", Request));
        Assert.Equal("Das Theater.", WritingRules.Format("Das Theater.", Request));
        Assert.Equal("The color.", WritingRules.Format("The color.", Request with { IsEnglish = false }));
        Assert.Equal("Colour.", WritingRules.Format("Color.", Request with { IsEnglish = true }));
        Assert.Equal("Ask Gray about Pearl Harbor and the colour.",
            WritingRules.Format("Ask Gray about Pearl Harbor and the color.", Request));
    }

    [Fact]
    public void Only_validation_equates_context_dependent_variants()
    {
        const string raw = "- License\n- Color\n- Program";
        Assert.True(OutputValidator.Validate(raw, "- Licence\n- Colour\n- Programme").IsValid);
        Assert.True(OutputValidator.Validate("- Tires\n- Licenses", "- Tyres\n- Licences").IsValid);
        Assert.Equal("License the program.", WritingRules.Format("License the program.", Request));
    }

    [Fact]
    public void Remote_spelling_keeps_spoken_corrections_and_respects_explicit_overrides()
    {
        var request = Request with { Replacements = "color => hue" };
        const string raw = "I like this color.";
        const string reply = "I like this colour.";
        var local = WritingRules.Format(raw, request);
        Assert.Equal("I like this hue.", WritingRules.Finish(local, reply, request, raw));
        Assert.Equal(reply, WritingRules.Finish(reply, reply, request, reply));
        var specific = request with { Replacements = "color => hue\ncolour => shade" };
        Assert.Equal("I like this shade.", WritingRules.Finish(local, reply, specific, raw));
    }

    [Fact]
    public void Explicit_spellings_and_literals_take_priority()
    {
        var request = Request with { Keyterms = ["Color Studio"], Replacements = "nickname => Favorite" };
        const string literals = "Color Studio, “color”, `color`, color.css, --color, myColor, https://example.com/color";
        Assert.Equal($"Use colour with {literals} and Favorite.",
            WritingRules.Format($"Use color with {literals} and nickname.", request));
    }

    [Fact]
    public void Validation_accepts_equivalent_spellings_but_still_checks_list_items()
    {
        const string raw = "- Color\n- Flavor\n- Behavior\n- Center";
        const string reply = "- Colour\n- Flavour\n- Behaviour\n- Centre";
        var result = OutputValidator.Validate(raw, reply);
        Assert.True(result.IsValid, result.Reason);
        Assert.Equal(reply, result.Text);
        Assert.Equal("missing-item", OutputValidator.Validate(raw, reply.Replace("Flavour", "Colour")).Reason);
    }
}

public class OutputValidatorTests
{
    private const string Input = "so um I think we should ship on tuesday what do you think";

    [Fact]
    public void Accepts_clean_output()
    {
        var v = OutputValidator.Validate(Input, "I think we should ship on Tuesday. What do you think?");
        Assert.True(v.IsValid);
    }

    [Theory]
    [InlineData("Here is the cleaned text: I think we should ship.")]
    [InlineData("Sure! I think we should ship on Tuesday.")]
    [InlineData("")]
    [InlineData("   ")]
    public void Rejects_banned_prefixes_and_empty(string output)
    {
        Assert.False(OutputValidator.Validate(Input, output).IsValid);
    }

    [Fact]
    public void Rejects_null()
    {
        Assert.False(OutputValidator.Validate(Input, null).IsValid);
    }

    [Fact]
    public void Strips_fences_and_quotes()
    {
        Assert.Equal("Ship on Tuesday.", OutputValidator.Strip("```text\nShip on Tuesday.\n```"));
        Assert.Equal("Ship on Tuesday.", OutputValidator.Strip("\"Ship on Tuesday.\""));
        Assert.Equal("Ship on Tuesday.", OutputValidator.Strip("“Ship on Tuesday.”"));
    }

    [Fact]
    public void Rejects_runaway_length_and_truncation()
    {
        var tooLong = string.Join(' ', Enumerable.Repeat("word", 80));
        Assert.False(OutputValidator.Validate(Input, tooLong).IsValid);
        Assert.False(OutputValidator.Validate(Input, "Ship.").IsValid);
    }

    [Fact]
    public void Short_inputs_skip_ratio_checks()
    {
        Assert.True(OutputValidator.Validate("hi there um", "Hi there, there.").IsValid);
    }

    [Fact]
    public void An_answer_to_a_short_input_is_still_caught_by_its_words()
    {
        Assert.False(OutputValidator.Validate("hi", "Hello there, how are you doing today?").IsValid);
    }

    // The shapes that reached History before 0.5.0, with made-up words: a refusal with a curly apostrophe, a refusal
    // starting "I cannot", and an answer in the model's own words.
    [Theory]
    [InlineData("I’m sorry, but I can’t help with that here.")]
    [InlineData("I cannot generate specific questions without more context about the topic.")]
    [InlineData("Sorry, I can't help with that.")]
    [InlineData("Unfortunately that is outside what I can do.")]
    [InlineData("Start with past papers, then make flashcards for every formula and review them daily.")]
    public void Refusals_and_answers_to_a_dictated_prompt_are_rejected(string output)
    {
        const string prompt = "give me a list of the um the best ways to revise for an exam in two weeks";
        Assert.False(OutputValidator.Validate(prompt, output).IsValid);
        Assert.True(OutputValidator.Validate(prompt, "Give me a list of the best ways to revise for an exam in two weeks.").IsValid);
    }

    [Fact]
    public void An_opening_the_speaker_said_is_kept()
    {
        Assert.True(OutputValidator.Validate("sorry I'm late the train was delayed again", "Sorry I'm late, the train was delayed again.").IsValid);
        Assert.True(OutputValidator.Validate("here is the plan for the trip on monday", "Here is the plan for the trip on Monday.").IsValid);
        // A banned opening is only the speaker's as a whole word: "measure" does not excuse "Sure".
        Assert.False(OutputValidator.Validate("measure the room twice before we buy it", "Sure! Measure the room twice before we buy it.").IsValid);
        // Past the fillers they started with.
        Assert.True(OutputValidator.Validate("um sorry I'm running late again today", "Sorry, I'm running late again today.").IsValid);
    }

    [Fact]
    public void A_banned_word_later_in_the_dictation_does_not_excuse_it_as_the_opening()
    {
        Assert.False(OutputValidator.Validate("make sure the report is ready by Friday", "Sure, here is the cleaned text: make sure the report is ready by Friday.").IsValid);
    }

    [Fact]
    public void Chinese_and_japanese_are_compared_character_by_character()
    {
        // No spaces between words: punctuation added by the cleanup must not make the whole passage a different word.
        Assert.True(OutputValidator.Validate("我明天不能参加会议因为我生病了", "我明天不能参加会议，因为我生病了。").IsValid);
        Assert.True(OutputValidator.Validate("明日の会議には参加できませんすみません", "明日の会議には参加できません。すみません。").IsValid);
        Assert.False(OutputValidator.Validate("我明天不能参加会议因为我生病了", "好的，这是一份复习计划和学习建议。").IsValid);
    }

    [Theory]
    [InlineData("I can't attend the meeting tomorrow", "I cannot attend the meeting tomorrow.")]
    [InlineData("I'm unable to come on monday", "I am unable to come on Monday.")]
    [InlineData("we won't ship it on friday", "We will not ship it on Friday.")]
    public void Formal_tone_writing_out_a_contraction_is_not_a_refusal(string raw, string output)
    {
        Assert.True(OutputValidator.Validate(raw, output).IsValid);
    }

    [Fact]
    public void Word_overlap_compares_words_not_spellings_of_apostrophes()
    {
        Assert.Equal(1.0, OutputValidator.WordOverlap("we don't ship on tuesday", "We don’t ship on Tuesday."));
        Assert.Null(OutputValidator.WordOverlap("anything at all", "Ok then."));
    }
}
