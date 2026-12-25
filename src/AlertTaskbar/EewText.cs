using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>緊急地震速報の内容を、帯とポップアップで同じ言い回しにするための文章。</summary>
internal static class EewText
{
    public const string Credit = "情報源: 気象庁（P2P地震情報・Wolfx Project も経由）";

    public static readonly Color Forecast = Color.FromArgb(0xB4, 0x53, 0x09);

    public static string Title(EewStatus eew) =>
        (eew.IsDrill ? "【訓練】" : "") + (eew.Report.IsWarning ? "緊急地震速報（警報）" : "緊急地震速報（予報）");

    public static Color HeaderColor(EewStatus eew) => eew.Report.IsWarning ? Palette.Eew : Forecast;

    /// <summary>帯の「到達」の欄。時間を示せないときは null。</summary>
    public static (string Caption, string Value)? Side(ArrivalForecast arrival) => arrival.Kind switch
    {
        ArrivalKind.Official => ("揺れの到達", $"あと{arrival.Seconds}秒"),
        ArrivalKind.Estimate => ("到達の目安", $"約{arrival.Seconds}秒"),
        ArrivalKind.Arrived => ("揺れの到達", "到達"),
        ArrivalKind.Imminent => ("揺れの到達", "すぐ"),
        _ => null,
    };

    /// <summary>ポップアップの地図で、現在地の横に出す短い文。</summary>
    public static string? HomeNote(ArrivalForecast arrival) => arrival.Kind switch
    {
        ArrivalKind.Official => $"あと約{arrival.Seconds}秒",
        ArrivalKind.Estimate => $"目安 約{arrival.Seconds}秒",
        ArrivalKind.Arrived => "到達",
        ArrivalKind.Imminent => "すぐ",
        _ => null,
    };

    /// <summary>登録地点の区域に予想が出ているときの、とるべき行動。</summary>
    public static string Advice(EewStatus eew) =>
        eew.IsLocalStrong ? "頭を守り、丈夫な机の下など安全な場所へ"
        : eew.Report.IsWarning ? "現在地は警報の対象外ですが、念のため注意してください"
        : "強い揺れの予想ではありませんが、念のため注意してください";

    /// <summary>登録地点の区域に予想が出ていないことの説明。まだ発表されていないだけの場合と区別する。</summary>
    public static string NoLocalForecast(EewReport report) =>
        report.IsWarning ? "登録した現在地は警報の対象に入っていません"
        : report.Areas.Count == 0 && report.MaxScale >= 40 ? "各地の予想震度は、まだ発表されていません"
        : "登録した現在地に震度4以上の予想は出ていません";

    public static string Sentence(ArrivalForecast arrival) => arrival.Kind switch
    {
        ArrivalKind.Official => $"揺れの到達まで 約{arrival.Seconds}秒",
        ArrivalKind.Estimate => $"揺れの到達の目安 約{arrival.Seconds}秒",
        ArrivalKind.Arrived => "揺れが到達した見込みです",
        ArrivalKind.Imminent => "すぐに強い揺れが来るおそれ",
        _ => "",
    };
}
