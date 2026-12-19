using System.Globalization;
using System.Text.RegularExpressions;

namespace DictationApp.Core.Cleanup;

/// <summary>Compare concrete details after removing commands, numbering and explicit corrections.</summary>
internal static class DetailGuard
{
    private static readonly Regex Marker = new(@"(?m)^[ \t]*(?:[-*•]|[0-9]{1,2}[.)])[ \t]+");
    private static readonly Regex Correction = new(@"\b[\p{L}\d]+[, ]+(?:no,? i mean|i mean|sorry|correction|no,|(?<=, )no|no(?= \d)|(?:actually[, ]+)?make that)[, ]+(?=[\p{L}\d])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex RevisedQuantity = new(@"\b\d+(?:[.,]\d+)?(?: +([\p{L}]+))?[.!?, ]+(?:actually[, ]+)?make that +(\d+(?:[.,]\d+)?)(?: +\1)?(?=[.,!? ]|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex DateWord = new(@"\b(?:monday|tuesday|wednesday|thursday|friday|saturday|sunday|today|tomorrow|yesterday|tonight|noon|midnight)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Negative = new(@"\b(?:no|not|never|nothing|neither|nobody|none|without|nowhere|nor)\b");
    private static readonly string[] Small = "zero one two three four five six seven eight nine ten eleven twelve thirteen fourteen fifteen sixteen seventeen eighteen nineteen".Split(' ');
    private static readonly string[] Tens = "twenty thirty forty fifty sixty seventy eighty ninety".Split(' ');
    private static readonly Regex NumberWords = new(@"\b(?:(" + string.Join("|", Tens) + @")(?:[ -](" + string.Join("|", Small[1..10]) + @"))?|" + string.Join("|", Small) + @")\b");
    private static readonly Dictionary<string, string> Units = "mg milligram milligrams|g gram grams|kg kilogram kilograms kilo kilos|lb lbs pound pounds|km kilometre kilometres kilometer kilometers|m metre metres meter meters|cm centimetre centimetres centimeter centimeters|mm millimetre millimetres millimeter millimeters|mi mile miles|ml millilitre millilitres milliliter milliliters|l litre litres liter liters|s sec secs second seconds|min mins minute minutes|h hr hrs hour hours|day days|week weeks|month months|year years|% percent|am|pm|°c celsius|°f fahrenheit|mb|gb|tb|mph|kph|usd dollars dollar|euros euro"
        .Split('|').SelectMany(g => g.Split(' ').Select(w => (Word: w, Unit: g.Split(' ')[0]))).ToDictionary(p => p.Word, p => p.Unit);
    private static readonly Regex Quantity = new(@"([$£€]?[+\-−]?\d+(?:[.,:/]\d+)*)(?:\s*(" + string.Join("|", Units.Keys) + @")(?![\p{L}]))?");

    internal static bool HasNumber(string text) => text.Any(char.IsDigit) || NumberWords.IsMatch(text.ToLowerInvariant());

    internal static string Canonical(string text)
    {
        // "45 boxes. Actually, make that 54 [boxes]." Keep the unit even if only the number was repeated.
        text = RevisedQuantity.Replace(text, m => $"{m.Groups[2].Value} {m.Groups[1].Value}".TrimEnd());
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
        var before = Canonical(source);
        var after = Canonical(answer);
        if (!Quantities(before).SequenceEqual(Quantities(after)))
        {
            return "changed-quantity";
        }

        if (!DateWord.Matches(before).Select(m => m.Value).SequenceEqual(DateWord.Matches(after).Select(m => m.Value), StringComparer.OrdinalIgnoreCase))
        {
            return "changed-date";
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
                return OutputValidator.Words(Canonical(text[start..(end < 0 ? text.Length : end)]));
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

    private static IEnumerable<string> Quantities(string text)
    {
        var converted = NumberWords.Replace(text.ToLowerInvariant(), m =>
        {
            var n = m.Groups[1].Success
                ? 10 * (Array.IndexOf(Tens, m.Groups[1].Value) + 2) + Math.Max(0, Array.IndexOf(Small, m.Groups[2].Value))
                : Array.IndexOf(Small, m.Value);
            return n.ToString(CultureInfo.InvariantCulture);
        });
        return Quantity.Matches(converted).Select(m => m.Groups[1].Value.Replace('−', '-') + Units.GetValueOrDefault(m.Groups[2].Value, ""));
    }
}
