using System.Drawing.Drawing2D;
using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <param name="Areas">塗り分ける区域と震度。</param>
/// <param name="HomeNote">現在地の横に出す短い文 (例: あと約12秒)。</param>
/// <param name="Tsunami">海岸線に色を付ける津波の発表。</param>
/// <param name="LocalCoast">現在地の近くの津波予報区。ここを中心に拡大する。</param>
internal sealed record MapScene(
    IReadOnlyDictionary<AreaShape, int> Areas, GeoPoint? Epicenter, Municipality? Home,
    WaveModel? Wave = null, TimeSpan? SinceOrigin = null, string? HomeNote = null, TsunamiReport? Tsunami = null, string? LocalCoast = null)
{
    public static readonly IReadOnlyDictionary<AreaShape, int> NoAreas = new Dictionary<AreaShape, int>();
}

/// <summary>震源・現在地・震度・波の広がりを描く地図。動かない部分は画像に描いておき、毎回使い回す。</summary>
/// <param name="compact">タスクバー用の小さな地図。文字を省き、震源と現在地の位置関係が分かるように拡大する。</param>
internal sealed class MapView(AreaCatalog catalog, bool compact = false) : IDisposable
{
    /// <summary>これより遠い地震では、現在地まで入れると地図が小さくなりすぎるので省く。</summary>
    private const double MaxHomeDistanceKm = 700;
    private const float LegendHeight = 20;

    private static readonly Color Sea = Color.FromArgb(0x12, 0x1C, 0x2A), Land = Color.FromArgb(0x3C, 0x42, 0x4B),
        Border = Color.FromArgb(0x5A, 0x61, 0x6C), SWave = Color.FromArgb(0xFF, 0x5A, 0x3C), PWave = Color.FromArgb(0x6C, 0xC5, 0xFF);

    public const double MinZoom = 0.4, MaxZoom = 8;

    /// <summary>利用者がホイールで決めた倍率。警報中は現在地と震源が必ず入るよう、使わない。</summary>
    public double Zoom { get; set; } = 1;

    private Bitmap? _base;
    private MapProjection? _projection;
    private (Size Size, GeoPoint? Epicenter, Municipality? Home, int AreasHash, double Zoom)? _baseKey;

    public void Draw(Graphics g, Rectangle bounds, float scale, MapScene scene)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        var epicenter = IsOnMap(scene.Epicenter) ? scene.Epicenter : null;
        PrepareBase(bounds.Size, scale, scene, epicenter);
        // 小さな地図では、印や線も地図の高さに合わせて細くする
        var mark = compact ? scale * Math.Clamp(bounds.Height / scale / 80, 0.35f, 1) : scale;

        var state = g.Save();
        g.ResetTransform();
        g.SetClip(bounds, CombineMode.Intersect);
        g.DrawImageUnscaled(_base!, bounds.Location);
        g.TranslateTransform(bounds.X, bounds.Y);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        if (scene is { Wave: { } wave, SinceOrigin: { } elapsed })
        {
            DrawWave(g, wave.Epicenter, wave.PWaveRadiusKm(elapsed), PWave, Math.Max(1.1f * scale, 1.6f * mark), fillAlpha: 0);
            DrawWave(g, wave.Epicenter, wave.SWaveRadiusKm(elapsed), SWave, Math.Max(1.8f * scale, 2.6f * mark), fillAlpha: compact ? 70 : 46);
        }
        if (epicenter is { } source) DrawEpicenter(g, Point(source), mark);
        if (scene.Home is { } home)
            DrawHome(g, Point(home.Location), epicenter is { } from ? Point(from) : null, compact ? mark : scale, bounds.Size, home.Name, scene.HomeNote);
        if (!compact) DrawLegend(g, bounds.Size, scale, scene, epicenter is not null);
        g.Restore(state);
    }

    private static bool IsOnMap(GeoPoint? p) => p is { Lat: > 20 and < 50, Lon: > 120 and < 156 };

    private PointF Point(GeoPoint p)
    {
        var (x, y) = _projection!.Project(p);
        return new PointF((float)x, (float)y);
    }

    private void PrepareBase(Size size, float scale, MapScene scene, GeoPoint? epicenter)
    {
        var hash = new HashCode();
        foreach (var (area, intensity) in scene.Areas) hash.Add((area.Name, intensity));
        foreach (var coast in scene.Tsunami?.InEffect ?? []) hash.Add((coast.Name, coast.Grade));
        hash.Add(scene.LocalCoast);
        var zoom = scene.Wave is null ? Zoom : 1;
        var key = (size, epicenter, scene.Home, hash.ToHashCode(), zoom);
        if (_base is not null && _baseKey == key) return;

        _projection = MapProjection.Fit(PointsToShow(scene, epicenter), size.Width, size.Height,
            compact ? size.Height * 0.16 : 26 * scale, compact ? 0.45 : 2.2, zoom, epicenter);
        _base?.Dispose();
        _base = new Bitmap(size.Width, size.Height);
        _baseKey = key;

        using var g = Graphics.FromImage(_base);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Sea);
        using var border = new Pen(compact ? Color.FromArgb(110, Border) : Border, Math.Max(1, 0.8f * scale));
        foreach (var area in catalog.Areas)
        {
            using var fill = new SolidBrush(scene.Areas.TryGetValue(area, out var intensity) ? Palette.ForScale(intensity).Back : Land);
            foreach (var ring in area.Rings)
            {
                if (!Overlaps(ring)) continue;
                var points = Array.ConvertAll(ring, p => Point(new GeoPoint(p.Y, p.X)));
                g.FillPolygon(fill, points);
                g.DrawPolygon(border, points);
            }
        }
        if (scene.Tsunami is { } tsunami) DrawCoasts(g, tsunami, compact ? 3 * scale : 5 * scale);
    }

    private void DrawCoasts(Graphics g, TsunamiReport tsunami, float width)
    {
        // 重いものを後から描いて、境目で隠れないようにする
        foreach (var coast in tsunami.InEffect.Reverse())
        {
            if (CoastCatalog.Default.Find(coast.Name) is not { } shape) continue;
            using var pen = new Pen(NoticeText.MapColor(coast.Grade).Back, width) { LineJoin = LineJoin.Round, StartCap = LineCap.Round, EndCap = LineCap.Round };
            using var land = new SolidBrush(Land);
            foreach (var line in shape.Lines)
            {
                if (line.Length < 2 || !Overlaps(line)) continue;
                var points = Array.ConvertAll(line, p => Point(new GeoPoint(p.Y, p.X)));
                // 北方領土は震度の区域にないので、海岸線だけが浮かないように島の形を塗る
                if (line.Length > 3 && line[0] == line[^1]) g.FillPolygon(land, points);
                g.DrawLines(pen, points);
            }
        }
    }

    private bool Overlaps((double X, double Y)[] ring)
    {
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue;
        foreach (var (x, y) in ring)
        {
            (minX, maxX) = (Math.Min(minX, x), Math.Max(maxX, x));
            (minY, maxY) = (Math.Min(minY, y), Math.Max(maxY, y));
        }
        return maxX >= _projection!.West && minX <= _projection.East && maxY >= _projection.South && minY <= _projection.North;
    }

    private List<GeoPoint> PointsToShow(MapScene scene, GeoPoint? epicenter)
    {
        var points = new List<GeoPoint>();
        if (scene.Tsunami is { InEffect.Count: > 0 } tsunami)
        {
            if (scene is { LocalCoast: { } name, Home: { } here })
            {
                // 現在地の近くの海岸が見える大きさにする
                var reach = compact ? 50 : 110;
                points.Add(here.Location);
                points.AddRange(CoastPoints(name).Where(p => Geo.DistanceKm(p, here.Location) < reach));
                return points;
            }
            points.AddRange(tsunami.InEffect.SelectMany(a => CoastPoints(a.Name)));
            if (points.Count > 0) return points;
        }
        // 警報の対象に入っていれば、どれだけ離れていても現在地を入れる
        var isHomeTargeted = scene.Home is { } h && catalog.FindArea(h.Area) is { } homeArea && scene.Areas.ContainsKey(homeArea);
        if (epicenter is { } source)
        {
            points.Add(source);
            // 小さな地図では、震源と現在地が離れて見えることを優先する
            if (compact && scene.Home is { } near && (isHomeTargeted || Geo.DistanceKm(source, near.Location) < MaxHomeDistanceKm))
                return [source, near.Location];
        }
        // 広い範囲で弱く揺れた地震では、強く揺れた区域だけに合わせて拡大する
        var strongest = scene.Areas.Values.DefaultIfEmpty(0).Max();
        foreach (var (area, intensity) in scene.Areas)
        {
            if (intensity < strongest - (compact ? 5 : 15)) continue;
            var ring = area.Rings[0];
            points.Add(new GeoPoint(ring.Min(p => p.Y), ring.Min(p => p.X)));
            points.Add(new GeoPoint(ring.Max(p => p.Y), ring.Max(p => p.X)));
        }
        if (scene.Home is { } home && (points.Count == 0 || isHomeTargeted || points.Min(p => Geo.DistanceKm(p, home.Location)) < MaxHomeDistanceKm))
            points.Add(home.Location);
        // 何も分からなければ日本全体を出す
        if (points.Count == 0) points.AddRange([new GeoPoint(30.5, 129), new GeoPoint(45.6, 146)]);
        return points;
    }

    private static IEnumerable<GeoPoint> CoastPoints(string name) =>
        CoastCatalog.Default.Find(name)?.Lines.SelectMany(l => l).Select(p => new GeoPoint(p.Y, p.X)) ?? [];

    private void DrawWave(Graphics g, GeoPoint center, double? radiusKm, Color color, float width, int fillAlpha)
    {
        // 画面の外まで広がりきった波は描かない
        if (radiusKm is not { } radius || radius > 2500) return;
        var points = new PointF[96];
        for (var i = 0; i < points.Length; i++) points[i] = Point(Geo.Destination(center, i * 360.0 / points.Length, radius));
        if (fillAlpha > 0)
        {
            using var fill = new SolidBrush(Color.FromArgb(fillAlpha, color));
            g.FillPolygon(fill, points);
        }
        using var pen = new Pen(color, width);
        g.DrawPolygon(pen, points);
    }

    private static void DrawEpicenter(Graphics g, PointF p, float scale)
    {
        var r = 7 * scale;
        foreach (var (color, width) in new[] { (Color.White, 6f), (Color.FromArgb(0xE6, 0x00, 0x26), 3.4f) })
        {
            using var pen = new Pen(color, width * scale) { StartCap = LineCap.Round, EndCap = LineCap.Round };
            g.DrawLine(pen, p.X - r, p.Y - r, p.X + r, p.Y + r);
            g.DrawLine(pen, p.X - r, p.Y + r, p.X + r, p.Y - r);
        }
    }

    private void DrawHome(Graphics g, PointF p, PointF? epicenter, float scale, Size size, string name, string? note)
    {
        // 地図の外なら出さない
        if (p.X < 0 || p.Y < 0 || p.X > size.Width || p.Y > size.Height) return;
        var r = 6 * scale;
        // 震度のどの色の上でも見分けられるよう、黒縁・白・濃い青の三重にする
        foreach (var (color, ratio) in new[] { (Color.FromArgb(0x10, 0x14, 0x1A), 1.28f), (Color.White, 1.05f), (Color.FromArgb(0x0B, 0x3C, 0xA8), 0.6f) })
        {
            using var fill = new SolidBrush(color);
            g.FillEllipse(fill, p.X - r * ratio, p.Y - r * ratio, r * ratio * 2, r * ratio * 2);
        }
        if (compact) return;

        using var small = Palette.Font(12 * scale, FontStyle.Bold);
        using var large = Palette.Font(16 * scale, FontStyle.Bold);
        var nameSize = g.MeasureString(name, small);
        var noteSize = note is null ? SizeF.Empty : g.MeasureString(note, large);
        var box = new SizeF(Math.Max(nameSize.Width, noteSize.Width) + 4 * scale, nameSize.Height + noteSize.Height + 2 * scale);
        // 震源の印に重ならないよう反対側に出す。収まらなければもう一方の側にする
        var gap = r + 4 * scale;
        bool fitsRight = p.X + gap + box.Width <= size.Width, fitsLeft = p.X - gap - box.Width >= 0;
        var onLeft = fitsLeft && (epicenter is { } e && e.X >= p.X || !fitsRight);
        var x = onLeft ? p.X - gap - box.Width : Math.Min(p.X + gap, size.Width - box.Width);
        var y = Math.Clamp(p.Y - box.Height / 2, 2, Math.Max(2, size.Height - LegendHeight * scale - box.Height - 2));

        DrawBackdrop(g, new RectangleF(x, y, box.Width, box.Height), scale);
        using var white = new SolidBrush(Color.White);
        using var yellow = new SolidBrush(Color.FromArgb(0xFF, 0xD5, 0x4A));
        g.DrawString(name, small, white, x + 2 * scale, y + scale);
        if (note is not null) g.DrawString(note, large, yellow, x + 2 * scale, y + scale + nameSize.Height);
    }

    /// <summary>どんな色の区域に重なっても文字が読めるようにする、半透明の下地。</summary>
    private static void DrawBackdrop(Graphics g, RectangleF bounds, float scale)
    {
        using var path = Palette.RoundedRectangle(bounds, 4 * scale);
        using var brush = new SolidBrush(Color.FromArgb(200, 0x10, 0x14, 0x1A));
        g.FillPath(brush, path);
    }

    private static void DrawLegend(Graphics g, Size size, float scale, MapScene scene, bool showsEpicenter)
    {
        List<(string Text, Color Color)> items = scene.Tsunami is { } tsunami
            ? [.. tsunami.InEffect.Select(a => a.Grade).Distinct().Select(grade => ("━ " + NoticeText.Name(grade), NoticeText.MapColor(grade).Back))]
            : [(showsEpicenter ? "× 震源" : scene.Epicenter is not null ? "震源は地図の範囲外" : "震源は調査中", Color.White)];
        if (items.Count == 0) return;
        if (scene.Wave is not null) items.AddRange([("○ S波（大きな揺れ）", SWave), ("○ P波（小さな揺れ）", PWave)]);

        using var font = Palette.Font(11.5f * scale);
        var widths = items.Select(i => g.MeasureString(i.Text, font).Width + 4 * scale).ToArray();
        var height = LegendHeight * scale;
        var x = 6 * scale;
        var y = size.Height - height - 4 * scale;
        DrawBackdrop(g, new RectangleF(x, y, widths.Sum() + 4 * scale, height), scale);
        using var format = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center };
        for (var i = 0; i < items.Count; i++)
        {
            using var brush = new SolidBrush(items[i].Color);
            g.DrawString(items[i].Text, font, brush, new RectangleF(x + 3 * scale, y, widths[i] + 4 * scale, height), format);
            x += widths[i];
        }
    }

    public void Dispose() => _base?.Dispose();
}
