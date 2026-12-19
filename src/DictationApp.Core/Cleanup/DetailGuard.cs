using System.Globalization;
using System.Text.RegularExpressions;

namespace DictationApp.Core.Cleanup;

/// <summary>Compare concrete details after removing commands, numbering and explicit corrections.</summary>
internal static class DetailGuard
{
    private static readonly Regex Marker = new(@"(?m)^[ \t]*(?:[-*•]|[0-9]{1,2}[.)])[ \t]+");
    private static readonly Regex Correction = new(@"\b[\p{L}\d]+[, ]+(?:no,? i mean|i mean|sorry|correction|no,|(?<=, )no|no(?= \d)|(?:actually[, ]+)?make that)[, ]+(?=[\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // Allow a pause or dash around the correction, but never consume a minus sign on the revised value.
    private static readonly Regex RevisedQuantity = new(
        @"(?<![\p{L}\d])[$£€]?[+\-−]?\d+(?:[.,:/]\d+)*(?: *([\p{L}]+|%|°[cf]))?" +
        @"[.!?,:;—– ]+(?:actually[, ]+)?(?:make that|no(?:,? i mean)?|sorry|i mean|correction)[.!?,:;—– ]+" +
        @"([$£€]?[+\-−]?\d+(?:[.,:/]\d+)*)(?= *([\p{L}]+|%|°[cf])|[.!?,:;—– ]|$)");
    private const string DatePattern = @"\b(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday|today|tomorrow|yesterday|tonight|noon|midnight)\b";
    private static readonly Regex DateWord = new(DatePattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RevisedPhrase = new(
        @"\b(?:the|an?) +([\p{L}]+) +((?:[\p{L}]+ +){1,3}" + DatePattern +
        @")[.?!,]+ +(?:sorry[, ]+)?(?:i mean|make that|correction)[, ]+(?:the|an?) +([\p{L}]+) +\2\b");
    private static readonly Regex Negative = new(@"\b(?:no|not|never|nothing|neither|nobody|none|without|nowhere|nor)\b");
    private static readonly string[] Small = "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen".Split(' ');
    private static readonly string[] Tens = "twenty thirty forty fifty sixty seventy eighty ninety".Split(' ');
    private static readonly Regex NumberWords = new(@"\b(?:(" + string.Join("|", Tens) + @")(?:[ -](" + string.Join("|", Small[1..10]) + @"))?|" + string.Join("|", Small) + @")\b");
    private static readonly Regex GroupedDigits = new(@"(?<![\d.,])[1-9]\d{0,2}(?:,\d{3})+(?!\d|,\d)");
    private static readonly Regex Sign = new(@"\b(negative|minus|plus) +(?=\d)");
    private static readonly Regex Article = new(@"\ba (?=(?:hundred|thousand|million|billion)\b)");
    private static readonly (Regex Pattern, long Factor)[] Scales =
    [
        Scale("hundred", 100, 2), Scale("thousand", 1_000, 3),
        Scale("million", 1_000_000, 6), Scale("billion", 1_000_000_000, 9),
    ];
    private static readonly Dictionary<string, string> Units = "mg milligram milligrams|g gram grams|kg kilogram kilograms kilo kilos|lb lbs pound pounds|km kilometre kilometres kilometer kilometers|m metre metres meter meters|cm centimetre centimetres centimeter centimeters|mm millimetre millimetres millimeter millimeters|mi mile miles|ml millilitre millilitres milliliter milliliters|l litre litres liter liters|s sec secs second seconds|min mins minute minutes|h hr hrs hour hours|day days|week weeks|month months|year years|% percent|am|pm|°c celsius|°f fahrenheit|mb|gb|tb|mph|kph|usd dollars dollar|euros euro"
        .Split('|').SelectMany(g => g.Split(' ').Select(w => (Word: w, Unit: g.Split(' ')[0]))).ToDictionary(p => p.Word, p => p.Unit);
    private static readonly Regex Quantity = new(@"([$£€]?[+\-−]?\d+(?:[.,:/]\d+)*)(?:\s*(" + string.Join("|", Units.Keys) + @")(?![\p{L}]))?");

    internal static bool HasNumber(string text) => text.Any(char.IsDigit) || NumberWords.IsMatch(text.ToLowerInvariant());

    internal static string Canonical(string text, HashSet<string>? revisedTerms = null)
    {
        // Resolve the whole quantity before the single-word correction can leave its old number behind.
        text = RevisedQuantity.Replace(NormaliseNumbers(text), m => m.Groups[3].Success
            ? m.Groups[2].Value
            : $"{m.Groups[2].Value} {m.Groups[1].Value}".TrimEnd());
        // Only retract a repeated dated phrase when the correction repeats the same noun and date.
        text = RevisedPhrase.Replace(text, m =>
        {
            revisedTerms?.Add(m.Groups[1].Value);
            revisedTerms?.Add(m.Groups[3].Value);
            return m.Groups[3].Value + " " + m.Groups[2].Value;
        });
        var corrected = Correction.Replace(text, "");
        return IsList(corrected) ? Marker.Replace(corrected, "") : corrected;
    }

    private static bool IsList(string text)
    {
        var first = Marker.Match(text);
        if (!first.Success)
        {
            return false;
        }

        var prefix = first.Value.Trim();
        return prefix is "-" or "*" or "•" ||
            (prefix is "1." or "1)" && first.NextMatch().Value.Trim() is "2." or "2)");
    }

    internal static string? Check(string source, string answer)
    {
        // Only the speaker can retract a quantity. A model reply must already contain the final value.
        if (RevisedQuantity.IsMatch(NormaliseNumbers(answer)))
        {
            return "unresolved-correction";
        }

        var revisedTerms = new HashSet<string>(StringComparer.Ordinal);
        var before = Canonical(source, revisedTerms);
        var after = Canonical(answer);
        if (!Quantities(before).SequenceEqual(Quantities(after)))
        {
            return "changed-quantity";
        }

        if (!DateWord.Matches(before).Select(m => m.Value).SequenceEqual(DateWord.Matches(after).Select(m => m.Value), StringComparer.OrdinalIgnoreCase))
        {
            return "changed-date";
        }

        if (revisedTerms.Count > 0)
        {
            // The retracted word may still be correct for another date. Keep both words in date order.
            bool Relevant(string word) => revisedTerms.Contains(word) || DateWord.IsMatch(word);
            if (!OutputValidator.Words(before).Where(Relevant).SequenceEqual(OutputValidator.Words(after).Where(Relevant)))
            {
                return "changed-correction";
            }
        }

        if (!Negatives(before).SequenceEqual(Negatives(after)))
        {
            return "changed-negation";
        }

        if (IsList(source))
        {
            var items = Marker.Matches(source);
            var outputItems = Marker.Matches(answer);
            if (outputItems.Count != items.Count)
            {
                return "missing-item";
            }

            static List<string> Item(string text, Match m)
            {
                var start = m.Index + m.Length;
                var end = text.IndexOf('\n', start);
                // A matching count cannot prove that the item itself survived.
                return OutputValidator.Words(Canonical(text[start..(end < 0 ? text.Length : end)]))
                    .Where(word => word.Any(char.IsLetter)).ToList();
            }

            var input = items.Select(m => Item(source, m)).ToList();
            var counts = input.SelectMany(words => words.Distinct()).GroupBy(w => w).ToDictionary(g => g.Key, g => g.Count());
            for (var i = 0; i < input.Count; i++)
            {
                // A shared verb such as "buy" cannot prove the right item survived at this position.
                var unique = input[i].Where(w => counts[w] == 1).ToList();
                var expected = unique.Count > 0 ? unique : input[i];
                if (expected.Count != 0 && !Item(answer, outputItems[i]).Any(expected.Contains))
                {
                    return "missing-item";
                }
            }
        }

        return null;
    }

    private static IEnumerable<string> Negatives(string text) =>
        Negative.Matches(string.Join(" ", OutputValidator.Words(text))).Select(m => m.Value);

    private static (Regex Pattern, long Factor) Scale(string name, long factor, int digits) =>
        (new Regex(@"(?<![\p{L}\d.,])([1-9][0-9]{0,2})[ -]" + name + @"(?:[ -](?:and )?([1-9][0-9]{0," + (digits - 1) + @"})(?!\d|[.,]\d|[ -]" + name + @"\b))?\b"), factor);

    private static string NormaliseNumbers(string text)
    {
        text = GroupedDigits.Replace(text.ToLowerInvariant(), m => m.Value.Replace(",", "", StringComparison.Ordinal));
        text = Article.Replace(text, "one ");
        text = NumberWords.Replace(text, m =>
        {
            var n = m.Groups[1].Success
                ? 10 * (Array.IndexOf(Tens, m.Groups[1].Value) + 2) + Math.Max(0, Array.IndexOf(Small, m.Groups[2].Value))
                : Array.IndexOf(Small, m.Value);
            return n.ToString(CultureInfo.InvariantCulture);
        });
        // Fold smaller scales first. Only a scale word can join groups, so "one two" stays two numbers.
        foreach (var (pattern, factor) in Scales)
        {
            text = pattern.Replace(text, m =>
            {
                var leading = long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var trailing = m.Groups[2].Success ? long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                return (leading * factor + trailing).ToString(CultureInfo.InvariantCulture);
            });
        }

        return Sign.Replace(text, m => m.Groups[1].Value == "plus" ? "+" : "-");
    }

    private static IEnumerable<string> Quantities(string text) =>
        Quantity.Matches(text).Select(m => m.Groups[1].Value.Replace('−', '-') + Units.GetValueOrDefault(m.Groups[2].Value, ""));
}
