using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace _5000Hours.Services;

public sealed record ParsedStat(
    string Key,
    string DisplayName,
    string OriginalValue,
    double? NumericValue,
    string? Unit,
    string? TextValue);

public sealed record ParsedInfobox(
    string TemplateName,
    IReadOnlyDictionary<string, string> Fields,
    IReadOnlyList<ParsedStat> Stats);

public static partial class WikiCatalogParser
{
    private static readonly HashSet<string> NonStatFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "image", "image size", "icon", "icon size", "map", "map image", "id", "node",
        "name", "caption", "logo", "image caption"
    };

    public static ParsedInfobox? ParseInfobox(string wikitext)
    {
        for (var start = 0; start < wikitext.Length - 1; start++)
        {
            if (wikitext[start] != '{' || wikitext[start + 1] != '{')
            {
                continue;
            }

            var nameStart = start + 2;
            var nameEnd = nameStart;
            while (nameEnd < wikitext.Length
                && wikitext[nameEnd] != '|'
                && !(wikitext[nameEnd] == '}' && nameEnd + 1 < wikitext.Length && wikitext[nameEnd + 1] == '}'))
            {
                nameEnd++;
            }

            var templateName = wikitext[nameStart..nameEnd].Trim();
            if (!templateName.StartsWith("Infobox", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var end = FindTemplateEnd(wikitext, start);
            if (end < 0)
            {
                return null;
            }

            var fields = ParseTemplateFields(wikitext[(start + 2)..(end - 2)]);
            var stats = new List<ParsedStat>();

            foreach (var (fieldName, rawValue) in fields)
            {
                if (NonStatFields.Contains(fieldName))
                {
                    continue;
                }

                var value = CleanMarkup(rawValue);
                if (string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                var key = NormalizeStatKey(fieldName);
                var (numericValue, unit) = ParseNumericValue(value);
                (numericValue, unit) = NormalizeUnit(key, numericValue, unit);
                stats.Add(new ParsedStat(
                    key,
                    ToDisplayName(fieldName),
                    value,
                    numericValue,
                    unit,
                    numericValue is null ? value : null));
            }

            return new ParsedInfobox(templateName, fields, stats);
        }

        return null;
    }

    public static string CleanMarkup(string value)
    {
        var clean = value
            .Replace("'''", string.Empty, StringComparison.Ordinal)
            .Replace("''", string.Empty, StringComparison.Ordinal);
        clean = BreakTagRegex().Replace(clean, " ");
        clean = HtmlTagRegex().Replace(clean, string.Empty);
        clean = LinkRegex().Replace(clean, match =>
        {
            var linkText = match.Groups[1].Value;
            var pipeIndex = linkText.LastIndexOf('|');
            return pipeIndex >= 0 ? linkText[(pipeIndex + 1)..] : linkText;
        });
        clean = WebUtility.HtmlDecode(clean);
        return WhitespaceRegex().Replace(clean, " ").Trim();
    }

    public static IReadOnlyList<string> GetSectionLines(string wikitext, string sectionName)
    {
        var heading = new Regex(
            $@"^={{2,}}\s*{Regex.Escape(sectionName)}\s*={{2,}}\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);
        var match = heading.Match(wikitext);
        if (!match.Success)
        {
            return [];
        }

        var sectionStart = match.Index + match.Length;
        var nextHeading = SectionHeadingRegex().Match(wikitext, sectionStart);
        var section = wikitext[sectionStart..(nextHeading.Success ? nextHeading.Index : wikitext.Length)];
        return section
            .Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0)
            .ToArray();
    }

    public static string NormalizeStatKey(string fieldName)
    {
        var normalized = NonAlphaNumericRegex()
            .Replace(fieldName.Trim().ToLowerInvariant(), "_")
            .Trim('_');

        return normalized switch
        {
            "ergo" => "ergonomics",
            "pen" or "penetration_power" => "penetration",
            "velocity" or "muzzle_velocity" or "bullet_speed" => "bullet_velocity",
            "price" or "vendor_price" => "vendor_price",
            "stack" or "stack_size" => "stack_size",
            "firerate" or "rate_of_fire" => "fire_rate",
            "sightrange" => "sight_range",
            "fire_modes" => "fire_modes",
            _ => normalized
        };
    }

    private static Dictionary<string, string> ParseTemplateFields(string templateBody)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var parameterStart = templateBody.IndexOf('|');
        if (parameterStart < 0)
        {
            return fields;
        }

        var segmentStart = parameterStart + 1;
        var templateDepth = 0;
        var linkDepth = 0;

        for (var index = segmentStart; index < templateBody.Length; index++)
        {
            if (StartsWith(templateBody, index, "{{"))
            {
                templateDepth++;
                index++;
                continue;
            }

            if (StartsWith(templateBody, index, "}}"))
            {
                templateDepth = Math.Max(0, templateDepth - 1);
                index++;
                continue;
            }

            if (StartsWith(templateBody, index, "[["))
            {
                linkDepth++;
                index++;
                continue;
            }

            if (StartsWith(templateBody, index, "]]"))
            {
                linkDepth = Math.Max(0, linkDepth - 1);
                index++;
                continue;
            }

            if (templateBody[index] == '|'
                && templateDepth == 0
                && linkDepth == 0)
            {
                AddField(fields, templateBody[segmentStart..index]);
                segmentStart = index + 1;
            }
        }

        AddField(fields, templateBody[segmentStart..]);
        return fields;
    }

    private static void AddField(Dictionary<string, string> fields, string parameter)
    {
        var equalsIndex = parameter.IndexOf('=');
        if (equalsIndex <= 0)
        {
            return;
        }

        var name = CleanMarkup(parameter[..equalsIndex]);
        var value = parameter[(equalsIndex + 1)..].Trim();
        if (name.Length > 0)
        {
            fields[name] = value;
        }
    }

    private static int FindTemplateEnd(string wikitext, int start)
    {
        var depth = 0;
        for (var index = start; index < wikitext.Length - 1; index++)
        {
            if (StartsWith(wikitext, index, "{{"))
            {
                depth++;
                index++;
            }
            else if (StartsWith(wikitext, index, "}}"))
            {
                depth--;
                index++;
                if (depth == 0)
                {
                    return index + 1;
                }
            }
        }

        return -1;
    }

    private static (double? Value, string? Unit) ParseNumericValue(string value)
    {
        var match = NumericValueRegex().Match(value);
        if (!match.Success)
        {
            return (null, null);
        }

        var numberText = match.Groups[1].Value;
        if (numberText.Contains(',') && !numberText.Contains('.'))
        {
            numberText = numberText.Length - numberText.LastIndexOf(',') - 1 == 3
                ? numberText.Replace(",", string.Empty, StringComparison.Ordinal)
                : numberText.Replace(',', '.');
        }
        else
        {
            numberText = numberText.Replace(",", string.Empty, StringComparison.Ordinal);
        }

        if (!double.TryParse(numberText, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
            || !double.IsFinite(number))
        {
            return (null, null);
        }

        var unit = match.Groups[2].Value.Trim();
        return (number, unit.Length == 0 ? null : unit);
    }

    private static (double? Value, string? Unit) NormalizeUnit(
        string statKey,
        double? value,
        string? unit)
    {
        if (value is null || unit is null)
        {
            return (value, unit);
        }

        var normalizedUnit = unit.Trim().ToLowerInvariant();
        if (statKey == "weight")
        {
            return normalizedUnit switch
            {
                "g" or "gram" or "grams" => (value / 1000, "kg"),
                "lb" or "lbs" or "pound" or "pounds" => (value * 0.45359237, "kg"),
                "kg" or "kilogram" or "kilograms" => (value, "kg"),
                _ => (value, unit)
            };
        }

        if (statKey == "vendor_price"
            && normalizedUnit is "rouble" or "roubles" or "ruble" or "rubles" or "rub")
        {
            return (value, "RUB");
        }

        return (value, unit);
    }

    private static string ToDisplayName(string fieldName) =>
        CultureInfo.InvariantCulture.TextInfo.ToTitleCase(fieldName.Trim().ToLowerInvariant());

    private static bool StartsWith(string text, int index, string value) =>
        index + value.Length <= text.Length
        && text.AsSpan(index, value.Length).SequenceEqual(value.AsSpan());

    [GeneratedRegex(@"<br\s*/?\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BreakTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\[\[([^\]]+)\]\]", RegexOptions.CultureInvariant)]
    private static partial Regex LinkRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(
        @"^([+-]?(?:\d{1,3}(?:,\d{3})+|\d+|\.\d+)(?:\.\d+)?)\s*([a-zA-Z%°/²³]+(?:\s+[a-zA-Z%°/²³]+)*)?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex NumericValueRegex();

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex NonAlphaNumericRegex();

    [GeneratedRegex(@"^={2,}.*?={2,}\s*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex SectionHeadingRegex();
}
