using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>帯をクリックすると開く、最近の地震の一覧。</summary>
internal sealed class QuakeListForm : Form
{
    private const int LogicalWidth = 440, HeaderHeight = 44, BannerHeight = 32, FooterHeight = 28, RowHeight = 62, VisibleRows = 7;

    /// <summary>発表中の津波や臨時情報の見出し。一覧の上に並べる。</summary>
    internal sealed record Banner(string Text, Color Back, Action Open);

    private readonly QuakeMonitor _monitor;
    private readonly Func<IReadOnlyList<Banner>> _getBanners;
    private readonly ListBox _list;
    private IReadOnlyList<Banner> _banners = [];
    private Rectangle _anchor;
    private bool _reloading;

    /// <summary>行が選ばれたとき。</summary>
    public event Action<QuakeRecord>? QuakeSelected;

    public QuakeListForm(QuakeMonitor monitor, Func<IReadOnlyList<Banner>> getBanners)
    {
        (_monitor, _getBanners) = (monitor, getBanners);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        TopMost = true;
        BackColor = Palette.Surface;
        Text = "最近の地震";
        KeyPreview = true;
        _list = new ListBox
        {
            DrawMode = DrawMode.OwnerDrawFixed,
            BorderStyle = BorderStyle.None,
            BackColor = Palette.Surface,
            IntegralHeight = false,
        };
        _list.DrawItem += DrawRow;
        _list.SelectedIndexChanged += (_, _) =>
        {
            if (!_reloading && _list.SelectedItem is QuakeRecord quake) QuakeSelected?.Invoke(quake);
        };
        Controls.Add(_list);
        Deactivate += (_, _) => Hide();
        MouseClick += (_, e) => BannerAt(e.Location)?.Open();
        MouseMove += (_, e) => Cursor = BannerAt(e.Location) is null ? Cursors.Default : Cursors.Hand;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
    }

    /// <param name="anchor">この矩形 (タスクバー上の帯) の真上に開く。</param>
    public void ShowAbove(Rectangle anchor)
    {
        _anchor = anchor;
        _list.ClearSelected();
        Reload();
        Show();
        Activate();
    }

    private int Scaled(int value) => (int)(value * DeviceDpi / 96f);

    private Banner? BannerAt(Point p)
    {
        var index = (p.Y - Scaled(HeaderHeight)) / Math.Max(1, Scaled(BannerHeight));
        return p.Y >= Scaled(HeaderHeight) && index < _banners.Count ? _banners[index] : null;
    }

    /// <summary>行と見出しの数に合わせて、大きさと位置を決める。</summary>
    private void Arrange()
    {
        _list.ItemHeight = Math.Min(255, Scaled(RowHeight));
        var top = Scaled(HeaderHeight) + Scaled(BannerHeight) * _banners.Count;
        var area = Screen.FromRectangle(_anchor).WorkingArea;
        // タスクバーを自動的に隠す設定では WorkingArea がタスクバーの下まで広がるため、帯の上端とも比べる
        var bottom = Math.Min(area.Bottom, _anchor.Top);
        var fitting = Math.Max(1, (bottom - area.Top - 8 - top - Scaled(FooterHeight)) / _list.ItemHeight);
        var rows = Math.Min(Math.Clamp(_list.Items.Count, 1, VisibleRows), fitting);
        var size = new Size(Scaled(LogicalWidth), top + _list.ItemHeight * rows + Scaled(FooterHeight));
        _list.Bounds = new Rectangle(0, top, size.Width, _list.ItemHeight * rows);
        var x = Math.Clamp(_anchor.Right - size.Width, area.Left + 8, Math.Max(area.Left + 8, area.Right - size.Width - 8));
        Bounds = new Rectangle(new Point(x, Math.Max(area.Top, bottom - size.Height - 8)), size);
    }

    public void Reload()
    {
        var selected = _list.SelectedItem;
        _reloading = true;
        _list.BeginUpdate();
        _list.Items.Clear();
        _list.Items.AddRange([.. _monitor.Records]);
        _list.SelectedItem = selected;
        _list.EndUpdate();
        _reloading = false;
        _banners = _getBanners();
        Arrange();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var scale = DeviceDpi / 96f;
        var g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.ScaleTransform(scale, scale);
        using var title = Palette.Font(16, FontStyle.Bold);
        using var small = Palette.Font(11.5f);
        using var text = new SolidBrush(Palette.Text);
        using var sub = new SolidBrush(Palette.SubText);
        using var middle = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        using var right = new StringFormat(middle) { Alignment = StringAlignment.Far };
        g.DrawString("最近の地震", title, text, new RectangleF(12, 0, 140, HeaderHeight), middle);
        g.DrawString(_monitor.Home is { } home ? $"現在地: {home.FullName}" : "現在地: 未登録", small, sub,
            new RectangleF(150, 0, LogicalWidth - 162, HeaderHeight), right);
        for (var i = 0; i < _banners.Count; i++)
        {
            var row = new RectangleF(0, HeaderHeight + BannerHeight * i, LogicalWidth, BannerHeight);
            using var back = new SolidBrush(_banners[i].Back);
            using var line = new Pen(Palette.Surface);
            using var bold = Palette.FittingFont(g, _banners[i].Text, 13, FontStyle.Bold, LogicalWidth - 50);
            g.FillRectangle(back, row);
            g.DrawLine(line, row.Left, row.Bottom, row.Right, row.Bottom);
            g.DrawString(_banners[i].Text, bold, text, new RectangleF(12, row.Y, LogicalWidth - 44, BannerHeight), middle);
            g.DrawString("›", title, text, new RectangleF(LogicalWidth - 40, row.Y, 28, BannerHeight), right);
        }
        var footer = ClientSize.Height / scale - FooterHeight;
        g.DrawString("行をクリックで地図　" + EewText.Credit, small, sub,
            new RectangleF(12, footer, LogicalWidth - 24, FooterHeight), middle);
        if (_list.Items.Count == 0)
            g.DrawString("まだ地震情報を受信していません", small, sub, new RectangleF(12, HeaderHeight + BannerHeight * _banners.Count, LogicalWidth - 24, RowHeight), middle);
    }

    private void DrawRow(object? sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || _list.Items[e.Index] is not QuakeRecord quake) return;
        var scale = DeviceDpi / 96f;
        var g = e.Graphics;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        using (var back = new SolidBrush(e.Index % 2 == 0 ? Palette.SurfaceAlt : Palette.Surface)) g.FillRectangle(back, e.Bounds);

        if ((e.State & DrawItemState.Selected) != 0)
        {
            using var accent = new SolidBrush(Palette.Accent);
            g.FillRectangle(accent, e.Bounds.X, e.Bounds.Y, 4 * scale, e.Bounds.Height);
        }

        RectangleF Area(float x, float y, float width, float height) =>
            new(e.Bounds.X + x * scale, e.Bounds.Y + y * scale, width * scale, height * scale);
        var textWidth = e.Bounds.Width / scale - 68;

        var local = quake.LocalIntensityAt(_monitor.Home, _monitor.Catalog);
        Palette.DrawBadge(g, Area(12, 14, 42, 34), local?.Scale ?? Intensity.Unknown);

        using var bold = Palette.Font(13.5f * scale, FontStyle.Bold);
        using var normal = Palette.Font(12 * scale);
        using var text = new SolidBrush(Palette.Text);
        using var sub = new SolidBrush(Palette.SubText);
        using var warning = new SolidBrush(Palette.Warning);
        using var format = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };

        var drill = quake.IsDrill ? "【訓練】" : "";
        g.DrawString($"{drill}{quake.OccurredAt:M/d HH:mm}　{quake.PlaceText}", bold, text, Area(62, 5, textWidth, 19), format);
        g.DrawString(quake.MaxScaleText + (quake.Hypocenter.Name.Length > 0 ? $"　{quake.Hypocenter.MagnitudeText}　{quake.Hypocenter.DepthText}" : ""), normal, text,
            Area(62, 23, textWidth, 17), format);
        var localText = quake.LocalText(_monitor.Home, _monitor.Catalog);
        g.DrawString(quake.TsunamiText.Length > 0 ? $"{localText}　/　{quake.TsunamiText}" : localText, normal,
            quake.HasTsunamiWarning ? warning : sub, Area(62, 40, textWidth, 17), format);
    }
}
