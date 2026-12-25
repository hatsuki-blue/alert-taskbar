namespace AlertTaskbar.Core;

/// <summary>P2P地震情報 API の震度コード (10=震度1 … 70=震度7)。</summary>
public static class Intensity
{
    public const int Unknown = -1;
    /// <summary>EEW の「〜程度以上」を表す上限値。</summary>
    public const int OrMore = 99;

    /// <summary>設定画面で選べる震度。</summary>
    public static readonly IReadOnlyList<int> Levels = [10, 20, 30, 40, 45, 50, 55, 60, 70];

    public static string Label(int scale) => scale switch
    {
        0 => "0",
        10 => "1",
        20 => "2",
        30 => "3",
        40 => "4",
        45 => "5弱",
        46 => "5弱以上(未入電)",
        50 => "5強",
        55 => "6弱",
        60 => "6強",
        70 => "7",
        _ => "不明",
    };

    /// <summary>アイコンやバッジ用の短い表記。</summary>
    public static string ShortLabel(int scale) => scale switch
    {
        46 => "5弱",
        _ when IsKnown(scale) => Label(scale),
        _ => "－",
    };

    public static string RangeLabel(int from, int to)
    {
        if (!IsKnown(from)) return IsKnown(to) ? $"最大{Label(to)}" : "不明";
        if (to == OrMore) return $"{Label(from)}程度以上";
        return !IsKnown(to) || from == to ? $"{Label(from)}程度" : $"{Label(from)}～{Label(to)}程度";
    }

    public static bool IsKnown(int scale) => scale is >= 0 and <= 70;
}
