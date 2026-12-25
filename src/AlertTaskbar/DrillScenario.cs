using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>
/// 「訓練表示」で流す一連の情報。実際と同じ順番で、緊急地震速報の予報から警報に変わる第1報〜第6報、
/// 震度速報 (区域ごとの震度)、各地の震度と続く。現在地の近くに海岸があれば、最後に津波警報を出す。
/// </summary>
internal static class DrillScenario
{
    public static TimeSpan ClearAfter(Municipality home) => TimeSpan.FromSeconds(CoastOf(home) is null ? 50 : 65);

    private static string? CoastOf(Municipality home) => CoastCatalog.Default.SeasideOf(home).FirstOrDefault();

    /// <summary>
    /// 予報で始まり、報を重ねるうちに推定が強まって警報に変わる様子。
    /// Seconds は訓練開始からの時間、From と To は現在地の予想震度 (0 なら予想なし)、Arrival は到達予想 (訓練開始から)。
    /// </summary>
    private static readonly (double Seconds, bool IsWarning, int From, int To, double Magnitude, int Depth, double DistanceKm, double Arrival)[] EewSteps =
    [
        (0, false, 0, 0, 5.2, 10, 92, 0),
        (2, false, 30, 40, 5.8, 20, 93, 21),
        (4.5, true, 45, 45, 6.3, 30, 95, 20),
        (7, true, 45, 50, 6.6, 30, 95, 20),
        (10, true, 50, 55, 6.8, 30, 95, 20),
        (14, true, 50, 55, 6.9, 30, 96, 20),
    ];

    public static IReadOnlyList<(TimeSpan After, Func<FeedMessage> Create)> Create(Municipality home)
    {
        var jst = TimeSpan.FromHours(9);
        var eventId = $"DRILL-{Guid.NewGuid():N}";
        var start = DateTimeOffset.UtcNow.ToOffset(jst);
        var origin = start.AddSeconds(-6);

        // 地図で波が近づく様子が分かるよう、現在地から少し離れた場所を震源にする
        Hypocenter Source(double magnitude, int depth, double distanceKm)
        {
            var p = Geo.Destination(home.Location, 120, distanceKm);
            return new Hypocenter("訓練用の震源", p.Lat, p.Lon, depth, magnitude);
        }

        QuakeReport Observed(string id, QuakeReportType type, Hypocenter hypocenter, ObservedPoint point) =>
            new($"{eventId}-{id}", start, type, start, start, hypocenter, point.Scale,
                type != QuakeReportType.DetailScale ? "Checking" : CoastOf(home) is null ? "None" : "Warning", [point]);

        var steps = new List<(TimeSpan, Func<FeedMessage>)>();
        for (var i = 0; i < EewSteps.Length; i++)
        {
            var (step, serial) = (EewSteps[i], i + 1);
            steps.Add((TimeSpan.FromSeconds(step.Seconds), () =>
            {
                var now = DateTimeOffset.UtcNow.ToOffset(jst);
                EewArea[] areas = step.To > 0
                    ? [new EewArea(home.Pref, home.Area, step.From, step.To, EewArrival.Expected, start.AddSeconds(step.Arrival)) { IsWarned = step.IsWarning }]
                    : [];
                return new EewReport($"{eventId}-{serial}", now, eventId, serial, now, false, false, origin,
                    Source(step.Magnitude, step.Depth, step.DistanceKm), areas)
                {
                    Source = FeedSource.Wolfx,
                    IsWarning = step.IsWarning,
                    IsFinal = serial == EewSteps.Length,
                    ForecastMaxScale = Math.Max(30, step.To),
                };
            }));
        }
        // 実際には地震の1分半ほど後に発表されるが、訓練では待たずに続ける
        steps.Add((TimeSpan.FromSeconds(25), () => Observed("prompt", QuakeReportType.ScalePrompt, Hypocenter.None,
            new ObservedPoint(home.Pref, home.Area, true, 50))));
        steps.Add((TimeSpan.FromSeconds(33), () => Observed("detail", QuakeReportType.DetailScale, Source(6.9, 30, 96),
            new ObservedPoint(home.Pref, home.City + home.Ward, false, 50))));
        if (CoastOf(home) is { } coast)
        {
            steps.Add((TimeSpan.FromSeconds(42), () => new TsunamiReport($"{eventId}-tsunami", start, DateTimeOffset.UtcNow.ToOffset(jst),
                [new TsunamiArea(coast, TsunamiGrade.Warning, "3m", start.AddMinutes(20), "")])));
        }
        return steps;
    }
}
