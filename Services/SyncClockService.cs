namespace _5000Hours.Services;

public enum GameRoundPhase
{
    Question,
    Reveal
}

public enum AnswerSubmissionResult
{
    Accepted,
    AlreadySubmitted,
    RoundClosed,
    InvalidAnswer,
    UnknownGame
}

public sealed record GameRoundSnapshot(
    string GameSlug,
    string GameName,
    long RoundNumber,
    GameRoundPhase Phase,
    string Question,
    IReadOnlyList<QuizAnswerOption> Answers,
    int? CorrectAnswerIndex,
    long? QuestionItemPageId,
    IReadOnlyList<int>? AnswerPercentages,
    int AnswerCount,
    DateTimeOffset ServerTimeUtc,
    DateTimeOffset PhaseEndsAtUtc,
    bool QuestionAvailable);

public sealed class SyncClockService(QuizQuestionGenerator questionGenerator) : BackgroundService
{
    private const int QuestionDurationSeconds = 15;
    private const int RevealDurationSeconds = 5;
    private const int RoundDurationSeconds = QuestionDurationSeconds + RevealDurationSeconds;
    private const int AnswerCount = 4;
    private static readonly IReadOnlyDictionary<string, GameDefinition> Games =
        new Dictionary<string, GameDefinition>(StringComparer.OrdinalIgnoreCase)
        {
            ["escape-from-tarkov"] = new("escape-from-tarkov", "Escape from Tarkov"),
            ["world-of-warcraft"] = new("world-of-warcraft", "World of Warcraft")
        };

    private readonly object _answersLock = new();
    private readonly Dictionary<(string GameSlug, long RoundNumber), Dictionary<Guid, int>> _answers = [];

    public event Action? StateChanged;

    public async Task<GameRoundSnapshot?> GetSnapshotAsync(
        string gameSlug,
        CancellationToken cancellationToken = default)
    {
        if (!Games.TryGetValue(gameSlug, out var game))
        {
            return null;
        }

        var now = DateTimeOffset.UtcNow;
        var timing = GetRoundTiming(now);
        GeneratedQuizQuestion? question;
        while (true)
        {
            question = await questionGenerator.GenerateAsync(
                game.Slug,
                timing.RoundNumber,
                cancellationToken);
            now = DateTimeOffset.UtcNow;
            var currentTiming = GetRoundTiming(now);
            if (currentTiming.RoundNumber == timing.RoundNumber)
            {
                timing = currentTiming;
                break;
            }

            timing = currentTiming;
        }
        IReadOnlyList<int>? percentages = null;
        var answerCount = 0;
        int? correctAnswer = question?.CorrectAnswerIndex;

        if (timing.Phase == GameRoundPhase.Reveal && question is not null)
        {
            var counts = new int[AnswerCount];
            lock (_answersLock)
            {
                PruneOldRounds(timing.RoundNumber);

                if (_answers.TryGetValue((game.Slug, timing.RoundNumber), out var submissions))
                {
                    foreach (var answerIndex in submissions.Values)
                    {
                        counts[answerIndex]++;
                    }
                }
            }

            answerCount = counts.Sum();
            percentages = CalculatePercentages(counts, answerCount);
        }

        return new GameRoundSnapshot(
            game.Slug,
            game.Name,
            timing.RoundNumber,
            timing.Phase,
            question?.Question ?? GetUnavailableQuestion(game.Slug),
            question?.Answers ?? [],
            correctAnswer,
            question?.QuestionItemPageId,
            percentages,
            answerCount,
            now,
            timing.PhaseEndsAtUtc,
            question is not null);
    }

    private static string GetUnavailableQuestion(string gameSlug) =>
        gameSlug == "escape-from-tarkov"
            ? "No Tarkov catalog data has been imported yet."
            : "No question data has been imported for this game yet.";

    public AnswerSubmissionResult SubmitAnswer(
        string gameSlug,
        long roundNumber,
        Guid participantId,
        int answerIndex)
    {
        if (!Games.TryGetValue(gameSlug, out var game))
        {
            return AnswerSubmissionResult.UnknownGame;
        }

        if (answerIndex < 0 || answerIndex >= AnswerCount)
        {
            return AnswerSubmissionResult.InvalidAnswer;
        }

        var timing = GetRoundTiming(DateTimeOffset.UtcNow);
        if (timing.RoundNumber != roundNumber || timing.Phase != GameRoundPhase.Reveal)
        {
            return AnswerSubmissionResult.RoundClosed;
        }

        lock (_answersLock)
        {
            PruneOldRounds(timing.RoundNumber);
            var key = (game.Slug, roundNumber);

            if (!_answers.TryGetValue(key, out var submissions))
            {
                submissions = [];
                _answers.Add(key, submissions);
            }

            if (!submissions.TryAdd(participantId, answerIndex))
            {
                return AnswerSubmissionResult.AlreadySubmitted;
            }
        }

        StateChanged?.Invoke();
        return AnswerSubmissionResult.Accepted;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastPublishedBoundary = long.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            var timing = GetRoundTiming(DateTimeOffset.UtcNow);
            var boundaryNumber = timing.RoundNumber * 2
                + (timing.Phase == GameRoundPhase.Reveal ? 1 : 0);

            if (boundaryNumber != lastPublishedBoundary)
            {
                lastPublishedBoundary = boundaryNumber;
                StateChanged?.Invoke();
            }

            var delay = timing.PhaseEndsAtUtc - DateTimeOffset.UtcNow;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, stoppingToken);
            }
        }
    }

    private static RoundTiming GetRoundTiming(DateTimeOffset now)
    {
        var roundNumber = now.ToUnixTimeSeconds() / RoundDurationSeconds;
        var roundStartsAt = DateTimeOffset.FromUnixTimeSeconds(roundNumber * RoundDurationSeconds);
        var isQuestionPhase = now - roundStartsAt < TimeSpan.FromSeconds(QuestionDurationSeconds);
        var phase = isQuestionPhase ? GameRoundPhase.Question : GameRoundPhase.Reveal;
        var phaseEndsAt = isQuestionPhase
            ? roundStartsAt.AddSeconds(QuestionDurationSeconds)
            : roundStartsAt.AddSeconds(RoundDurationSeconds);

        return new RoundTiming(roundNumber, phase, phaseEndsAt);
    }

    private void PruneOldRounds(long currentRoundNumber)
    {
        foreach (var key in _answers.Keys.Where(key => key.RoundNumber < currentRoundNumber).ToArray())
        {
            _answers.Remove(key);
        }
    }

    private static int[] CalculatePercentages(int[] counts, int total)
    {
        var percentages = new int[AnswerCount];
        if (total == 0)
        {
            return percentages;
        }

        var remainders = new (int Index, long Remainder)[AnswerCount];
        for (var index = 0; index < AnswerCount; index++)
        {
            var scaledCount = (long)counts[index] * 100;
            percentages[index] = (int)(scaledCount / total);
            remainders[index] = (index, scaledCount % total);
        }

        var remainingPercentage = 100 - percentages.Sum();
        foreach (var remainder in remainders
            .OrderByDescending(value => value.Remainder)
            .ThenBy(value => value.Index)
            .Take(remainingPercentage))
        {
            percentages[remainder.Index]++;
        }

        return percentages;
    }

    private sealed record GameDefinition(string Slug, string Name);

    private sealed record RoundTiming(
        long RoundNumber,
        GameRoundPhase Phase,
        DateTimeOffset PhaseEndsAtUtc);
}
