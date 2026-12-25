using System.Diagnostics;
using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>帯をクリックすると開く、最近の地震の一覧。</summary>
internal sealed class QuakeListForm : Form
{
    private const int LogicalWidth = 440, HeaderHeight = 44, BannerHeight = 32, FooterHeight = 28, VisibleRows = 7;

    /// <summary>発表中の津波や臨時情報の見出し。一覧の上に並べる。</summary>
    internal sealed record Banner(string Text, Color Back, Action Open);

    private readonly QuakeMonitor _monitor;
    private readonly Func<IReadOnlyList<Banner>> _getBanners;
    private readonly QuakeListView _list;
    private IReadOnlyList<Banner> _banners = [];
    private Rectangle _anchor;
    /// <summary>一覧の外が押されて閉じた時点。まだなければ 0。</summary>
    private long _dismissedAt;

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
        _list = new QuakeListView(monitor);
        _list.Chosen += quake => QuakeSelected?.Invoke(quake);
        Controls.Add(_list);
        ActiveControl = _list;
        Deactivate += (_, _) =>
        {
            if (Visible) _dismissedAt = Stopwatch.GetTimestamp();
            Hide();
        };
        MouseClick += (_, e) =>
        {
            if (BannerAt(e.Location) is not { } banner) return;
            ClearSelection();
            banner.Open();
        };
        MouseMove += (_, e) => Cursor = BannerAt(e.Location) is null ? Cursors.Default : Cursors.Hand;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
    }

    /// <summary>一覧の外を押したことで、たった今閉じたか。通知アイコンを押して閉じたときに、同じ操作で開き直さないために使う。</summary>
    public bool WasJustDismissed => _dismissedAt != 0 && Stopwatch.GetElapsedTime(_dismissedAt) < TimeSpan.FromMilliseconds(400);

    /// <summary>行の選択をやめる。</summary>
    public void ClearSelection() => _list.ClearSelection();

    /// <param name="anchor">この矩形 (タスクバー上の帯) の真上に開く。</param>
    public void ShowAbove(Rectangle anchor)
    {
        _anchor = anchor;
        ClearSelection();
        Reload();
        _list.ScrollToTop();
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
        var top = Scaled(HeaderHeight) + Scaled(BannerHeight) * _banners.Count;
        var area = Screen.FromRectangle(_anchor).WorkingArea;
        // タスクバーを自動的に隠す設定では WorkingArea がタスクバーの下まで広がるため、帯の上端とも比べる
        var bottom = Math.Min(area.Bottom, _anchor.Top);
        var fitting = Math.Max(1, (bottom - area.Top - 8 - top - Scaled(FooterHeight)) / _list.RowHeight);
        var rows = Math.Min(Math.Clamp(_list.Count, 1, VisibleRows), fitting);
        var size = new Size(Scaled(LogicalWidth), top + _list.RowHeight * rows + Scaled(FooterHeight));
        // 行がないときは、代わりの文章を出せるように場所を空ける
        _list.Visible = _list.Count > 0;
        _list.Bounds = new Rectangle(0, top, size.Width, _list.RowHeight * rows);
        var x = Math.Clamp(_anchor.Right - size.Width, area.Left + 8, Math.Max(area.Left + 8, area.Right - size.Width - 8));
        Bounds = new Rectangle(new Point(x, Math.Max(area.Top, bottom - size.Height - 8)), size);
    }

    public void Reload()
    {
        _banners = _getBanners();
        _list.SetItems(_monitor.Records);
        Arrange();
        Invalidate();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        // 閉じている間は、行の画像を持ち続けない
        if (!Visible) _list.ReleaseRows();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var scale = DeviceDpi / 96f;
        var g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.ScaleTransform(scale, scale);
        using var title = Palette.Font(16, FontStyle.Bold);
        using var text = new SolidBrush(Palette.Text);
        using var sub = new SolidBrush(Palette.SubText);
        using var middle = new StringFormat(StringFormatFlags.NoWrap) { LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter };
        using var right = new StringFormat(middle) { Alignment = StringAlignment.Far };
        g.DrawString("最近の地震", title, text, new RectangleF(12, 0, 140, HeaderHeight), middle);
        DrawSmall(_monitor.Home is { } home ? $"現在地: {home.FullName}" : "現在地: 未登録", new RectangleF(150, 0, LogicalWidth - 162, HeaderHeight), right);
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
        DrawSmall("行をクリックで地図　" + EewText.Credit, new RectangleF(12, footer, LogicalWidth - 24, FooterHeight), middle);
        if (_list.Count == 0)
            DrawSmall("まだ地震情報を受信していません", new RectangleF(12, HeaderHeight + BannerHeight * _banners.Count, LogicalWidth - 24, _list.RowHeight / scale), middle);

        void DrawSmall(string value, RectangleF bounds, StringFormat format)
        {
            using var small = Palette.FittingFont(g, value, 11.5f, FontStyle.Regular, bounds.Width);
            g.DrawString(value, small, sub, bounds, format);
        }
    }
}
