using System.Text.RegularExpressions;
using DictationApp.Core.Dictionary;

namespace DictationApp.Core.Cleanup;

public static class WritingRules
{
    private static readonly Dictionary<string, string> Acronyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["by the way"] = "btw", ["oh my god"] = "omg", ["to be honest"] = "tbh", ["i don't know"] = "idk",
        ["i do not know"] = "idk", ["in my opinion"] = "imo", ["for your information"] = "fyi",
        ["not going to lie"] = "ngl", ["to be fair"] = "tbf", ["laughing out loud"] = "lol",
    };

    public static bool IsAcronym(string word) => Acronyms.Values.Contains(word, StringComparer.OrdinalIgnoreCase);

    // A cleaner can mistake the chosen opening for filler. Restore only an explicit, unretracted opener.
    internal static string Finish(string local, string answer, PostProcessRequest request, string? raw = null)
    {
        var text = Apply(answer, request, local: local, raw: raw);
        var opening = local.Split(new[] { ' ', ',', '!', '.' }, 2)[0];
        if (!request.Acronyms || opening is not ("btw" or "fyi" or "imo" or "tbh" or "omg" or "ngl" or "tbf") ||
            !local.StartsWith(opening + ", ", StringComparison.Ordinal) || text.Contains('\n') ||
            OutputValidator.Words(text).Contains(opening))
        {
            return text;
        }

        // Match the original case when the model capitalised the word immediately after the opening.
        var rest = local[(opening.Length + 2)..];
        if (rest.Length > 0 && char.IsLower(rest[0]) && text.StartsWith(rest.Split(' ')[0], StringComparison.OrdinalIgnoreCase))
        {
            text = rest[0] + text[1..];
        }

        return opening + ", " + text;
    }

    // A model can ignore the instruction to write phrases out. Keep abbreviations the speaker actually used.
    internal static bool IntroducesDisabledShortening(string raw, string answer, PostProcessRequest request)
    {
        if (!request.Concise || !request.RuleShortening)
        {
            return false;
        }

        bool Disabled(string word) => word switch
        {
            "eve" or "tmrw" or "prob" => !request.ClipWords || request.Tone != Tone.Casual,
            _ => !request.Acronyms && IsAcronym(word),
        };

        var spoken = OutputValidator.Words(raw).Where(Disabled).ToList();
        return OutputValidator.Words(answer).Where(Disabled).Any(word => !spoken.Remove(word));
    }

    private const RegexOptions IgnoreCase = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Reply = new(@"^(?:yes|no|thanks|thank you|thanks very much|thank you very much|no problem|ok(?:ay)?|sure|sounds good|see you(?: later| tomorrow)?|on my way|got it|that works|all good|good morning|good night|i[’']m here|by the way|i (?:do not|don[’']t) know|oh my god|to be honest)$", IgnoreCase);
    private static readonly Regex Complex = new(
        @"\b(?:u+m+|u+h+|erm+|er|ah|actually|sorry|wait|instead|rather|i mean|you know|correction|make that|" +
        @"bullet|first|second|third|because|although|unless|however)\b|(?:\S\s+no\b|\bno,)|" +
        @"\b([\p{L}]+)\s+\1\b|[.!?]\s+\S|[;:\r\n…]|\.{2}|[-—]\s", IgnoreCase);
    private static readonly Regex SpecificDateOrCount = new(@"\b(?:mon(?:day)?|tue(?:sday)?|wed(?:nesday)?|thu(?:rsday)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?|jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|jun(?:e)?|jul(?:y)?|aug(?:ust)?|sep(?:tember)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?|hundred|thousand|million|billion)\b", IgnoreCase);
    private static readonly Regex KeepPeriod = new(@"(?:\.{2,}|\b(?:[a-z]\.){2,}|\b(?:mr|mrs|dr|ms|prof|etc|vs|inc|jr|sr)\.)$", IgnoreCase);
    private static readonly Regex Literal = new("""```[\s\S]*?```|`[^`\n]+`|"[^"\n]+"|“[^”\n]+”|(?<![\p{L}\p{N}])[‘'][^'’\n]+[’'](?![\p{L}\p{N}])|(?<!\S)\S*[/@#=\x5c]\S+|(?:https?://|www\.|[@#])\S+|\b[\p{L}_][\p{L}\p{N}_]*\([^()\n]*\)""", IgnoreCase);
    private static readonly Regex Protected = new("""(?<![\p{L}\p{N}])(?:[\p{L}\p{N}]+[.:_/@=+\x5c\-])+[\p{L}\p{N}_]+(?:\S*?[\p{L}\p{N}/])?(?=\s|[,.!?;:)]|$)""", IgnoreCase);

    internal static bool HasCustomHint(PostProcessRequest request) =>
        request.AppHint?.Trim() is not (null or "" or "This is a chat message." or "This is an email." or "This is a document." or "This is a code editor." or "This is a terminal.");

    // A short heading and a count plus a single item per bullet need no remote rewrite.
    private static readonly Regex CountedBullets = new(@"\A(?:[\p{L} -]{1,48}:\n)?- [0-9]{1,6} [\p{L}-]+(?:\n- [0-9]{1,6} [\p{L}-]+){1,11}\z");

    // The transcriber has already punctuated a short reply. Let the model handle rewrites and joined turns.
    internal static bool CanFinishLocally(string text, PostProcessRequest request)
    {
        if (!request.Fast || request.Tone == Tone.Formal || request.Level == CleanupLevel.High ||
            request.AppHint?.Trim() is not (null or "" or "This is a chat message.") ||
            (request.PauseMarkedTranscript is { } marked && marked != text))
        {
            return false;
        }

        var reply = text.Trim();
        if (reply.Length <= 512 && reply.Contains("bullet point", StringComparison.OrdinalIgnoreCase))
        {
            return CountedBullets.IsMatch(Format(reply, request));
        }

        return reply.Length is > 1 and <= 120 && (reply[^1] is '.' or '!' or '?' || Reply.IsMatch(reply)) && reply.Any(char.IsLetter) &&
            reply.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 16 && !Complex.IsMatch(reply) &&
            !SpecificDateOrCount.IsMatch(reply) && !DetailGuard.HasNumber(reply) && !SpokenCommandNormaliser.HasCommand(reply);
    }

    public static string Format(string text, PostProcessRequest request) => Apply(text, request, normalise: true);

    // Never interpret the model's punctuation a second time. Both paths use the same literal, single-pass replacements.
    internal static string Apply(string text, PostProcessRequest request, bool normalise = false, string? local = null, string? raw = null)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (request.Acronyms || (request.Concise && !request.RuleShortening))
        {
            foreach (var (phrase, acronym) in Acronyms)
            {
                pairs[phrase] = pairs[acronym] = acronym;
            }
        }

        if (request.ClipWords && request.Tone == Tone.Casual)
        {
            pairs["evening"] = "eve";
            pairs["tomorrow"] = "tmrw";
            pairs["probably"] = "prob";
        }

        var corrections = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in request.Replacements.Split('\n'))
        {
            var parts = line.Split("=>", 2, StringSplitOptions.TrimEntries);
            if (parts.Length == 2 && parts[0].Length > 0 && parts[1].Length > 0)
            {
                corrections[Key(parts[0])] = parts[1];
            }
        }

        // The model can respell a correction source. Only add aliases for phrases actually dictated.
        // An explicit correction for the British spelling always wins.
        if (raw != null && corrections.Count != 0 && request.IsEnglish != false)
        {
            var prose = Literal.Replace(raw, " ");
            foreach (Match match in PhrasePattern(corrections.Keys).Matches(prose))
            {
                var source = Key(match.Value);
                if (corrections.TryGetValue(source, out var replacement))
                {
                    corrections.TryAdd(BritishSpelling.ForComparison(source), replacement);
                }
            }
        }

        // Mask code, links, quotes and dictionary terms before commands, capitalisation or phrase substitution.
        var marker = "\uE001";
        while (text.Contains(marker, StringComparison.Ordinal) || request.Replacements.Contains(marker, StringComparison.Ordinal)
            || request.Keyterms.Any(t => t.Contains(marker, StringComparison.Ordinal)))
        {
            marker += "\uE001";
        }

        var spans = new List<string>();
        string Restore(string value) => value.Contains(marker, StringComparison.Ordinal)
            ? Regex.Replace(value, marker + "_([0-9]+)_" + marker,
                m => spans[int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)])
            : value;

        string Protect(string value)
        {
            spans.Add(Restore(value));
            return marker + "_" + (spans.Count - 1) + "_" + marker;
        }

        var terms = request.Keyterms.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(t => t, StringComparer.OrdinalIgnoreCase);
        var s = Literal.Replace(text, m => Protect(TechnicalVocabulary.RestoreInline(m.Value, local, terms)));
        if (corrections.Count != 0)
        {
            s = PhrasePattern(corrections.Keys).Replace(s, m => Protect(corrections.GetValueOrDefault(Key(m.Value), m.Value)));
        }

        s = TechnicalVocabulary.Protect(s, terms, value => Protect(corrections.GetValueOrDefault(Key(value), value)));
        s = Protected.Replace(s, m => Protect(terms.GetValueOrDefault(m.Value, m.Value)));
        if (terms.Count != 0)
        {
            s = PhrasePattern(terms.Keys).Replace(s, m => Protect(terms.GetValueOrDefault(m.Value, m.Value)));
        }

        if (normalise)
        {
            s = SpokenCommandNormaliser.Normalise(s);
            s = BritishSpelling.Apply(s, request.IsEnglish);
        }

        if (pairs.Count != 0)
        {
            s = PhrasePattern(pairs.Keys).Replace(s, m => pairs.GetValueOrDefault(Key(m.Value), m.Value));
        }

        if (request.OmitPeriod && s.Length > 1 && s.EndsWith('.') && !KeepPeriod.IsMatch(s))
        {
            s = s[..^1];
        }

        return Restore(s);
    }

    private static string Key(string text) => text.Replace('’', '\'').Replace('‘', '\'');

    private static Regex PhrasePattern(IEnumerable<string> keys)
    {
        var phrases = keys.OrderByDescending(k => k.Length).Select(k => Regex.Escape(Key(k)).Replace("'", "['’‘]", StringComparison.Ordinal));
        return new Regex(@"(?<![\p{L}\p{N}_/.@:#=\-])(?:" + string.Join("|", phrases) + @")(?![\p{L}\p{N}_/@=\-]|[.:][\p{L}\p{N}_])", IgnoreCase);
    }
}
