using System.Text.Json;
using DictationApp.Core.Abstractions;
using DictationApp.Core.Cleanup;
using DictationApp.Core.Dictionary;
using DictationApp.Core.Rules;
using DictationApp.Core.Settings;

namespace DictationApp.Core.Tests;

public class WritingProfileTests
{
    [Theory]
    [InlineData("WhatsApp.exe", null, Tone.Casual, true)]
    [InlineData("WhatsApp", null, Tone.Neutral, false)]
    [InlineData("browser", "https://web.whatsapp.com", Tone.Casual, true)]
    [InlineData("browser", "notwhatsapp.com", Tone.Casual, false)]
    public void Default_acronyms_require_casual_whatsapp(string process, string? url, Tone tone, bool expected)
    {
        var context = ForegroundContext.Unknown with { ProcessName = process, Url = url };
        var rule = AppRulesResolver.Resolve(context, [], tone, CleanupLevel.None, PasteMode.CtrlV);
        Assert.Equal(expected, rule.Acronyms);
        Assert.True(rule.Fast);
        Assert.False(rule.ClipWords || rule.OmitPeriod || rule.Concise);
    }

    [Fact]
    public void Tone_chip_changes_the_acronym_default_but_never_overrides_an_explicit_setting()
    {
        var context = ForegroundContext.Unknown with { ProcessName = "WhatsApp" };
        var rule = new AppRule { ProcessGlob = "WhatsApp", Tone = Tone.Formal };
        ResolvedRule Resolve() => AppRulesResolver.Resolve(context, [rule], Tone.Neutral, CleanupLevel.Light, PasteMode.CtrlV, Tone.Casual);
        Assert.True(Resolve().Acronyms);
        rule.Acronyms = false;
        Assert.False(Resolve().Acronyms);
    }

    [Fact]
    public void Url_overrides_one_phrase_and_inherits_other_values()
    {
        var context = ForegroundContext.Unknown with { ProcessName = "browser", Url = "chat.example" };
        var rule = AppRulesResolver.Resolve(context, [
            new() { ProcessGlob = "browser", Acronyms = true, Fast = false, ClipWords = true, Replacements = "x => old\ny => keep" },
            new() { UrlHost = "chat.example", Acronyms = false, Concise = true, OmitPeriod = true, Replacements = "X => new" },
        ], Tone.Casual, CleanupLevel.Light, PasteMode.CtrlV);
        Assert.False(rule.Acronyms);
        Assert.False(rule.Fast);
        Assert.True(rule.ClipWords && rule.Concise && rule.OmitPeriod);
        Assert.Equal("x => new\ny => keep", rule.Replacements);
    }

    [Fact]
    public void Export_contains_only_portable_data_and_preserves_rule_changes()
    {
        var settings = new AppSettings
        {
            Dictionary = [new() { Term = "Test", UseCount = 19, Starred = true }],
            AppRules = [new() { ProcessGlob = "editor", Tone = Tone.Formal, PasteMode = PasteMode.CtrlShiftV }],
        };
        var edits = new SettingsEditTracker();
        edits.Reset(settings, settings.Dictionary, settings.AppRules);
        settings.AppRules[0].Fast = false;
        var diff = edits.Diff(settings.DefaultTone, settings.DefaultCleanupLevel, settings.Hotkey, settings.Dictionary, settings.AppRules);
        Assert.False(Assert.Single(diff.Rules!).Fast);
        var json = WritingProfile.Export(settings.Dictionary, "a => b", settings.AppRules);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal(["version", "terms", "replacements", "rules"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["term", "starred"], root.GetProperty("terms")[0].EnumerateObject().Select(p => p.Name));
        Assert.Equal("Formal", root.GetProperty("rules")[0].GetProperty("tone").GetString());
        List<AppRule> rules = [];
        var result = WritingProfile.Import(json, [], "", rules);
        Assert.Equal("a => b", result.Replacements);
        Assert.Equal(PasteMode.CtrlShiftV, Assert.Single(rules).PasteMode);
        Assert.False(rules[0].Fast);
    }

    [Fact]
    public void Android_profile_keeps_existing_counts_and_skips_package_rules()
    {
        const string json = """
            {"version":1, "terms":[{"term":"test","starred":true}], "replacements":"it's => new",
             "rules":[{"packageGlob":"sample.app","insertMethod":"Direct"},
                      {"urlHost":"chat.example","tone":"Casual","acronyms":true,"fast":false}]}
            """;
        List<DictionaryTerm> terms = [new() { Term = "Test", UseCount = 3 }];
        List<AppRule> rules = [new() { UrlHost = "CHAT.EXAMPLE" }, new() { ProcessGlob = "editor" }];
        var result = WritingProfile.Import(json, terms, "it’s => old", rules);
        Assert.Equal(1, result.Skipped);
        Assert.Equal("it's => new", result.Replacements);
        Assert.Equal(3, Assert.Single(terms).UseCount);
        Assert.True(terms[0].Starred);
        Assert.Equal(2, rules.Count);
        Assert.True(rules[0].Acronyms);
        Assert.False(rules[0].Fast);
        Assert.Equal("editor", rules[1].ProcessGlob);
    }

    [Fact]
    public void Invalid_profile_leaves_terms_untouched()
    {
        List<DictionaryTerm> terms = [];
        const string json = """
            {"version":1,"terms":[{"term":"added"}],"replacements":"a =>","rules":[]}
            """;
        Assert.Throws<JsonException>(() => WritingProfile.Import(json, terms, "", []));
        Assert.Empty(terms);
    }

    [Fact]
    public void Settings_edits_keep_pairs_saved_in_correct_last()
    {
        var baseline = "a => one\nb => two\nc => three";
        var latest = "a => one\nb => new\nc => three\nd => four";
        Assert.Equal("a => edited\nb => new\nd => four", CorrectionPairs.ApplyEdits(baseline, "a => edited\nb => two", latest));
    }
}
