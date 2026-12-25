using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>帯をクリックすると開く、最近の地震の一覧。</summary>
internal sealed class QuakeListForm : Form
{
    private const int LogicalWidth = 440, HeaderHeight = 44, FooterHeight = 28, RowHeight = 62, VisibleRows = 7;

    private readonly QuakeMonitor _monitor;
    private readonly ListBox _list;
    private bool _reloading;

    /// <summary>行が選ばれたとき。</summary>
    public event Action<QuakeRecord>? QuakeSelected;

    public QuakeListForm(QuakeMonitor monitor)
    {
        _monitor = monitor;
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
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Hide(); };
    }

    /// <param name="anchor">この矩形 (タスクバー上の帯) の真上に開く。</param>
    public void ShowAbove(Rectangle anchor)
    {
        var scale = DeviceDpi / 96f;
        int Scaled(int value) => (int)(value * scale);

        _list.ItemHeight = Math.Min(255, Scaled(RowHeight));
        _list.ClearSelected();
        Reload();
        var rows = Math.Clamp(_list.Items.Count, 1, VisibleRows);
        var size = new Size(Scaled(LogicalWidth), Scaled(HeaderHeight + FooterHeight) + _list.ItemHeight * rows);
        _list.Bounds = new Rectangle(0, Scaled(HeaderHeight), size.Width, _list.ItemHeight * rows);

        var area = Screen.FromRectangle(anchor).WorkingArea;
        var x = Math.Clamp(anchor.Right - size.Width, area.Left + 8, Math.Max(area.Left + 8, area.Right - size.Width - 8));
        // タスクバーを自動的に隠す設定では WorkingArea がタスクバーの下まで広がるため、帯の上端とも比べる
        var bottom = Math.Min(area.Bottom, anchor.Top);
        Bounds = new Rectangle(new Point(x, Math.Max(area.Top, bottom - size.Height - 8)), size);
        Show();
        Activate();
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
        var footer = ClientSize.Height / scale - FooterHeight;
        g.DrawString("行をクリックで地図　" + EewText.Credit, small, sub,
            new RectangleF(12, footer, LogicalWidth - 24, FooterHeight), middle);
        if (_list.Items.Count == 0)
            g.DrawString("まだ地震情報を受信していません", small, sub, new RectangleF(12, HeaderHeight, LogicalWidth - 24, RowHeight), middle);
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
