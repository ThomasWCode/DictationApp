using System.Text.RegularExpressions;

namespace DictationApp.Core.Cleanup;

internal static class BritishSpelling
{
    private static readonly Regex Word = new(@"(?<![\p{L}\p{N}_/.@:#=+\x5c-])[a-zA-Z]+(?![\p{L}\p{N}_/@=+\x5c(-]|\.[\p{L}\p{N}_]|[ \t]*[=:])");
    private static readonly Dictionary<string, string> Spellings = BuildSpellings();

    // Only known word forms. Leave context-dependent choices such as program and licence to the model.
    private static Dictionary<string, string> BuildSpellings()
    {
        var words = new Dictionary<string, string>(StringComparer.Ordinal);
        void Add(string us, string uk, params string[] endings)
        {
            foreach (var ending in endings)
            {
                words.Add(us + ending, uk + ending);
            }
        }

        Add("armor", "armour", "", "ed");
        Add("odor", "odour", "", "s");
        Add("harbor", "harbour", "", "s", "ed", "ing");
        Add("jewelry", "jewellery", "");
        Add("plow", "plough", "", "s", "ed", "ing");
        Add("catalog", "catalogue", "", "s");
        Add("dialog", "dialogue", "", "s");
        Add("aluminum", "aluminium", "");
        Add("cozy", "cosy", "");
        Add("color", "colour", "", "s", "ed", "ing", "ful", "less");
        Add("favor", "favour", "", "s", "ed", "ing", "ite", "ites", "able", "ably");
        Add("behavior", "behaviour", "", "s", "al");
        Add("neighbor", "neighbour", "", "s", "ing", "hood", "hoods");
        Add("honor", "honour", "", "s", "ed", "ing", "able");
        Add("labor", "labour", "", "s", "ed", "ing");
        Add("flavor", "flavour", "", "s", "ed", "ing");
        Add("humor", "humour", "", "s", "ed", "ing");
        Add("rumor", "rumour", "", "s", "ed");
        Add("center", "centre", "", "s");
        Add("center", "centr", "ed", "ing");
        Add("theater", "theatre", "", "s");
        Add("liter", "litre", "", "s");
        Add("kilometer", "kilometre", "", "s");
        Add("centimeter", "centimetre", "", "s");
        Add("millimeter", "millimetre", "", "s");
        Add("defense", "defence", "", "s");
        Add("offense", "offence", "", "s");
        Add("gray", "grey", "", "s");
        Add("travel", "travell", "ed", "ing", "er", "ers");
        Add("cancel", "cancell", "ed", "ing");
        Add("model", "modell", "ed", "ing");
        Add("label", "labell", "ed", "ing");
        Add("analyz", "analys", "e", "es", "ed", "ing");
        Add("organiz", "organis", "er", "ers", "ation", "ations", "ational");
        Add("synchronization", "synchronisation", "");
        Add("optimization", "optimisation", "");
        Add("customization", "customisation", "");
        Add("initialization", "initialisation", "");
        foreach (var stem in "apolog author capital categor character critic custom emphas final initial local maxim memor minim normal optim organ priorit real recogn reorgan special standard styl summar synchron util visual".Split(' '))
        {
            Add(stem + "iz", stem + "is", "e", "es", "ed", "ing");
        }

        return words;
    }

    internal static string Apply(string text) => Word.Replace(text, match =>
    {
        var word = match.Value;
        if (!Spellings.TryGetValue(word.ToLowerInvariant(), out var spelling))
        {
            return word;
        }

        if (word.All(char.IsUpper))
        {
            return spelling.ToUpperInvariant();
        }

        return word.Skip(1).Any(char.IsUpper) ? word : word[0] + spelling[1..];
    });
}
