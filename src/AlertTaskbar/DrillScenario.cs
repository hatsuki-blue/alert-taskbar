using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>「訓練表示」で流す一連の情報: 緊急地震速報 → 続報 → 地震情報。</summary>
internal static class DrillScenario
{
    public static readonly TimeSpan ClearAfter = TimeSpan.FromSeconds(60);

    public static IReadOnlyList<(TimeSpan After, Func<FeedMessage> Create)> Create(Municipality home)
    {
        var eventId = $"DRILL-{Guid.NewGuid():N}";
        var start = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9));
        // 地図で波が近づく様子が分かるよう、現在地から少し離れた場所を震源にする
        var origin = start.AddSeconds(-8);
        var epicenter = Geo.Destination(home.Location, 120, 95);
        var hypocenter = new Hypocenter("訓練用の震源", epicenter.Lat, epicenter.Lon, 30, 6.8);

        FeedMessage Eew(int serial, int from, int to)
        {
            var now = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9));
            var area = new EewArea(home.Pref, home.Area, from, to, "10", start.AddSeconds(20));
            return new EewReport($"{eventId}-{serial}", now, eventId, serial, now, false, false, origin, hypocenter, [area]);
        }

        return
        [
            (TimeSpan.Zero, () => Eew(1, 45, 50)),
            (TimeSpan.FromSeconds(5), () => Eew(2, 50, 55)),
            (TimeSpan.FromSeconds(28), () => new QuakeReport($"{eventId}-Q", start, QuakeReportType.DetailScale, start, start,
                hypocenter, 50, "None", [new ObservedPoint(home.Pref, home.City + home.Ward, false, 50)])),
        ];
    }
}
