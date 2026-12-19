using System.Text;
using System.Text.RegularExpressions;

namespace DictationApp.Core.Cleanup;

/// <summary>
/// Pure. Turns spoken enumerations into a numbered list, one item per line. Recognised markers are
/// "1." / "1)" / "1:" at a word boundary and the phrases "number one", "point one", "item one" (words or
/// digits). A list needs at least two markers in ascending order starting at 1, so "version 1.2" and a lone
/// "number one priority" are left alone. Trailing "and" / "then" / "," before the next item is dropped.
/// </summary>
public static partial class ListFormatter
{
    private static readonly Dictionary<string, int> Words = new(StringComparer.OrdinalIgnoreCase)
    {
        ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7,
        ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12,
    };

    private static readonly string[] Ordinals = "first|second|third|fourth|fifth|sixth|seventh|eighth|ninth|tenth|eleventh|twelfth".Split('|');
    private static readonly Regex Natural = new(@"\b(" + string.Join("|", Ordinals.Concat(Words.Keys)) + @")\b[,:]?(?=\s+\S)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Introduction = new(@"(?:[.:!?]|\b(?:list|steps|things|items|points|tasks|reasons|options))\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex Rank = new(@"^\s+(?:place|prize|class|name|time|day|year|person|choice|floor|half|attempt|priority|item|point)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Bare counts need punctuation after the markers. Ordinals also work with a clear lead-in or a third item.
    private static List<(int Index, int Length, int Value)> NaturalMarkers(string text)
    {
        var markers = new List<(int Index, int Length, int Value)>();
        foreach (Match m in Natural.Matches(text))
        {
            var word = m.Groups[1].Value.ToLowerInvariant();
            var ordinal = Array.IndexOf(Ordinals, word) + 1;
            var value = ordinal > 0 ? ordinal : Words[word];
            if (value != markers.Count + 1 || (ordinal == 0 && m.Value[^1] is not (',' or ':')))
            {
                continue;
            }

            if ((value == 1 && m.Index > 0 && !Introduction.IsMatch(text[..m.Index])) ||
                (ordinal > 0 && Rank.IsMatch(text[(m.Index + m.Length)..]) && m.Value[^1] is not (',' or ':')))
            {
                continue;
            }

            markers.Add((m.Index, m.Length, value));
        }

        if (markers.Count == 2 && markers[0].Index == 0 && text[..markers[1].Index].IndexOfAny([',', ':', '.', '!', '?']) < 0)
        {
            return [];
        }

        return markers;
    }

    // A transcriber can end a turn between the count and the item ("- 2. Cables.").
    // Join only a count at the start of a bullet. Keep decimals, numbered lists and mixed-case names.
    private static readonly Regex SplitBullet = new(@"(?m)^([ \t]*[-*•][ \t]+[0-9]+)\.[ \t]+([\p{L}][\p{L}\p{N}'’\-]*|\uE001)(?:\.(?=[ \t]*\r?$))?");

    internal static string JoinBulletQuantities(string text) => SplitBullet.Replace(text, m =>
    {
        var item = m.Groups[2].Value;
        if (item.Length > 1 && char.IsUpper(item[0]) && item.Skip(1).All(char.IsLower))
        {
            item = item.ToLowerInvariant();
        }

        return m.Groups[1].Value + " " + item;
    });

    public static string Format(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        text = JoinBulletQuantities(text);
        var markers = Marker().Matches(text)
            .Select(m => (m.Index, m.Length, Value: ValueOf(m)))
            .Where(m => m.Value > 0)
            .ToList();
        if (markers.Count < 2)
        {
            markers = NaturalMarkers(text);
            if (markers.Count < 2)
            {
                return text;
            }
        }

        // Collect ascending runs 1, 2, 3, ... in text order; a run of at least two markers is a list.
        var runs = new List<List<(int Index, int Length, int Value)>>();
        List<(int Index, int Length, int Value)>? current = null;
        foreach (var marker in markers)
        {
            if (marker.Value == 1)
            {
                current = [marker];
                runs.Add(current);
            }
            else if (current is not null && marker.Value == current[^1].Value + 1)
            {
                current.Add(marker);
            }
            else
            {
                current = null;
            }
        }

        var listMarkers = runs.Where(r => r.Count >= 2).SelectMany(r => r).OrderBy(m => m.Index).ToList();
        if (listMarkers.Count == 0)
        {
            return text;
        }

        var sb = new StringBuilder(text.Length + listMarkers.Count * 4);
        var pos = 0;
        foreach (var marker in listMarkers)
        {
            var before = text[pos..marker.Index];
            before = TrailingJoiner().Replace(before, string.Empty);
            sb.Append(before);
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }

            sb.Append(marker.Value).Append(". ");
            pos = marker.Index + marker.Length;
            // Skip whitespace and a stray punctuation mark right after the marker ("number one, buy milk").
            while (pos < text.Length && (char.IsWhiteSpace(text[pos]) || text[pos] is ',' or ':'))
            {
                pos++;
            }
        }

        sb.Append(text[pos..]);
        return sb.ToString().Trim();
    }

    private static int ValueOf(Match m)
    {
        if (m.Groups["d"].Success)
        {
            return int.Parse(m.Groups["d"].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        var w = m.Groups["w"].Value;
        if (int.TryParse(w, out var n))
        {
            return n;
        }

        return Words.TryGetValue(w, out var v) ? v : 0;
    }

    [GeneratedRegex(@"(?<![\w.,])(?:(?<d>\d{1,2})[.):](?=\s)|\b(?:number|point|item)\s+(?<w>one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|\d{1,2})\b(?![.,]?\d))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Marker();

    [GeneratedRegex(@"[\s,]*\b(?:and then|and|then)\b[\s,]*$|[\s,]+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingJoiner();
}
