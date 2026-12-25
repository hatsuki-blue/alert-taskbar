using System.Text.Json;
using AlertTaskbar.Core;

namespace AlertTaskbar.Tests;

/// <summary>API の JSON 形式に沿ったテスト用メッセージ。</summary>
internal static class Samples
{
    public static readonly AreaCatalog Catalog = AreaCatalog.Default;
    public static readonly Municipality Chiba = Catalog.Find("千葉県", "千葉市中央区")!;
    public static readonly Municipality Wajima = Catalog.Find("石川県", "輪島市")!;

    public static string QuakeJson(string id, string type, string name = "千葉県北西部", int maxScale = 40,
        string time = "2026/12/25 05:58:00", params (string Pref, string Addr, bool IsArea, int Scale)[] points) =>
        JsonSerializer.Serialize(new
        {
            id,
            code = 551,
            time = "2026/12/25 06:00:10.123",
            issue = new { source = "気象庁", time = "2026/12/25 06:00:05", type, correct = "None" },
            earthquake = new
            {
                time,
                hypocenter = name.Length > 0
                    ? new { name, latitude = 35.6, longitude = 140.1, depth = 70, magnitude = 4.5 }
                    : new { name, latitude = -200.0, longitude = -200.0, depth = -1, magnitude = -1.0 },
                maxScale,
                domesticTsunami = name.Length > 0 ? "None" : "Checking",
                foreignTsunami = "Unknown",
            },
            points = points.Select(p => new { pref = p.Pref, addr = p.Addr, isArea = p.IsArea, scale = p.Scale }),
        });

    public static string EewJson(string id, string eventId, int serial, bool cancelled = false, bool test = false,
        params (string Pref, string Name, int From, int To, string Kind, string? Arrival)[] areas) =>
        JsonSerializer.Serialize(new
        {
            id,
            code = 556,
            time = "2026/12/25 05:58:10.500",
            test,
            cancelled,
            issue = new { time = "2026/12/25 05:58:10", eventId, serial = serial.ToString() },
            earthquake = new
            {
                originTime = "2026/12/25 05:58:00",
                arrivalTime = "2026/12/25 05:58:05",
                condition = "",
                hypocenter = new { name = "千葉県東方沖", reduceName = "千葉県東方沖", latitude = 35.5, longitude = 141.0, depth = 30, magnitude = 6.8 },
            },
            areas = areas.Select(a => new { pref = a.Pref, name = a.Name, scaleFrom = a.From, scaleTo = a.To, kindCode = a.Kind, arrivalTime = a.Arrival }),
        });

    public static readonly CoastCatalog Coasts = CoastCatalog.Default;

    public static string File(string path) => System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Data", path));

    public static JsonElement Json(string path)
    {
        using var document = JsonDocument.Parse(File(path));
        return document.RootElement.Clone();
    }

    /// <summary>Wolfx の見本の電文を、発表の1秒後に受信したものとして読み込む。</summary>
    public static EewReport Wolfx(string name)
    {
        using var document = JsonDocument.Parse(File($"wolfx/{name}.json"));
        var issuedAt = WolfxParser.ParseEew(document.RootElement, null)!.IssuedAt!.Value;
        return WolfxParser.ParseEew(document.RootElement, issuedAt.AddSeconds(1))!;
    }

    public static QuakeReport Quake(string json) => Assert.IsType<QuakeReport>(MessageParser.Parse(json));
    public static EewReport Eew(string json) => Assert.IsType<EewReport>(MessageParser.Parse(json));
}
