using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AlertTaskbar.Core;

/// <summary>
/// 入力された座標を読み取る。「35.68, 139.76」のほか、度分秒 (35°40'52"N 139°46'01"E)、
/// 「北緯35.68度 東経139.76度」、Google マップの URL に対応する。
/// </summary>
public static partial class CoordinateParser
{
    public static GeoPoint? Parse(string input)
    {
        // ″ は正規化で ′′ に分かれるので、秒の記号に戻す
        var text = input.Normalize(NormalizationForm.FormKC).Replace("′′", "\"").Replace("''", "\"").Replace('、', ',').Trim();

        var url = PlaceUrl().Match(text);
        if (!url.Success) url = MapUrl().Match(text);
        if (url.Success) return Create(Number(url.Groups[1]), Number(url.Groups[2]));

        var matches = Angle().Matches(text);
        if (matches.Count != 2 || Angle().Replace(text, "").Trim(' ', ',', '/', '\t', '\r', '\n', '(', ')').Length > 0) return null;

        var (first, firstAxis) = Read(matches[0]);
        var (second, secondAxis) = Read(matches[1]);
        if (firstAxis is not null && firstAxis == secondAxis) return null;
        // 向きの記号がなければ「緯度, 経度」の順とみなす。90を超える値は緯度ではありえないので、逆順と判断する
        var isReversed = firstAxis == Axis.Lon || secondAxis == Axis.Lat ||
                         (firstAxis is null && secondAxis is null && Math.Abs(first) > 90);
        return isReversed ? Create(second, first) : Create(first, second);
    }

    private enum Axis { Lat, Lon }

    private static (double Value, Axis? Axis) Read(Match m)
    {
        var degrees = Number(m.Groups["d"]);
        var value = Math.Abs(degrees) + Number(m.Groups["m"]) / 60 + Number(m.Groups["s"]) / 3600;
        var mark = (m.Groups["prefix"].Value + m.Groups["suffix"].Value).ToUpperInvariant();
        var isNegative = m.Groups["d"].Value.StartsWith('-') || mark.Contains('S') || mark.Contains('W') || mark.Contains('南') || mark.Contains('西');
        Axis? axis = mark.IndexOfAny(['N', 'S', '緯']) >= 0 ? Axis.Lat : mark.IndexOfAny(['E', 'W', '経']) >= 0 ? Axis.Lon : null;
        return (isNegative ? -value : value, axis);
    }

    private static GeoPoint? Create(double lat, double lon) =>
        Math.Abs(lat) <= 90 && Math.Abs(lon) <= 180 ? new GeoPoint(lat, lon) : null;

    private static double Number(Group g) =>
        g.Success ? double.Parse(g.Value, NumberStyles.Float, CultureInfo.InvariantCulture) : 0;

    /// <summary>場所を選んだときの URL。地図の中心 (@) ではなく、選んだ場所の座標を使う。</summary>
    [GeneratedRegex(@"!3d(-?\d+(?:\.\d+)?)!4d(-?\d+(?:\.\d+)?)")]
    private static partial Regex PlaceUrl();

    [GeneratedRegex(@"[@=](-?\d+(?:\.\d+)?),(?:%20|\+)?(-?\d+(?:\.\d+)?)")]
    private static partial Regex MapUrl();

    [GeneratedRegex("""
        (?<prefix>北緯|南緯|東経|西経|緯度|経度|[NSEW])?\s*[:=]?\s*
        (?<![\d.])(?<d>[-+]?\d{1,3}(?:\.\d+)?)(?![\d.])\s*
        (?:[°度]\s*
          (?:(?<m>\d{1,2}(?:\.\d+)?)\s*['′’分]\s*
            (?:(?<s>\d{1,2}(?:\.\d+)?)\s*["”秒]\s*)?
          )?
        )?
        (?(prefix)|(?<suffix>[NSEW])?)
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.IgnoreCase)]
    private static partial Regex Angle();
}
