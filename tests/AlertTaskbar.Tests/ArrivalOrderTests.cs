using AlertTaskbar.Core;
using Microsoft.Extensions.Time.Testing;

namespace AlertTaskbar.Tests;

/// <summary>同じ緊急地震速報が、3つの配信元からどんな順番で届いても、警報を失ったり古い内容に戻ったりしないか。</summary>
public class ArrivalOrderTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 25, 5, 58, 10, TimeSpan.FromHours(9));
    private static readonly string[] AreaNames = ["千葉県北西部", "千葉県北東部", "千葉県南部", "茨城県南部", "東京都２３区", "埼玉県南部"];
    private static readonly int[] Scales = [30, 40, 45, 50, 55, 60];

    /// <summary>予報から警報に変わり、続報のたびに区域が増減する一連の速報を、配信元ごとの伝え方で作る。</summary>
    private static List<EewReport> CreateSequence(Random random, bool endsWithCancel)
    {
        var reports = new List<EewReport>();
        var warned = new HashSet<string>();
        int count = random.Next(3, 9), warnsAt = random.Next(count), p2pSerial = 0;
        for (var i = 0; i < count; i++)
        {
            var issuedAt = Start.AddSeconds(i * 3);
            var isWarning = i >= warnsAt;
            var listed = AreaNames.Where(_ => random.Next(2) == 0).ToList();
            var grew = i == warnsAt && warned.Add(AreaNames[random.Next(AreaNames.Length)]);
            if (isWarning && random.Next(3) == 0) grew |= warned.Add(AreaNames[random.Next(AreaNames.Length)]);
            EewArea[] areas = [.. listed.Union(warned).Select(name => new EewArea("", name, Scales[random.Next(6)], Scales[random.Next(6)],
                EewArrival.Expected, Start.AddSeconds(30 + i)) { IsWarned = warned.Contains(name) })];

            EewReport Create(FeedSource source, int serial, bool warning, IEnumerable<EewArea> content) =>
                new($"{source}-{serial}", issuedAt.AddSeconds(0.4), "E", serial, issuedAt, false, false, Start.AddSeconds(-8),
                    new Hypocenter("千葉県東方沖", 35.5, 141, 30, 5 + i * 0.1), [.. content]) { Source = source, IsWarning = warning };

            reports.Add(Create(FeedSource.Wolfx, i + 1, isWarning, areas));
            reports.Add(Create(FeedSource.Axis, i + 1, isWarning, areas.Select(a => a with { Arrival = EewArrival.Unstated, ArrivalTime = null })));
            if (grew) reports.Add(Create(FeedSource.P2pQuake, ++p2pSerial, true, areas.Where(a => a.IsWarned)));
        }
        if (endsWithCancel)
            reports.AddRange(new[] { FeedSource.Wolfx, FeedSource.Axis, FeedSource.P2pQuake }.Select(source => new EewReport($"{source}-cancel", Start, "E", 99,
                Start.AddSeconds(count * 3), false, true, null, Hypocenter.None, []) { Source = source }));
        return reports;
    }

    private static string Describe(EewReport report) => report.IsCancelled ? "取り消し"
        : $"{report.IssuedAt:ss} {report.IsWarning} {report.Hypocenter.Magnitude} " + string.Join(",", report.Areas.OrderBy(a => a.Name));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutcomeDoesNotDependOnTheOrder(bool endsWithCancel)
    {
        for (var seed = 0; seed < 1500; seed++)
        {
            var random = new Random(seed);
            var reports = CreateSequence(random, endsWithCancel);
            var expected = Describe(Play(reports, seed, checkEachStep: false));
            // 配信元ごとに、最大で数報ぶん遅れて届く
            var shuffled = reports.OrderBy(r => r.IssuedAt!.Value.AddSeconds(random.NextDouble() * (random.Next(4) == 0 ? 25 : 4))).ToList();
            Assert.Equal(expected, Describe(Play(shuffled, seed, checkEachStep: true)));
        }
    }

    private static EewReport Play(IReadOnlyList<EewReport> reports, int seed, bool checkEachStep)
    {
        var monitor = new QuakeMonitor(Samples.Catalog, new FakeTimeProvider()) { Home = Samples.Chiba };
        var firstAlerts = 0;
        monitor.EewAlert += (_, isFirst) => firstAlerts += isFirst ? 1 : 0;
        var warnedAreas = new HashSet<string>();
        EewReport? previous = null;
        foreach (var report in reports)
        {
            monitor.HandleLive(report);
            var shown = monitor.ActiveEew!.Report;
            if (report.Source == FeedSource.P2pQuake) warnedAreas.UnionWith(report.Areas.Select(a => a.Name));
            if (checkEachStep)
            {
                Assert.True(shown.IsCancelled || !report.IsCancelled, $"取り消しが反映されない ({seed})");
                Assert.False(previous is { IsCancelled: true } && !shown.IsCancelled, $"取り消した警報が復活した ({seed})");
                if (!shown.IsCancelled)
                {
                    Assert.True(previous is null || shown.IssuedAt >= previous.IssuedAt, $"古い内容に戻った ({seed})");
                    Assert.True(shown.IsWarning || previous is not { IsWarning: true } && !report.IsWarning, $"警報が消えた ({seed})");
                    Assert.True(warnedAreas.IsSubsetOf(shown.Areas.Where(a => a.IsWarned).Select(a => a.Name)), $"警報の区域を失った ({seed})");
                    Assert.True(shown.Areas.Select(a => a.Name).Distinct().Count() == shown.Areas.Count, $"区域が重複した ({seed})");
                }
            }
            previous = shown;
        }
        Assert.InRange(firstAlerts, 0, 2);
        return previous!;
    }
}
