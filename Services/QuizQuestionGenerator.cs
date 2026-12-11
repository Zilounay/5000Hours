using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using _5000Hours.Data;
using Microsoft.EntityFrameworkCore;

namespace _5000Hours.Services;

public sealed record QuizAnswerOption(
    string Label,
    long? ItemPageId = null,
    string? RevealDetail = null);

public sealed record GeneratedQuizQuestion(
    string Question,
    IReadOnlyList<QuizAnswerOption> Answers,
    int CorrectAnswerIndex,
    long? QuestionItemPageId = null);

public sealed class QuizQuestionGenerator
{
    private const string TraderSellPriceStatKey = "vendor_price";
    private const string TraderBuyPriceStatKey = "trader_buy_price";

    private static readonly HashSet<string> ExcludedStatKeys = new(StringComparer.Ordinal)
    {
        "id", "node", "type", "weapon_type", "slot", "grid", "modes", "fire_modes",
        "image_size", "icon_size", "given_by", "location", "repair", "trader",
        "exam_xp", "dura_burn", "durability_burn", "cooling", "checkmodifier", "check_modifier", "moa",
        "sight_range", "sightrange", "sighting_range", "sighting_ranges", "sightingrange",
        "caliber", "calibre"
    };
    private static readonly HashSet<string> NonNegativeStatKeys = new(StringComparer.Ordinal)
    {
        "armor_points", "bullet_velocity", "caliber", "capacity", "damage", "healing",
        "penetration", "stack_size", "vendor_price", "trader_buy_price", "weight"
    };
    private static readonly Regex NumericTokenRegex = new(
        @"(?<!\d)(?:\d+(?:\.\d+)?|\.\d+)(?!\d)",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(
        @"\s+",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MuzzleModNameRegex = new(
        @"\b(muzzles?|suppressors?|silencers?|compensators?|brakes?|bird[\s-]?cages?|flash[\s-]?hiders?|flash[\s-]?suppressors?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ForegripModNameRegex = new(
        @"\b(fore[\s-]?grips?|vertical grips?|angled grips?|hand[\s-]?stops?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SightModNameRegex = new(
        @"\b((?:rifle)?scopes?|sights?|optics?|optical|reflex|holographic|red dots?|prisms?|collimators?|magnifiers?|thermal)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IDbContextFactory<CatalogDbContext> _dbContextFactory;
    private readonly object _statsLock = new();
    private Lazy<Task<IReadOnlyList<NumericStat>>> _stats;
    private Lazy<Task<IReadOnlyList<CaliberStat>>> _calibers;
    private readonly ConcurrentDictionary<(string GameSlug, long RoundNumber), Lazy<Task<GeneratedQuizQuestion?>>> _questions = new();

    public QuizQuestionGenerator(IDbContextFactory<CatalogDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
        _stats = new Lazy<Task<IReadOnlyList<NumericStat>>>(LoadStatsAsync);
        _calibers = new Lazy<Task<IReadOnlyList<CaliberStat>>>(LoadCalibersAsync);
    }

    public void RefreshCatalog()
    {
        lock (_statsLock)
        {
            _stats = new Lazy<Task<IReadOnlyList<NumericStat>>>(LoadStatsAsync);
            _calibers = new Lazy<Task<IReadOnlyList<CaliberStat>>>(LoadCalibersAsync);
        }
    }

    public Task<GeneratedQuizQuestion?> GenerateAsync(
        string gameSlug,
        long roundNumber,
        CancellationToken cancellationToken = default)
    {
        if (!StringComparer.OrdinalIgnoreCase.Equals(gameSlug, "escape-from-tarkov"))
        {
            return Task.FromResult<GeneratedQuizQuestion?>(null);
        }

        foreach (var key in _questions.Keys)
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(key.GameSlug, gameSlug)
                && key.RoundNumber < roundNumber - 1)
            {
                _questions.TryRemove(key, out _);
            }
        }

        var cachedQuestion = _questions.GetOrAdd(
            (gameSlug, roundNumber),
            key => new Lazy<Task<GeneratedQuizQuestion?>>(
                () => GenerateForRoundAsync(key.GameSlug, key.RoundNumber, CancellationToken.None)));
        return cachedQuestion.Value;
    }

    private async Task<GeneratedQuizQuestion?> GenerateForRoundAsync(
        string gameSlug,
        long roundNumber,
        CancellationToken cancellationToken)
    {
        Lazy<Task<IReadOnlyList<NumericStat>>> statsCache;
        Lazy<Task<IReadOnlyList<CaliberStat>>> caliberCache;
        lock (_statsLock)
        {
            statsCache = _stats;
            caliberCache = _calibers;
        }

        var stats = await statsCache.Value;
        var random = new Random(CreateSeed(gameSlug, roundNumber));
        if (random.Next(100) < 12)
        {
            var caliberQuestion = GenerateCaliberQuestion(await caliberCache.Value, random);
            if (caliberQuestion is not null)
            {
                return caliberQuestion;
            }
        }

        if (stats.Count == 0)
        {
            return null;
        }

        var groups = stats
            .GroupBy(stat => new
            {
                stat.CategoryKey,
                stat.StatKey,
                stat.ContextKey,
                stat.Unit
            })
            .Select(group =>
            {
                var firstStat = group.First();
                return new StatGroup(
                    group.Key.CategoryKey,
                    group.Key.StatKey,
                    GetStatDisplayName(group.Key.StatKey),
                    group.Key.ContextKey,
                    group.Key.Unit,
                    IsTraderPriceStatKey(group.Key.StatKey) ? GetTraderName(firstStat.ContextJson) : null,
                    IsTraderPriceStatKey(group.Key.StatKey) ? GetTraderLevel(firstStat.ContextJson) : null,
                    group
                        .GroupBy(stat => stat.ItemPageId)
                        .Select(itemGroup => itemGroup.First())
                        .ToArray());
            })
            .OrderBy(group => group.CategoryKey, StringComparer.Ordinal)
            .ThenBy(group => group.StatKey, StringComparer.Ordinal)
            .ThenBy(group => group.ContextKey, StringComparer.Ordinal)
            .ThenBy(group => group.Unit, StringComparer.Ordinal)
            .ToArray();

        var comparisonGroups = groups
            .Where(group => group.Items
                .Select(item => item.Value)
                .Distinct()
                .Take(4)
                .Count() == 4)
            .ToArray();

        if (comparisonGroups.Length > 0 && random.Next(100) < 55)
        {
            return GenerateComparisonQuestion(comparisonGroups[random.Next(comparisonGroups.Length)], random);
        }

        var valueGroup = groups[random.Next(groups.Length)];
        var item = valueGroup.Items[random.Next(valueGroup.Items.Count)];
        return GenerateValueQuestion(valueGroup, item, random);
    }

    private async Task<IReadOnlyList<NumericStat>> LoadStatsAsync()
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var stats = await dbContext.ItemStats
            .AsNoTracking()
            .Where(stat => stat.NumericValue != null
                && stat.StatCategory.ComparisonMode == "numeric"
                && !ExcludedStatKeys.Contains(stat.StatCategoryKey)
                && !stat.StatCategoryKey.Contains("moa")
                && !(stat.StatCategoryKey.Contains("sight") && stat.StatCategoryKey.Contains("range"))
                && (!NonNegativeStatKeys.Contains(stat.StatCategoryKey) || stat.NumericValue >= 0)
                && ((stat.StatCategoryKey != TraderSellPriceStatKey
                        && stat.StatCategoryKey != TraderBuyPriceStatKey)
                    || (stat.NumericValue > 0 && stat.ContextKey.StartsWith("trader:"))))
            .OrderBy(stat => stat.StatCategoryKey)
            .ThenBy(stat => stat.ItemPageId)
            .ThenBy(stat => stat.ContextKey)
            .Select(stat => new NumericStat(
                stat.ItemPageId,
                stat.Item.Name,
                stat.Item.CategoryKey,
                stat.Item.ImageStorageKey != null,
                stat.StatCategoryKey,
                stat.StatCategory.DisplayName,
                stat.NumericValue!.Value,
                stat.Unit ?? stat.StatCategory.CanonicalUnit ?? string.Empty,
                stat.ContextKey,
                stat.ContextJson,
                stat.OriginalValue))
            .ToListAsync();

        return stats
            .Where(stat => stat.CategoryKey != "weapon_mod" || IsRelevantWeaponMod(stat.Name))
            .Where(stat => stat.StatKey != TraderSellPriceStatKey
                || !StringComparer.OrdinalIgnoreCase.Equals(GetTraderName(stat.ContextJson), "Ref"))
            .Select(stat => stat.CategoryKey == "weapon_mod"
                ? stat with { CategoryKey = GetWeaponModQuestionCategory(stat.Name)! }
                : stat)
            .ToArray();
    }

    private async Task<IReadOnlyList<CaliberStat>> LoadCalibersAsync()
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var stats = await dbContext.ItemStats
            .AsNoTracking()
            .Where(stat => (stat.StatCategoryKey == "caliber" || stat.StatCategoryKey == "calibre")
                && (stat.OriginalValue != null || stat.TextValue != null))
            .OrderBy(stat => stat.ItemPageId)
            .Select(stat => new CaliberStat(
                stat.ItemPageId,
                stat.Item.Name,
                stat.Item.CategoryKey,
                stat.Item.ImageStorageKey != null,
                stat.OriginalValue ?? stat.TextValue ?? string.Empty))
            .ToListAsync();

        return stats
            .Select(stat => stat with
            {
                CategoryKey = GetWeaponModQuestionCategory(stat.Name) ?? stat.CategoryKey,
                Value = CleanCaliberValue(stat.Value)
            })
            .Where(stat => stat.Value.Length > 0 && stat.CategoryKey != "weapon_mod")
            .ToArray();
    }

    private static bool IsRelevantWeaponMod(string name) =>
        GetWeaponModQuestionCategory(name) is not null;

    private static string? GetWeaponModQuestionCategory(string name)
    {
        if (MuzzleModNameRegex.IsMatch(name))
        {
            return "weapon_mod:muzzle";
        }

        if (ForegripModNameRegex.IsMatch(name))
        {
            return "weapon_mod:foregrip";
        }

        if (name.Contains("mount", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return SightModNameRegex.IsMatch(name) ? "weapon_mod:sight" : null;
    }

    private static GeneratedQuizQuestion GenerateComparisonQuestion(StatGroup group, Random random)
    {
        var distinctItems = group.Items
            .GroupBy(item => item.Value)
            .Select(valueGroup => valueGroup.First())
            .OrderBy(item => item.Value)
            .ToArray();
        var answerHigh = random.Next(2) == 0;
        var topItems = distinctItems.TakeLast(4).ToArray();

        if (!AreCloseEnough(topItems))
        {
            var anchor = distinctItems[random.Next(distinctItems.Length)];
            topItems = distinctItems
                .OrderBy(item => Math.Abs(item.Value - anchor.Value))
                .Take(4)
                .ToArray();
        }

        var correctItem = answerHigh
            ? topItems.MaxBy(item => item.Value)!
            : topItems.MinBy(item => item.Value)!;
        var answers = topItems
            .Select(item => new AnswerOption(
                new QuizAnswerOption(
                    item.Name,
                    item.HasImage ? item.ItemPageId : null,
                    $"{GetDetailLabel(group)}: {FormatValue(item.Value, group)}"),
                item.ItemPageId == correctItem.ItemPageId))
            .ToList();
        Shuffle(answers, random);

        var question = group.StatKey == TraderSellPriceStatKey && group.TraderName is not null
            ? answerHigh
                ? $"Which item does {GetTraderLabel(group)} pay the most for?"
                : $"Which item does {GetTraderLabel(group)} pay the least for?"
            : group.StatKey == TraderBuyPriceStatKey && group.TraderName is not null
                ? answerHigh
                    ? $"Which item does {GetTraderLabel(group)} charge the most for?"
                    : $"Which item does {GetTraderLabel(group)} charge the least for?"
            : answerHigh
                ? $"Which item has the highest {group.DisplayName}?"
                : $"Which item has the lowest {group.DisplayName}?";

        return new GeneratedQuizQuestion(
            question,
            answers.Select(answer => answer.Option).ToArray(),
            answers.FindIndex(answer => answer.IsCorrect));
    }

    private static GeneratedQuizQuestion GenerateValueQuestion(
        StatGroup group,
        NumericStat item,
        Random random)
    {
        var nonNegative = NonNegativeStatKeys.Contains(group.StatKey)
            || group.Items.All(candidate => candidate.Value >= 0);
        var answers = IsTraderPriceStatKey(group.StatKey)
            ? GeneratePriceAnswerOptions(item.Value, group.Unit, random)
            : GenerateNumericAnswerOptions(group, item, nonNegative, random);
        Shuffle(answers, random);

        var question = group.StatKey == TraderSellPriceStatKey && group.TraderName is not null
            ? $"How much can you sell {GetQuestionItemDisplayName(item)} to {GetTraderLabel(group)} for?"
            : group.StatKey == TraderBuyPriceStatKey && group.TraderName is not null
                ? $"How much does {GetQuestionItemDisplayName(item)} cost from {GetTraderLabel(group)}?"
            : $"What is the {group.DisplayName} of {GetQuestionItemDisplayName(item)}?";
        return new GeneratedQuizQuestion(
            question,
            answers.Select(answer => answer.Option).ToArray(),
            answers.FindIndex(answer => answer.IsCorrect),
            item.HasImage ? item.ItemPageId : null);
    }

    private static List<AnswerOption> GenerateNumericAnswerOptions(
        StatGroup group,
        NumericStat item,
        bool nonNegative,
        Random random)
    {
        if (IsRoundInteger(item.Value))
        {
            return GenerateRoundNumberDistractors(item.Value, nonNegative, random)
                .Append(item.Value)
                .Select(value => new AnswerOption(
                    new QuizAnswerOption(FormatValue(value, group)),
                    value == item.Value))
                .ToList();
        }

        var values = group.Items
            .Where(candidate => candidate.ItemPageId != item.ItemPageId
                && candidate.Value != item.Value
                && IsWholeNumber(candidate.Value) == IsWholeNumber(item.Value)
                && (!nonNegative || candidate.Value >= 0))
            .OrderBy(candidate => Math.Abs(candidate.Value - item.Value))
            .Select(candidate => candidate.Value)
            .Where(value => Math.Abs(value - item.Value) <= Math.Max(
                IsWholeNumber(item.Value) ? 1 : 0.1,
                Math.Abs(item.Value) * 0.2))
            .Distinct()
            .Take(3)
            .ToList();

        var step = GetPlausibleStep(item.Value, values);
        var offsets = new[] { -3d, -2d, -1d, 1d, 2d, 3d, -4d, 4d };
        Shuffle(offsets, random);
        foreach (var offset in offsets)
        {
            if (values.Count == 3)
            {
                break;
            }

            var decimalPlaces = IsWholeNumber(item.Value) ? 0 : 4;
            var distractor = Math.Round(item.Value + (step * offset), decimalPlaces, MidpointRounding.AwayFromZero);
            if (distractor != item.Value
                && (!nonNegative || distractor >= 0)
                && !values.Contains(distractor))
            {
                values.Add(distractor);
            }
        }

        return values
            .Append(item.Value)
            .Select(value => new AnswerOption(
                new QuizAnswerOption(FormatValue(value, group)),
                value == item.Value))
            .ToList();
    }

    private static List<AnswerOption> GeneratePriceAnswerOptions(double value, string currency, Random random)
    {
        var roundingIncrement = GetPriceRoundingIncrement(value, currency);
        var correctValue = Math.Max(roundingIncrement, RoundToIncrement(value, roundingIncrement));
        var baselinePrice = StringComparer.OrdinalIgnoreCase.Equals(currency, "RUB") ? 8_000 : 50;
        var spread = Math.Min(value * 0.8, baselinePrice * Math.Pow(value / baselinePrice, 0.7));
        var profiles = new[]
        {
            new[] { -0.45, 0.3, 0.8 },
            new[] { -0.75, -0.25, 0.5 },
            new[] { -0.55, 0.25, 0.7 }
        };
        var offsets = profiles[random.Next(profiles.Length)];

        var values = new List<double> { correctValue };
        foreach (var offset in offsets)
        {
            var candidate = RoundToIncrement(Math.Max(roundingIncrement, value + spread * offset), roundingIncrement);
            if (candidate > 0 && !values.Contains(candidate))
            {
                values.Add(candidate);
            }
        }

        var fallbackOffsets = new[] { -1d, 1d, -1.5, 1.5, -2d, 2d };
        foreach (var offset in fallbackOffsets)
        {
            if (values.Count == 4)
            {
                break;
            }

            var candidate = RoundToIncrement(Math.Max(roundingIncrement, value + spread * offset), roundingIncrement);
            if (candidate > 0 && !values.Contains(candidate))
            {
                values.Add(candidate);
            }
        }

        for (var distance = 1; values.Count < 4; distance++)
        {
            var lower = correctValue - roundingIncrement * distance;
            if (lower > 0 && !values.Contains(lower))
            {
                values.Add(lower);
            }

            if (values.Count == 4)
            {
                break;
            }

            var higher = correctValue + roundingIncrement * distance;
            if (!values.Contains(higher))
            {
                values.Add(higher);
            }
        }

        return values
            .Select(price => new AnswerOption(
                new QuizAnswerOption(FormatApproximatePrice(price, currency)),
                price == correctValue))
            .ToList();
    }

    private static List<double> GenerateRoundNumberDistractors(double value, bool nonNegative, Random random)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Abs(value))));
        var quantum = magnitude / 10;
        var step = Math.Max(quantum, Math.Round(Math.Abs(value) * 0.25 / quantum) * quantum);
        var offsets = new[] { -1d, 1d, 2d, -2d, 3d, -3d, 4d, -4d };
        Shuffle(offsets, random);

        var values = new List<double>();
        foreach (var offset in offsets)
        {
            var candidate = value + step * offset;
            if (candidate != value && (!nonNegative || candidate >= 0) && !values.Contains(candidate))
            {
                values.Add(candidate);
            }

            if (values.Count == 3)
            {
                break;
            }
        }

        return values;
    }

    private static GeneratedQuizQuestion? GenerateCaliberQuestion(
        IReadOnlyList<CaliberStat> calibers,
        Random random)
    {
        var uniqueCalibers = calibers
            .GroupBy(stat => GetCaliberKey(stat.Value), StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (uniqueCalibers.Length < 4)
        {
            return null;
        }

        var item = calibers[random.Next(calibers.Count)];
        var sameCategory = uniqueCalibers
            .Where(candidate => StringComparer.Ordinal.Equals(candidate.CategoryKey, item.CategoryKey))
            .ToArray();
        var optionsPool = sameCategory.Length >= 4 ? sameCategory : uniqueCalibers;
        var correct = optionsPool.FirstOrDefault(candidate =>
            StringComparer.OrdinalIgnoreCase.Equals(GetCaliberKey(candidate.Value), GetCaliberKey(item.Value)));
        if (correct is null)
        {
            return null;
        }

        var answers = optionsPool
            .Where(candidate => !StringComparer.OrdinalIgnoreCase.Equals(
                GetCaliberKey(candidate.Value),
                GetCaliberKey(correct.Value)))
            .OrderBy(_ => random.Next())
            .Take(3)
            .Select(candidate => new AnswerOption(new QuizAnswerOption(candidate.Value), false))
            .Append(new AnswerOption(new QuizAnswerOption(correct.Value), true))
            .ToList();
        if (answers.Count != 4)
        {
            return null;
        }

        Shuffle(answers, random);
        return new GeneratedQuizQuestion(
            $"What caliber is {GetQuestionItemDisplayName(item.Name, item.Value)}?",
            answers.Select(answer => answer.Option).ToArray(),
            answers.FindIndex(answer => answer.IsCorrect),
            item.HasImage ? item.ItemPageId : null);
    }

    private static bool AreCloseEnough(IReadOnlyCollection<NumericStat> items)
    {
        var values = items.Select(item => item.Value).ToArray();
        var range = values.Max() - values.Min();
        var scale = Math.Max(Math.Abs(values.Average()), 0.25);
        return range <= scale * 0.4;
    }

    private static double GetPlausibleStep(double value, IReadOnlyCollection<double> nearbyValues)
    {
        var observedStep = nearbyValues
            .Select(candidate => Math.Abs(candidate - value))
            .Where(difference => difference > 0)
            .Order()
            .FirstOrDefault();
        if (observedStep > 0)
        {
            return observedStep;
        }

        if (IsWholeNumber(value))
        {
            return 1;
        }

        var absoluteValue = Math.Abs(value);
        return absoluteValue >= 10 ? 0.5
            : absoluteValue >= 1 ? 0.1
            : absoluteValue >= 0.1 ? 0.05
            : 0.01;
    }

    private static double GetPriceRoundingIncrement(double value, string currency)
    {
        var absoluteValue = Math.Abs(value);
        if (!StringComparer.OrdinalIgnoreCase.Equals(currency, "RUB"))
        {
            return absoluteValue >= 1_000 ? 100
                : absoluteValue >= 100 ? 10
                : absoluteValue >= 20 ? 5
                : absoluteValue >= 5 ? 1
                : absoluteValue >= 1 ? 0.5
                : 0.1;
        }

        return absoluteValue >= 100_000 ? 10_000
            : absoluteValue >= 5_000 ? 1_000
            : absoluteValue >= 500 ? 100
            : absoluteValue >= 50 ? 10
            : absoluteValue >= 5 ? 1
            : 0.1;
    }

    private static double RoundToIncrement(double value, double increment) =>
        Math.Round(value / increment, MidpointRounding.AwayFromZero) * increment;

    private static string FormatApproximatePrice(double value, string currency) =>
        $"~{FormatCurrencyValue(value, currency, value >= 100)}";

    private static string CleanCaliberValue(string value)
    {
        var cleaned = WikiCatalogParser.CleanMarkup(value)
            .Replace('×', 'x')
            .Trim();
        return WhitespaceRegex.Replace(cleaned, " ");
    }

    private static string GetCaliberKey(string value) =>
        WhitespaceRegex.Replace(value.Replace('×', 'x'), string.Empty)
            .ToLowerInvariant();

    private static bool IsRoundInteger(double value) =>
        Math.Abs(value) >= 10
        && IsWholeNumber(value)
        && Math.Abs(value % 10) < 0.0000001;

    private static bool IsWholeNumber(double value) =>
        Math.Abs(value - Math.Round(value)) < 0.0000001;

    private static string GetQuestionItemDisplayName(NumericStat item) =>
        GetQuestionItemDisplayName(item.Name, item.OriginalValue, item.Value);

    private static string GetQuestionItemDisplayName(string name, string? answerValue) =>
        GetQuestionItemDisplayName(name, answerValue, null);

    private static string GetQuestionItemDisplayName(string name, string? answerValue, double? numericAnswer)
    {
        if (!string.IsNullOrWhiteSpace(answerValue))
        {
            name = Regex.Replace(
                name,
                Regex.Escape(answerValue),
                " ",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        name = NumericTokenRegex.Replace(name, match =>
        {
            var token = match.Value;
            return double.TryParse(
                    token,
                    NumberStyles.Float,
                    CultureInfo.InvariantCulture,
                    out var number)
                && numericAnswer.HasValue
                && Math.Abs(number - numericAnswer.Value) < 0.0000001
                    ? " "
                    : match.Value;
        });

        var words = WhitespaceRegex.Replace(name, " ")
            .Trim(' ', '-', '.', ',', ':', ';', '(', ')', '[', ']')
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(word => !word.Any(char.IsDigit))
            .Take(3)
            .ToArray();
        if (words.Length == 0)
        {
            return "this item";
        }

        var shortName = string.Join(' ', words);
        if (shortName.Length > 40)
        {
            shortName = $"{shortName[..37].TrimEnd()}...";
        }

        return shortName;
    }

    private static string FormatValue(double value, StatGroup group) =>
        IsTraderPriceStatKey(group.StatKey)
            ? FormatCurrencyValue(value, group.Unit, true)
            : $"{value.ToString("0.####", CultureInfo.InvariantCulture)}"
                + (string.IsNullOrWhiteSpace(group.Unit) ? string.Empty : $" {group.Unit}");

    private static string GetDetailLabel(StatGroup group) =>
        group.StatKey == TraderSellPriceStatKey
            ? "Sale price"
            : group.StatKey == TraderBuyPriceStatKey
                ? "Purchase price"
                : group.DisplayName;

    private static string? GetTraderName(string contextJson)
    {
        using var document = JsonDocument.Parse(contextJson);
        return document.RootElement.TryGetProperty("traderName", out var traderName)
            && traderName.ValueKind == JsonValueKind.String
                ? traderName.GetString()
                : null;
    }

    private static int? GetTraderLevel(string contextJson)
    {
        using var document = JsonDocument.Parse(contextJson);
        return document.RootElement.TryGetProperty("traderLevel", out var traderLevel)
            && traderLevel.ValueKind == JsonValueKind.Number
            && traderLevel.TryGetInt32(out var value)
                ? value
                : null;
    }

    private static string GetTraderLabel(StatGroup group) =>
        group.TraderLevel is int traderLevel
            ? $"{group.TraderName} (level {traderLevel})"
            : group.TraderName ?? "the trader";

    private static string FormatCurrencyValue(double value, string currency, bool wholeNumber)
    {
        var formattedValue = value.ToString(
            wholeNumber ? "N0" : "0.##",
            CultureInfo.InvariantCulture);
        return currency.ToUpperInvariant() switch
        {
            "RUB" => $"{formattedValue} ₽",
            "USD" => $"${formattedValue}",
            "EUR" => $"€{formattedValue}",
            _ => $"{formattedValue} {currency}"
        };
    }

    private static bool IsTraderPriceStatKey(string statKey) =>
        statKey == TraderSellPriceStatKey || statKey == TraderBuyPriceStatKey;

    private static string GetStatDisplayName(string statKey) =>
        statKey switch
        {
            "bullet_velocity" => "bullet velocity",
            "fire_rate" => "rate of fire",
            TraderSellPriceStatKey => "merchant sale price",
            TraderBuyPriceStatKey => "trader purchase price",
            "stack_size" => "stack size",
            "sight_range" or "sightrange" => "sight range",
            "loot_xp" => "loot XP",
            _ => statKey.Replace('_', ' ')
        };

    private static int CreateSeed(string gameSlug, long roundNumber)
    {
        unchecked
        {
            var hash = 2166136261;
            foreach (var character in gameSlug.ToLowerInvariant())
            {
                hash = (hash ^ character) * 16777619;
            }

            for (var shift = 0; shift < 64; shift += 8)
            {
                hash = (hash ^ (byte)(roundNumber >> shift)) * 16777619;
            }

            return (int)hash;
        }
    }

    private static void Shuffle<T>(IList<T> values, Random random)
    {
        for (var index = values.Count - 1; index > 0; index--)
        {
            var swapIndex = random.Next(index + 1);
            (values[index], values[swapIndex]) = (values[swapIndex], values[index]);
        }
    }

    private sealed record NumericStat(
        long ItemPageId,
        string Name,
        string CategoryKey,
        bool HasImage,
        string StatKey,
        string DisplayName,
        double Value,
        string Unit,
        string ContextKey,
        string ContextJson,
        string? OriginalValue);

    private sealed record CaliberStat(
        long ItemPageId,
        string Name,
        string CategoryKey,
        bool HasImage,
        string Value);

    private sealed record StatGroup(
        string CategoryKey,
        string StatKey,
        string DisplayName,
        string ContextKey,
        string Unit,
        string? TraderName,
        int? TraderLevel,
        IReadOnlyList<NumericStat> Items);

    private sealed record AnswerOption(QuizAnswerOption Option, bool IsCorrect);
}
