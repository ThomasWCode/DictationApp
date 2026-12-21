using DictationApp.Core.Transcription;

namespace DictationApp.Core.Tests;

public class TranscriptAssemblerTests
{
    [Fact]
    public void Spelling_distinguishes_unknown_English_and_mixed_turns()
    {
        var a = new TranscriptAssembler();
        Assert.Null(a.IsEnglish);
        a.Ingest(new TurnMessage { TurnOrder = 0, Transcript = "Color.", LanguageCode = "en-US", EndOfTurn = true });
        Assert.True(a.IsEnglish);
        a.Ingest(new TurnMessage { TurnOrder = 1, Transcript = "Es un honor.", LanguageCode = "es", EndOfTurn = true });
        Assert.False(a.IsEnglish);
    }

    [Fact]
    public void A_new_segment_drops_the_open_turn_and_numbers_its_turns_after_the_closed_ones()
    {
        var a = new TranscriptAssembler();
        a.Ingest(new TurnMessage { TurnOrder = 0, Transcript = "Hello.", Utterance = "Hello.", EndOfTurn = true, TurnIsFormatted = true });
        a.Ingest(new TurnMessage { TurnOrder = 1, Transcript = "wor", Utterance = "wor" });
        a.StartSegment();
        // The reconnected session numbers from 0 again; its turns follow the closed ones.
        a.Ingest(new TurnMessage { TurnOrder = 0, Transcript = "World.", Utterance = "World.", EndOfTurn = true, TurnIsFormatted = true });
        Assert.Equal("Hello. World.", a.FinalText);
    }

    private static TurnMessage Turn(int order, string text, bool end, bool formatted = false, string? utterance = null) =>
        new() { Type = "Turn", TurnOrder = order, Transcript = text, Utterance = utterance ?? text, EndOfTurn = end, TurnIsFormatted = formatted };

    [Fact]
    public void Joins_final_turns_in_turn_order_regardless_of_arrival()
    {
        var a = new TranscriptAssembler();
        a.Ingest(Turn(2, "third.", true, true));
        a.Ingest(Turn(0, "First.", true, true));
        a.Ingest(Turn(1, "second.", true, true));

        Assert.Equal("First. second. third.", a.FinalText);
        Assert.Equal(3, a.TurnCount);
    }

    [Fact]
    public void Pause_marked_text_leaves_each_pause_for_the_llm_to_decide()
    {
        var a = new TranscriptAssembler();
        a.Ingest(Turn(0, "Dictating into the chat box.", true, true));
        a.Ingest(Turn(1, "Still adds a space.", true, true));

        Assert.Equal("Dictating into the chat box. Still adds a space.", a.FinalText);
        Assert.Equal("Dictating into the chat box [pause] still adds a space.", a.PauseMarkedText);
    }

    [Theory]
    [InlineData("Is it ready?|Yes.", "Is it ready? [pause] yes.")] // questions keep their mark
    [InlineData("I think.|I know.", "I think [pause] I know.")] // "I" stays capital
    [InlineData("Um.|WhatsApp is odd.", "Um [pause] WhatsApp is odd.")] // mixed-case names stay
    [InlineData("The SDK.|NASA said so.", "The SDK [pause] NASA said so.")] // acronyms stay
    [InlineData("Wait...|No.", "Wait... [pause] no.")] // an ellipsis is kept
    [InlineData("One turn only.", "One turn only.")]
    [InlineData("First.||Second.", "First [pause] second.")] // empty turns are skipped
    [InlineData("Made in the.|U.S. mostly.", "Made in the [pause] U.S. mostly.")] // punctuated initialisms stay
    [InlineData("We spent it on.|R&D, mostly.", "We spent it on [pause] R&D, mostly.")]
    [InlineData("Written in.|C# today.", "Written in [pause] C# today.")]
    [InlineData("Still,|we tried.", "Still, [pause] we tried.")]
    [InlineData("Then.|Still, it failed.", "Then [pause] still, it failed.")] // trailing punctuation does not protect a word
    [InlineData("\u7B2C\u4E00\u90E8\u5206\u3002|\u7B2C\u4E8C\u90E8\u5206\u3002", "\u7B2C\u4E00\u90E8\u5206 [pause] \u7B2C\u4E8C\u90E8\u5206\u3002")] // CJK full stop
    [InlineData("\u4F60\u597D\uFF1F|\u597D\u3002", "\u4F60\u597D\uFF1F [pause] \u597D\u3002")] // CJK question mark stays
    public void Join_at_pauses(string turns, string expected)
    {
        Assert.Equal(expected, TranscriptAssembler.JoinAtPauses(turns.Split('|')));
    }

    [Theory]
    [InlineData("Hello [pause] there.", "Hello there.")]
    [InlineData("The end [pause].", "The end.")]
    [InlineData("One.\n[pause] Two.", "One.\nTwo.")]
    [InlineData("No markers here.", "No markers here.")]
    public void Pause_markers_left_by_the_model_are_removed(string output, string expected)
    {
        Assert.Equal(expected, TranscriptAssembler.RemovePauseMarkers(output));
    }

    [Fact]
    public void Formatted_final_turn_wins_over_unformatted_duplicate()
    {
        var a = new TranscriptAssembler();
        a.Ingest(Turn(0, "hello world", true, formatted: false));
        a.Ingest(Turn(0, "Hello, world.", true, formatted: true));
        a.Ingest(Turn(0, "hello world", true, formatted: false)); // late duplicate

        Assert.Equal("Hello, world.", a.FinalText);
    }

    [Fact]
    public void Partial_never_overwrites_closed_turn()
    {
        var a = new TranscriptAssembler();
        a.Ingest(Turn(0, "Done.", true, true));
        var changed = a.Ingest(Turn(0, "Do", false));

        Assert.False(changed);
        Assert.Equal("Done.", a.FinalText);
    }

    [Fact]
    public void Live_text_includes_open_partial_and_final_text_includes_trailing_partial()
    {
        var a = new TranscriptAssembler();
        a.Ingest(Turn(0, "First sentence.", true, true));
        a.Ingest(Turn(1, "and then", false));

        Assert.True(a.HasOpenTurn);
        Assert.Equal("First sentence. and then", a.LiveText);
        Assert.Equal("First sentence. and then", a.FinalText);
        Assert.Equal("First sentence.", a.ClosedText);
    }

    [Fact]
    public void Utterance_preferred_over_transcript_then_words()
    {
        var withWords = new TurnMessage
        {
            TurnOrder = 0,
            Words = [new WordInfo { Text = "from" }, new WordInfo { Text = "words" }],
        };
        Assert.Equal("from words", withWords.BestText);

        var withTranscript = new TurnMessage { TurnOrder = 0, Transcript = "from transcript", Words = [new WordInfo { Text = "x" }] };
        Assert.Equal("from transcript", withTranscript.BestText);

        var withUtterance = new TurnMessage { TurnOrder = 0, Transcript = "t", Utterance = "from utterance" };
        Assert.Equal("from utterance", withUtterance.BestText);
    }

    [Fact]
    public void Empty_turns_are_skipped_in_join()
    {
        var a = new TranscriptAssembler();
        a.Ingest(Turn(0, string.Empty, true, true, utterance: string.Empty));
        a.Ingest(Turn(1, "Only.", true, true));

        Assert.Equal("Only.", a.FinalText);
    }

    [Fact]
    public void Partial_updates_replace_previous_partial_for_same_turn()
    {
        var a = new TranscriptAssembler();
        a.Ingest(Turn(0, "Please", false));
        a.Ingest(Turn(0, "Please send", false));
        a.Ingest(Turn(0, "Please send the report.", true, true));

        Assert.Equal("Please send the report.", a.FinalText);
        Assert.False(a.HasOpenTurn);
    }
}
