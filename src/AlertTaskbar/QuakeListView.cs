using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>
/// 最近の地震の行を縦に並べ、スクロールできるようにした部品。
/// Windows 標準のリストは、ホイール1目盛りで3行ずつ飛び、速く回すと縞模様が入れ替わってちらつくので、画素単位で滑らかに動かす。
/// </summary>
internal sealed class QuakeListView : Control
{
    private const int LogicalRowHeight = 62;
    /// <summary>右端の、スクロールバーのために空けておく幅。</summary>
    private const int BarArea = 16;
    /// <summary>ホイール1目盛りで動かす行数。偶数なら、止まったときの縞模様が回す前と同じになる。</summary>
    private const int RowsPerNotch = 2;
    /// <summary>目標の位置に近づく速さ。この時間で、残りの距離が約3分の1になる。</summary>
    private static readonly TimeSpan Easing = TimeSpan.FromMilliseconds(50);

    private readonly QuakeMonitor _monitor;
    private readonly System.Windows.Forms.Timer _animation = new() { Interval = 10 };
    /// <summary>描いておいた行の画像。動かすたびに文字を描き直さず、これを貼るだけにする。</summary>
    private readonly Dictionary<QuakeRecord, Bitmap> _rows = [];
    private List<QuakeRecord> _items = [];
    private QuakeRecord? _selected;
    /// <summary>今の表示位置と、向かっている位置 (先頭からの画素数)。</summary>
    private double _offset, _target;
    private long _lastFrameAt;
    private int _hovered = -1, _pressed = -1;
    private bool _isBarHovered;
    /// <summary>つまみを動かしている間の、つまみの上端からつかんだ位置までの距離。</summary>
    private double? _grab;

    /// <summary>行が押されたか、矢印キーで選ばれたとき。</summary>
    public event Action<QuakeRecord>? Chosen;

    public QuakeListView(QuakeMonitor monitor)
    {
        _monitor = monitor;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.Selectable | ControlStyles.Opaque, true);
        AccessibleRole = AccessibleRole.List;
        AccessibleName = "最近の地震";
        _animation.Tick += (_, _) => OnFrame();
    }

    public int RowHeight => Scaled(LogicalRowHeight);
    public int Count => _items.Count;

    private double MaxOffset => Math.Max(0, (double)_items.Count * RowHeight - Height);

    private int Scaled(float value) => (int)(value * DeviceDpi / 96f);

    /// <summary>行を差し替える。途中まで動かして見ているときは、見ている行の位置を保つ。先頭を見ていたら、新しく加わった行を見せる。</summary>
    public void SetItems(IReadOnlyList<QuakeRecord> items)
    {
        var top = _offset > 0 && _items.Count > 0 ? _items[Math.Min((int)(_offset / RowHeight), _items.Count - 1)] : null;
        var moved = top is null ? 0 : items.ToList().IndexOf(top) - _items.IndexOf(top);
        _items = [.. items];
        if (_selected is not null && !_items.Contains(_selected)) _selected = null;
        ReleaseRows();
        (_offset, _target) = (Math.Clamp(_offset + moved * RowHeight, 0, MaxOffset), Math.Clamp(_target + moved * RowHeight, 0, MaxOffset));
        Invalidate();
    }

    public void ClearSelection()
    {
        _selected = null;
        Invalidate();
    }

    public void ScrollToTop() => ScrollTo(0, animates: false);

    /// <summary>行の画像を捨てる。内容や大きさが変わったときと、一覧を閉じたときに呼ぶ。</summary>
    public void ReleaseRows()
    {
        foreach (var row in _rows.Values) row.Dispose();
        _rows.Clear();
    }

    // ---- 動き ----

    private void ScrollTo(double target, bool animates = true)
    {
        _target = Math.Clamp(target, 0, MaxOffset);
        // Windows の設定で「アニメーション効果」を切っている人には、すぐに動かす
        if (!animates || !NativeMethods.IsAnimationEnabled)
        {
            _animation.Stop();
            _offset = _target;
            UpdateHover();
            Invalidate();
            return;
        }
        if (_animation.Enabled || _offset == _target) return;
        _lastFrameAt = Stopwatch.GetTimestamp();
        _animation.Start();
    }

    private void OnFrame()
    {
        var elapsed = Stopwatch.GetElapsedTime(_lastFrameAt);
        _lastFrameAt = Stopwatch.GetTimestamp();
        _offset += (_target - _offset) * (1 - Math.Exp(-elapsed / Easing));
        if (Math.Abs(_target - _offset) < 0.5)
        {
            _offset = _target;
            _animation.Stop();
        }
        UpdateHover();
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        // 標準は3。1画面ずつ動かす設定なら負の値になる
        var lines = SystemInformation.MouseWheelScrollLines;
        var distance = lines < 0 ? Height : RowHeight * RowsPerNotch * lines / 3.0;
        // 動いている途中でも目標に足していくので、速く回しても取りこぼしたり遅れたりしない
        ScrollTo(_target - e.Delta / 120.0 * distance);
    }

    // ---- 操作 ----

    /// <summary>スクロールバーのつまみ。すべての行が見えていれば null。</summary>
    private RectangleF? Thumb
    {
        get
        {
            if (MaxOffset <= 0) return null;
            float margin = Scaled(4), track = Height - margin * 2;
            var length = Math.Max(Scaled(28), (float)(track * Height / (Height + MaxOffset)));
            var width = Scaled(_isBarHovered || _grab is not null ? 8 : 5);
            return new RectangleF(Width - margin - width, margin + (track - length) * (float)(_offset / MaxOffset), width, length);
        }
    }

    private bool IsOnBar(Point p) => MaxOffset > 0 && p.X >= Width - Scaled(BarArea);

    private int IndexAt(Point p)
    {
        if (!ClientRectangle.Contains(p) || IsOnBar(p)) return -1;
        var index = (int)((p.Y + _offset) / RowHeight);
        return index < _items.Count ? index : -1;
    }

    private void UpdateHover() => UpdateHover(IsHandleCreated ? PointToClient(MousePosition) : new Point(-1, -1));

    private void UpdateHover(Point p)
    {
        var (hovered, isBarHovered) = (IndexAt(p), ClientRectangle.Contains(p) && IsOnBar(p));
        if ((hovered, isBarHovered) == (_hovered, _isBarHovered)) return;
        (_hovered, _isBarHovered) = (hovered, isBarHovered);
        Cursor = hovered >= 0 ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button != MouseButtons.Left) return;
        if (IsOnBar(e.Location) && Thumb is { } thumb)
        {
            if (e.Y >= thumb.Top && e.Y < thumb.Bottom) _grab = e.Y - thumb.Top;
            else ScrollTo(_target + (e.Y < thumb.Top ? -1 : 1) * (Height - RowHeight));
        }
        else _pressed = IndexAt(e.Location);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_grab is not { } grab || Thumb is not { } thumb)
        {
            UpdateHover(e.Location);
            return;
        }
        float margin = Scaled(4), range = Height - margin * 2 - thumb.Height;
        if (range > 0) ScrollTo((e.Y - grab - margin) / range * MaxOffset, animates: false);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button != MouseButtons.Left) return;
        var pressed = _pressed;
        (_pressed, _grab) = (-1, null);
        UpdateHover(e.Location);
        Invalidate();
        if (pressed >= 0 && pressed == IndexAt(e.Location)) Choose(pressed);
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        UpdateHover(new Point(-1, -1));
    }

    private void Choose(int index)
    {
        _selected = _items[index];
        Invalidate();
        Chosen?.Invoke(_items[index]);
    }

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.PageUp or Keys.PageDown or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        var current = _selected is null ? -1 : _items.IndexOf(_selected);
        var page = Math.Max(1, Height / RowHeight - 1);
        int? next = e.KeyCode switch
        {
            Keys.Up => current - 1,
            Keys.Down => current + 1,
            Keys.PageUp => current - page,
            Keys.PageDown => current + page,
            Keys.Home => 0,
            Keys.End => _items.Count - 1,
            _ => null,
        };
        if (next is null || _items.Count == 0) return;
        var index = Math.Clamp(next.Value, 0, _items.Count - 1);
        // 選んだ行が全部見えるところまで動かす
        double top = index * RowHeight, bottom = top + RowHeight - Height;
        if (_target > top) ScrollTo(top);
        else if (_target < bottom) ScrollTo(bottom);
        Choose(index);
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        ReleaseRows();
        ScrollTo(_target, animates: false);
    }

    // ---- 描画 ----

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        using (var back = new SolidBrush(Palette.Surface)) g.FillRectangle(back, ClientRectangle);
        // 描いておいた画像を、拡大や縮小をせずにそのまま貼る
        (g.InterpolationMode, g.PixelOffsetMode) = (InterpolationMode.NearestNeighbor, PixelOffsetMode.Half);
        var height = RowHeight;
        for (var i = (int)(_offset / height); i < _items.Count; i++)
        {
            var bounds = new Rectangle(0, (int)Math.Round(i * (double)height - _offset), Width, height);
            if (bounds.Top >= Height) break;
            g.DrawImage(GetRow(i), bounds);
            if (i == _hovered)
            {
                using var light = new SolidBrush(Color.FromArgb(18, Color.White));
                g.FillRectangle(light, bounds);
            }
            if (_items[i] == _selected)
            {
                using var accent = new SolidBrush(Palette.Accent);
                g.FillRectangle(accent, bounds.X, bounds.Y, Scaled(4), bounds.Height);
            }
        }
        if (Thumb is not { } thumb) return;
        (g.SmoothingMode, g.PixelOffsetMode) = (SmoothingMode.AntiAlias, PixelOffsetMode.Default);
        using var path = Palette.RoundedRectangle(thumb, thumb.Width / 2);
        using var brush = new SolidBrush(Color.FromArgb(_isBarHovered || _grab is not null ? 230 : 150, 0x9A, 0xA0, 0xAA));
        g.FillPath(brush, path);
    }

    private Bitmap GetRow(int index)
    {
        if (_rows.TryGetValue(_items[index], out var row)) return row;
        row = new Bitmap(Math.Max(1, Width), RowHeight, PixelFormat.Format32bppRgb);
        using var g = Graphics.FromImage(row);
        DrawRow(g, row.Size, DeviceDpi / 96f, _items[index], index % 2 == 0 ? Palette.SurfaceAlt : Palette.Surface);
        return _rows[_items[index]] = row;
    }

    private void DrawRow(Graphics g, Size size, float scale, QuakeRecord quake, Color back)
    {
        g.Clear(back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        RectangleF Area(float x, float y, float width, float height) => new(x * scale, y * scale, width * scale, height * scale);
        var textWidth = size.Width / scale - 62 - BarArea;

        var local = quake.LocalIntensityAt(_monitor.Home, _monitor.Catalog);
        Palette.DrawBadge(g, Area(12, 14, 42, 34), local?.Scale ?? Intensity.Unknown);

        using var text = new SolidBrush(Palette.Text);
        using var sub = new SolidBrush(Palette.SubText);
        using var warning = new SolidBrush(Palette.Warning);
        using var format = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };

        // 長くて収まらない行は、途中で切れないように字を小さくする
        void Line(string value, float fontSize, FontStyle style, Brush brush, float y, float height)
        {
            using var font = Palette.FittingFont(g, value, fontSize * scale, style, textWidth * scale);
            g.DrawString(value, font, brush, Area(62, y, textWidth, height), format);
        }

        var drill = quake.IsDrill ? "【訓練】" : "";
        Line($"{drill}{quake.OccurredAt:M/d HH:mm}　{quake.PlaceText}", 13.5f, FontStyle.Bold, text, 5, 19);
        // 海外の地震では深さが発表されない
        var depth = quake.IsForeign ? "" : "　" + quake.Hypocenter.DepthText;
        Line(quake.MaxScaleText + (quake.Hypocenter.Name.Length > 0 ? $"　{quake.Hypocenter.MagnitudeText}{depth}" : ""), 12, FontStyle.Regular, text, 23, 17);
        var localText = quake.LocalText(_monitor.Home, _monitor.Catalog);
        Line(quake.TsunamiText.Length > 0 ? $"{localText}　/　{quake.TsunamiText}" : localText,
            12, FontStyle.Regular, quake.HasTsunamiWarning ? warning : sub, 40, 17);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _animation.Dispose();
            ReleaseRows();
        }
        base.Dispose(disposing);
    }
}
