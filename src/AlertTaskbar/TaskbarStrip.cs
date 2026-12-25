using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <param name="Alert">緊急地震速報の表示中は背景を塗る色。通常は null。</param>
/// <param name="Side">地図の隣に大きく出す値と、その説明 (例: 揺れの到達 / あと12秒)。</param>
internal sealed record StripContent(int BadgeScale, string Line1, string Line2, Color? Alert = null, bool IsWarning = false,
    (string Caption, string Value)? Side = null, MapScene? Map = null);

/// <summary>
/// タスクバーの上に重ねて表示する小さな帯。Windows 11 ではタスクバーへの埋め込みが
/// 公式に提供されていないため、最前面の透過ウィンドウをタスクバーの位置に合わせて置く。
/// </summary>
internal sealed class TaskbarStrip : Form
{
    /// <summary>96dpi 換算の幅。地図ありの幅は、文章・到達時間・地図の合計。</summary>
    private const int CompactWidth = 300, WideWidth = 560, SideWidth = 92, MapWidth = 156;
    private const int ChecksBeforeHiding = 3;

    private readonly MapView _map;
    private bool _showMap;
    private readonly System.Windows.Forms.Timer _placementTimer = new() { Interval = 500 };
    private readonly NativeMethods.WinEventProc _foregroundChanged;
    private readonly nint _hook;
    private StripContent _content = new(-1, Program.AppName, "接続中…");
    private StripPlacement _placement = new(StripPosition.Auto);
    /// <summary>ドラッグ中の、帯の左端からつかんだ位置までの距離。</summary>
    private int? _grabX;
    private int _pressedX;
    private bool _dragging;
    private Rectangle _bar;
    private int _missedChecks;
    private bool _hovered;
    private bool _isLight;
    private Rectangle _placed;

    public TaskbarStrip(AreaCatalog catalog)
    {
        _map = new MapView(catalog, compact: true);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        Cursor = Cursors.Hand;
        Text = Program.AppName;

        _placementTimer.Tick += (_, _) => UpdatePlacement();
        // タスクバーをクリックすると帯の上に来てしまうため、前面のウィンドウが変わるたびに並べ直す
        // (OS からのコールバック内で例外を出すとアプリが落ちるので、処理はメッセージループに回す)
        _foregroundChanged = (_, _, _, _, _, _, _) => { if (IsHandleCreated) BeginInvoke(UpdatePlacement); };
        _hook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
            0, _foregroundChanged, 0, 0, 0);
    }

    /// <summary>帯が表示されていればその位置。一覧を帯の真上に開くために使う。</summary>
    public Rectangle? PlacedBounds => Visible ? _placed : null;

    /// <summary>メニュー表示中など、帯を最前面に出し直すのを止める。</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool KeepOrder { get; set; }

    /// <summary>ドラッグで位置が決まったとき。</summary>
    public event Action<StripPlacement>? Moved;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOOLWINDOW |
                         NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST;
            return p;
        }
    }

    /// <summary>地図と到達時間を表示しているか。タスクバーが狭いときは設定に関係なく省く。</summary>
    public bool IsWide { get; private set; }

    public void Configure(StripPlacement placement, bool showMap)
    {
        (_placement, _showMap) = (placement, showMap);
        _placementTimer.Enabled = placement.Position != StripPosition.Hidden;
        UpdatePlacement();
    }

    public void SetContent(StripContent content)
    {
        if (content == _content) return;
        _content = content;
        if (Visible) Render();
    }

    private void UpdatePlacement()
    {
        if (IsDisposed || _dragging) return;
        if (_placement.Position == StripPosition.Hidden)
        {
            if (Visible) Hide();
            return;
        }
        if (FindPlacement() is not { } bounds)
        {
            // 画面の切り替わりなどで一瞬だけ条件に当てはまったときに、ちらつかせない
            if (++_missedChecks >= ChecksBeforeHiding && Visible) Hide();
            return;
        }
        _missedChecks = 0;

        var isLight = AppSettings.IsTaskbarLight;
        var changed = bounds != _placed || isLight != _isLight || !Visible;
        (_placed, _isLight) = (bounds, isLight);
        if (!Visible) Show();
        if (changed) Render();
        if (KeepOrder) return;
        // 同じ「最前面」扱いのタスクバーより上に来るよう、最前面グループの先頭へ移す
        const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags);
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOP, 0, 0, 0, 0, flags);
    }

    /// <summary>帯を置く位置。タスクバーが隠れている・縦置き・全画面アプリの使用中は null。</summary>
    private Rectangle? FindPlacement()
    {
        var taskbar = NativeMethods.FindWindowEx(0, 0, "Shell_TrayWnd", null);
        if (taskbar == 0 || !NativeMethods.GetWindowRect(taskbar, out var rect)) return null;

        var bar = rect.ToRectangle();
        var screen = Screen.FromRectangle(bar).Bounds;
        if (bar.Width <= bar.Height) return null;
        if (Rectangle.Intersect(bar, screen).Height < bar.Height * 0.6) return null;
        if (IsFullScreenAppActive(taskbar, screen)) return null;

        _bar = bar;
        var right = bar.Right;
        var tray = NativeMethods.FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        if (tray != 0 && NativeMethods.GetWindowRect(tray, out var trayRect) && trayRect.Left > bar.Left + bar.Width / 4)
            right = trayRect.Left;

        var scale = DeviceDpi / 96f;
        IsWide = _showMap && WideWidth * scale <= bar.Width * 0.7f;
        var width = (int)((IsWide ? WideWidth : CompactWidth) * scale);
        var margin = (int)(6 * scale);
        var x = _placement switch
        {
            { Position: StripPosition.Left } => bar.Left + margin,
            { Position: StripPosition.Custom, FromRight: true, Distance: var d } => bar.Right - width - (int)Math.Round(d * scale),
            { Position: StripPosition.Custom, Distance: var d } => bar.Left + (int)Math.Round(d * scale),
            _ => right - width - margin,
        };
        return new Rectangle(ClampToBar(x, width), bar.Top, width, bar.Height);
    }

    private int ClampToBar(int x, int width) => Math.Clamp(x, _bar.Left, Math.Max(_bar.Left, _bar.Right - width));

    private static bool IsFullScreenAppActive(nint taskbar, Rectangle screen)
    {
        var window = NativeMethods.GetForegroundWindow();
        if (window == 0 || window == taskbar || !NativeMethods.GetWindowRect(window, out var rect)) return false;
        if (!rect.ToRectangle().Contains(screen)) return false;
        // デスクトップやタスクビューなど、エクスプローラー自身の画面は全画面アプリではない
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        NativeMethods.GetWindowThreadProcessId(taskbar, out var explorer);
        if (process == explorer) return false;
        var name = new char[64];
        var length = NativeMethods.GetClassName(window, name, name.Length);
        // スタートメニューや検索も、画面全体を覆う透明なウィンドウを持つ
        return new string(name, 0, length) != "Windows.UI.Core.CoreWindow";
    }

    private void Render()
    {
        using var bitmap = new Bitmap(_placed.Width, _placed.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap)) Draw(g, _placed.Size);
        NativeMethods.SetLayeredBitmap(Handle, bitmap, _placed.Location);
    }

    private void Draw(Graphics g, Size size)
    {
        var scale = DeviceDpi / 96f;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        var isDarkBack = _content.Alert is not null || !_isLight;
        var text = isDarkBack ? Palette.Text : Color.FromArgb(0x1A, 0x1A, 0x1A);
        var sub = _content.Alert is not null ? Color.White : isDarkBack ? Palette.SubText : Color.FromArgb(0x50, 0x50, 0x50);
        // アルファ0の部分はクリックが素通りするので、ごく薄く塗っておく
        var back = _content.Alert ?? Color.FromArgb(_hovered ? 28 : 1, isDarkBack ? Color.White : Color.Black);

        var inset = Math.Min(3 * scale, size.Height * 0.05f);
        var body = new RectangleF(0, inset, size.Width - 1, size.Height - inset * 2);
        using (var path = Palette.RoundedRectangle(body, 5 * scale))
        using (var brush = new SolidBrush(back)) g.FillPath(brush, path);

        var badgeHeight = Math.Min(30 * scale, body.Height * 0.86f);
        var badge = new RectangleF(6 * scale, (size.Height - badgeHeight) / 2, badgeHeight * 1.2f, badgeHeight);
        Palette.DrawBadge(g, badge, _content.BadgeScale);

        var left = badge.Right + 7 * scale;
        var right = size.Width - 4 * scale;
        if (IsWide)
        {
            var map = Rectangle.Round(new RectangleF(right - MapWidth * scale, body.Top + 2 * scale, MapWidth * scale, body.Height - 4 * scale));
            if (_content.Map is { } scene) DrawMap(g, map, scale, scene);
            right = map.Left - 6 * scale;
            if (_content.Side is { } side)
            {
                DrawSide(g, new RectangleF(right - SideWidth * scale, 0, SideWidth * scale, size.Height), scale, side, text, sub);
                right -= (SideWidth + 4) * scale;
            }
        }
        var width = right - left;
        var lineHeight = Math.Min(17 * scale, body.Height / 2);
        var top = size.Height / 2f - lineHeight;
        // 「小さいタスクバー」でも2行が重ならないよう、行の高さに合わせて文字を縮める
        using var font1 = Palette.Font(lineHeight * 0.735f, FontStyle.Bold);
        using var font2 = Palette.Font(lineHeight * 0.68f);
        using var brush1 = new SolidBrush(_content.IsWarning ? (isDarkBack ? Palette.Warning : Color.FromArgb(0xB0, 0x50, 0x00)) : text);
        using var brush2 = new SolidBrush(sub);
        using var format = new StringFormat(StringFormatFlags.NoWrap)
        {
            Trimming = StringTrimming.EllipsisCharacter,
            LineAlignment = StringAlignment.Center,
        };
        g.DrawString(_content.Line1, font1, brush1, new RectangleF(left, top, width, lineHeight), format);
        g.DrawString(_content.Line2, font2, brush2, new RectangleF(left, top + lineHeight, width, lineHeight), format);
    }

    private void DrawMap(Graphics g, Rectangle bounds, float scale, MapScene scene)
    {
        using var clip = Palette.RoundedRectangle(bounds, 4 * scale);
        var state = g.Save();
        g.SetClip(clip);
        _map.Draw(g, bounds, scale, scene);
        g.Restore(state);
        using var frame = new Pen(Color.FromArgb(120, 0x9A, 0xA4, 0xB2), Math.Max(1, scale));
        g.DrawPath(frame, clip);
    }

    private static void DrawSide(Graphics g, RectangleF bounds, float scale, (string Caption, string Value) side, Color text, Color sub)
    {
        var height = Math.Min(40 * scale, bounds.Height * 0.86f);
        var top = bounds.Y + (bounds.Height - height) / 2;
        using var caption = Palette.Font(height * 0.27f);
        using var value = Palette.Font(height * 0.47f, FontStyle.Bold);
        using var captionBrush = new SolidBrush(sub);
        using var valueBrush = new SolidBrush(text);
        using var format = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(side.Caption, caption, captionBrush, new RectangleF(bounds.X, top, bounds.Width, height * 0.36f), format);
        g.DrawString(side.Value, value, valueBrush, new RectangleF(bounds.X, top + height * 0.36f, bounds.Width, height * 0.64f), format);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _hovered = true;
        Render();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _hovered = false;
        if (Visible) Render();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _pressedX = Cursor.Position.X;
        _grabX = _pressedX - _placed.X;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_grabX is not { } grab) return;
        var x = Cursor.Position.X;
        // 少し動いただけならクリックとして扱う
        if (!_dragging && Math.Abs(x - _pressedX) <= Math.Max(4, SystemInformation.DragSize.Width) * DeviceDpi / 96) return;
        if (!_dragging)
        {
            _dragging = true;
            Cursor = Cursors.SizeWE;
        }
        var moved = ClampToBar(x - grab, _placed.Width);
        if (moved == _placed.X) return;
        _placed.X = moved;
        Render();
    }

    /// <summary>ドラッグし終えたときの指を離す操作は、クリックとして扱わない。</summary>
    protected override void OnMouseClick(MouseEventArgs e)
    {
        if (!_dragging) base.OnMouseClick(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        EndDrag();
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) EndDrag();
    }

    private void EndDrag()
    {
        _grabX = null;
        if (!_dragging) return;
        _dragging = false;
        Cursor = Cursors.Hand;
        // 画面の大きさが変わっても見た目の位置が保たれるよう、近い方の端からの距離で覚える
        var scale = DeviceDpi / 96f;
        int fromLeft = _placed.Left - _bar.Left, fromRight = _bar.Right - _placed.Right;
        _placement = fromRight < fromLeft
            ? new StripPlacement(StripPosition.Custom, FromRight: true, Math.Round(fromRight / scale, 2))
            : new StripPlacement(StripPosition.Custom, FromRight: false, Math.Round(fromLeft / scale, 2));
        Moved?.Invoke(_placement);
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _placementTimer.Dispose();
            _map.Dispose();
            if (_hook != 0) NativeMethods.UnhookWinEvent(_hook);
        }
        base.Dispose(disposing);
    }
}
