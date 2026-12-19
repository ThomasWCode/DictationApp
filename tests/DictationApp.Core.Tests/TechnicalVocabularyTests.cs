using DictationApp.Core.Cleanup;
using DictationApp.Core.Dictionary;

namespace DictationApp.Core.Tests;

public class TechnicalVocabularyTests
{
    private static readonly PostProcessRequest Request = new(CleanupLevel.None, Tone.Neutral,
        ["PanelItem.astro", "preparePanelRows.spec.ts", "tile-map.json", "UIKit", "API"], "editor", null, null);

    [Theory]
    [InlineData("Open panel-item.astro.", "Open PanelItem.astro.")]
    [InlineData("Now try panel item dot astro.", "Now try PanelItem.astro.")]
    [InlineData("Check prepare-panel-rows.spec.ts and panelitem.ASTRO.", "Check preparePanelRows.spec.ts and PanelItem.astro.")]
    [InlineData("Review prepare panel rows dot spec dot t s.", "Review preparePanelRows.spec.ts.")]
    [InlineData("Open tileMap.json.", "Open tile-map.json.")]
    [InlineData("Use uiKit and API.", "Use UIKit and API.")]
    [InlineData("Run pmpnBuild and pmpnDev in Whisper Flow.", "Run pnpm build and pnpm dev in Wispr Flow.")]
    [InlineData("P N P M build and P N P M dev.", "pnpm build and pnpm dev.")]
    [InlineData("Try WisprFlow.", "Try Wispr Flow.")]
    [InlineData("We have a panel item and a dot on the map.", "We have a panel item and a dot on the map.")]
    [InlineData("Check panel-item.txt and other-file.ts.", "Check panel-item.txt and other-file.ts.")]
    [InlineData("Open panel-item.astro.bak and panel-item.astro2.", "Open panel-item.astro.bak and panel-item.astro2.")]
    [InlineData("Use `panel-item.astro` or \"Whisper Flow\" here.", "Use `panel-item.astro` or \"Whisper Flow\" here.")]
    [InlineData("Use https://example.org/panel-item.astro or src/panel-item.astro.", "Use https://example.org/panel-item.astro or src/panel-item.astro.")]
    [InlineData("Use pmpnDev() and my-pmpnBuild-value.", "Use pmpnDev() and my-pmpnBuild-value.")]
    [InlineData("Open panel-item.astro. Scratch that. Use tile map dot json.", "Use tile-map.json.")]
    public void Local_formatting_restores_only_known_references(string raw, string expected) =>
        Assert.Equal(expected, WritingRules.Format(raw, Request));

    [Fact]
    public void The_user_decides_ambiguous_spellings_and_can_override_builtins()
    {
        var request = Request with
        {
            Keyterms = ["PanelItem.astro", "panel-item.astro", "Whisper Flow"],
            Replacements = "pmpnDev => custom command",
        };
        Assert.Equal("Use panel item dot astro and Whisper Flow.", WritingRules.Format("Use panel item dot astro and Whisper Flow.", request));
        Assert.Equal("Run custom command.", WritingRules.Format("Run pmpnDev.", request));
    }

    [Fact]
    public void Code_paths_and_addresses_survive_explicit_replacements()
    {
        const string raw = @"Keep read(panel-item.astro), C:\tmp\panel-item.astro and pmpnDev@example.org.";
        var request = Request with { Replacements = "panel-item.astro => Wrong\npmpnDev => wrong" };
        Assert.Equal(raw, WritingRules.Format(raw, request));
        Assert.Equal("Open `PanelItem.astro`.", WritingRules.Finish("Open PanelItem.astro.", "Open `panel-item.astro`.", Request));
        Assert.True(TechnicalVocabulary.PreservesReferences("Try the speech app.", "Try Wispr Flow.", Request.Keyterms));
    }

    [Fact]
    public void Model_cleanup_must_keep_the_same_files_and_commands()
    {
        const string local = "Open PanelItem.astro and run pnpm build.";
        var cleaned = WritingRules.Finish(local, "Open panel-item.astro and run pmpnBuild.", Request);
        Assert.Equal(local, cleaned);
        Assert.True(TechnicalVocabulary.PreservesReferences(local, cleaned, Request.Keyterms));
        Assert.False(TechnicalVocabulary.PreservesReferences(local, "Open tile-map.json and run pnpm build.", Request.Keyterms));
        Assert.False(TechnicalVocabulary.PreservesReferences(local, "Open PanelItem.astro and run pnpm dev.", Request.Keyterms));
    }

    [Fact]
    public void Context_ranks_only_saved_terms_within_the_limit()
    {
        DictionaryTerm[] terms =
        [
            new() { Term = "Frequent", UseCount = 42 },
            new() { Term = "Pinned", Starred = true },
            new() { Term = "PanelItem.astro" },
            new() { Term = "OtherView.kt", UseCount = 7 },
        ];
        Assert.Equal(["Pinned", "Frequent"], KeytermsSelector.Select(terms, maxTerms: 2));
        Assert.Equal(["Pinned", "PanelItem.astro", "OtherView.kt"], KeytermsSelector.Select(terms,
            maxTerms: 3, context: "Code scratch-window panel item dot astro"));
        Assert.Equal(["Pinned", "PanelItem.astro", "Frequent"], KeytermsSelector.Select(terms,
            maxTerms: 3, context: "chat panel-item.astro"));
    }
}
