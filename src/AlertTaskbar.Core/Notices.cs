using System.Globalization;

namespace AlertTaskbar.Core;

/// <summary>津波の発表の重さ。大きいほど重い。</summary>
public enum TsunamiGrade
{
    None,
    /// <summary>津波予報 (若干の海面変動)。被害の心配はない。</summary>
    Forecast,
    /// <summary>津波注意報。</summary>
    Watch,
    /// <summary>津波警報。</summary>
    Warning,
    /// <summary>大津波警報。</summary>
    MajorWarning,
}

/// <param name="Name">津波予報区の名前 (例: 千葉県九十九里・外房)。</param>
/// <param name="Height">予想される高さ (例: 3m、10m超、巨大)。不明なら空。</param>
/// <param name="Condition">「ただちに津波来襲と予測」など、第1波の状況。なければ空。</param>
public sealed record TsunamiArea(string Name, TsunamiGrade Grade, string Height, DateTimeOffset? ArrivalTime, string Condition)
{
    public bool IsImmediate => Condition.Contains("ただちに");
    public bool HasArrived => Condition.Contains("到達");

    /// <summary>
    /// 予想される高さを比べるための値 (m)。分からなければ 0。
    /// 規模がまだ分からない巨大地震で使われる「巨大」と「高い」は、それぞれの発表で最も高い区分とみなす。
    /// </summary>
    public double HeightMeters => Height switch
    {
        "巨大" => 11,
        "高い" => 3,
        _ when double.TryParse(string.Concat(Height.TakeWhile(c => char.IsAsciiDigit(c) || c == '.')), NumberStyles.Float, CultureInfo.InvariantCulture, out var meters) =>
            Height.EndsWith("超") ? meters + 1 : meters,
        _ => 0,
    };
}

/// <summary>津波警報・注意報・予報の発表。毎回、その時点で発表中のすべての予報区が入っている。解除されたら区域は空。</summary>
public sealed record TsunamiReport(string Id, DateTimeOffset? ReceivedAt, DateTimeOffset IssuedAt, IReadOnlyList<TsunamiArea> Areas)
    : FeedMessage(Id, ReceivedAt)
{
    /// <summary>全国で最も重い発表。</summary>
    public TsunamiGrade Grade { get; } = Areas.Select(a => a.Grade).DefaultIfEmpty(TsunamiGrade.None).Max();

    /// <summary>注意報以上が出ている予報区。</summary>
    public IReadOnlyList<TsunamiArea> InEffect { get; } = [.. Areas.Where(a => a.Grade >= TsunamiGrade.Watch).OrderByDescending(a => a.Grade)];
}

public enum SpecialKind { NankaiTrough, SubsequentEarthquake }

/// <summary>南海トラフ地震臨時情報と、北海道・三陸沖後発地震注意情報。</summary>
/// <param name="Label">「巨大地震注意」「調査中」など。なければ空。</param>
public sealed record SpecialReport(
    string Id, DateTimeOffset? ReceivedAt, SpecialKind Kind, DateTimeOffset IssuedAt, string Title, string Label, string Text, bool IsCancelled)
    : FeedMessage(Id, ReceivedAt)
{
    /// <summary>どの配信元から届いても、同じ発表なら同じになる。</summary>
    public string Key => $"{Kind}-{IssuedAt.ToUnixTimeSeconds()}";

    public string FullTitle => Label.Length > 0 ? $"{Title}（{Label}）" : Title;

    /// <summary>注意を続ける期間。防災対応の呼びかけは1週間が目安とされている。</summary>
    public TimeSpan Duration => Label.Contains("調査") ? TimeSpan.FromDays(1) : TimeSpan.FromDays(7);
}

/// <summary>P2P地震情報の利用者が「揺れた」と知らせた報告をまとめたもの。気象庁の発表ではない。</summary>
/// <param name="Confidence">配信元が計算した信頼度。0 なら表示しない扱い。</param>
/// <param name="Prefs">報告の多い都道府県 (「千葉」のように「県」は付かない)。</param>
public sealed record FeltReport(
    string Id, DateTimeOffset? ReceivedAt, DateTimeOffset StartedAt, DateTimeOffset UpdatedAt, int Count, double Confidence, IReadOnlyList<string> Prefs)
    : FeedMessage(Id, ReceivedAt);

/// <summary>地震の一覧が更新されたという合図。内容は使わず、気象庁の公式データを早めに確認するきっかけにする。</summary>
public sealed record QuakeHint() : FeedMessage("", null);
