using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <param name="Alert">緊急地震速報の表示中は背景を塗る色。通常は null。</param>
/// <param name="Side">地図の隣に大きく出す値と、その説明 (例: 揺れの到達 / あと12秒)。</param>
internal sealed record StripContent(int BadgeScale, string Line1, string Line2, Color? Alert = null, bool IsWarning = false,
    (string Caption, string Value)? Side = null, MapScene? Map = null, StripBadge? Badge = null);

/// <summary>震度の代わりに出す、短い言葉のバッジ。</summary>
internal sealed record StripBadge(string Text, Color Back, Color Fore);

/// <summary>
/// タスクバーに表示する帯。タスクバーの子ウィンドウとして組み込むと、スタートメニューやクイック設定を
/// 開いている間も表示され続ける (その間タスクバーは通常のウィンドウより上の層に移されるため、
/// 上に重ねただけのウィンドウは裏に回ってしまう)。
/// 組み込みは Windows の公式な機能ではないので、実際に画面に映っているかを確かめ、だめなら重ねる方式に切り替える。
/// </summary>
internal sealed class TaskbarStrip : NativeWindow, IDisposable
{
    private enum Mode { Embedded, Overlay }

    /// <summary>各欄の幅 (96dpi 換算)。高さは常にタスクバーに合わせる。</summary>
    private sealed record StripLayout(StripSize Size, int TextWidth, int SideWidth, int MapWidth)
    {
        public int Width => TextWidth + SideWidth + MapWidth;
    }

    /// <summary>大きい順。地図は、横に広げても周りの海や陸が増えるだけなので、震源の周辺が入る幅にとどめる。</summary>
    private static readonly StripLayout[] Layouts =
    [
        new(StripSize.Large, 296, 120, 166),
        new(StripSize.Standard, 290, 120, 104),
        new(StripSize.Small, 300, 0, 0),
    ];
    private const int ChecksBeforeHiding = 3;

    /// <summary>組み込んだ帯が映っているかを確かめる回数。1回でも確認できれば成功とする。</summary>
    private const int VerifyAttempts = 6;
    /// <summary>確認できない状態がこの回数 (約30秒) 続いたら、組み込みをやめる。</summary>
    private const int VerifyUnknownLimit = 60;

    private readonly MapView _map;
    private readonly SynchronizationContext _ui;
    /// <summary>ホイールが止まってから、倍率を保存するまでの時間を計る。</summary>
    private readonly System.Windows.Forms.Timer _zoomTimer = new() { Interval = 700 };
    private readonly System.Windows.Forms.Timer _zoomAnimation = new() { Interval = 10 };
    /// <summary>ホイールで決めた倍率。地図の倍率は、ここに向かって滑らかに変える。</summary>
    private double _zoomTarget = 1;
    private long _zoomFrameAt;
    private readonly System.Windows.Forms.Timer _placementTimer = new() { Interval = 500 };
    private readonly NativeMethods.WinEventProc _foregroundChanged;
    private readonly nint _hook;

    private Mode _mode = Mode.Embedded;
    /// <summary>組み込みを試してだめだった。同じタスクバーではもう試さない。</summary>
    private bool _embedFailed;
    private bool _isVerified;
    private int _verifyFailures, _verifyUnknowns;
    private long _renderedAt;
    /// <summary>不透明に描いた点とその色。画面に映っているかを確かめるために使う。</summary>
    private readonly List<(Point Position, Color Color)> _samples = [];

    private nint _taskbar;
    private bool _isVisible;
    private StripHost _host;
    private StripSize _size;
    private StripLayout _layout = Layouts[^1];
    private StripContent _content = new(-1, Program.AppName, "接続中…");
    private StripPlacement _placement = new(StripPosition.Auto);
    /// <summary>ドラッグ中の、帯の左端からつかんだ位置までの距離。</summary>
    private int? _grabX;
    private int _pressedX;
    private bool _dragging;
    private Rectangle _bar;
    private nint _currentTaskbar;
    private bool _disposed;
    private float _scale = 1;
    private int _missedChecks;
    private bool _hovered;
    private bool _isLight;
    /// <summary>帯の位置 (画面の座標)。</summary>
    private Rectangle _placed;

    public TaskbarStrip(AreaCatalog catalog, SynchronizationContext ui)
    {
        (_map, _ui) = (new MapView(catalog, compact: true), ui);
        _placementTimer.Tick += (_, _) => UpdatePlacement();
        // ホイールを回している間は保存せず、止まってから1回だけ知らせる
        _zoomTimer.Tick += (_, _) =>
        {
            _zoomTimer.Stop();
            ZoomChanged?.Invoke(_zoomTarget);
        };
        _zoomAnimation.Tick += (_, _) => OnZoomFrame();
        // タスクバーをクリックすると、重ねた帯の上に来ることがあるため、前面のウィンドウが変わるたびに並べ直す
        // (OS からのコールバック内で例外を出すとアプリが落ちるので、処理はメッセージループに回す)
        _foregroundChanged = (_, _, _, _, _, _, _) => _ui.Post(_ => UpdatePlacement(), null);
        _hook = NativeMethods.SetWinEventHook(NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_FOREGROUND,
            0, _foregroundChanged, 0, 0, 0);
    }

    /// <summary>帯が表示されていればその位置。一覧を帯の真上に開くために使う。</summary>
    public Rectangle? PlacedBounds => _isVisible ? _placed : null;

    /// <summary>右クリックメニューの持ち主にできる独立したウィンドウ。組み込んでいる間は 0。</summary>
    public nint MenuOwner => _mode == Mode.Overlay && _isVisible ? Handle : 0;

    /// <summary>メニュー表示中など、帯を最前面に出し直すのを止める。</summary>
    public bool KeepOrder { get; set; }

    /// <summary>ドラッグで位置が決まったとき。</summary>
    public event Action<StripPlacement>? Moved;

    public event Action<MouseButtons>? Clicked;

    public event Action<double>? ZoomChanged;

    /// <summary>地図と到達時間を表示しているか。画面が狭いときは設定より小さい表示になる。</summary>
    public bool HasMap => _layout.MapWidth > 0;

    public void Configure(StripPlacement placement, StripSize size, double zoom, StripHost host)
    {
        (_placement, _size) = (placement, size);
        _map.Zoom = _zoomTarget = Math.Clamp(zoom, MapView.MinZoom, MapView.MaxZoom);
        _zoomAnimation.Stop();
        if (host != _host)
        {
            _host = host;
            _embedFailed = false;
            Switch(host == StripHost.Auto ? Mode.Embedded : Mode.Overlay);
        }
        _placementTimer.Enabled = placement.Position != StripPosition.Hidden;
        UpdatePlacement();
    }

    public void SetContent(StripContent content)
    {
        if (content == _content) return;
        _content = content;
        if (_isVisible) Render();
    }

    /// <summary>最初の警報の表示が描画の準備で遅れないよう、見えないところで一度描いておく。</summary>
    public void Prepare(StripContent content)
    {
        var shown = _content;
        _content = content;
        using var bitmap = new Bitmap(Math.Max(1, _placed.Width), Math.Max(1, _placed.Height), PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap)) Draw(g, bitmap.Size);
        _content = shown;
    }

    private void UpdatePlacement()
    {
        if (_disposed || _dragging) return;
        if (_placement.Position == StripPosition.Hidden)
        {
            SetVisible(false);
            return;
        }
        if (FindPlacement() is not { } bounds)
        {
            // 画面の切り替わりなどで一瞬だけ条件に当てはまったときに、ちらつかせない
            if (++_missedChecks >= ChecksBeforeHiding) SetVisible(false);
            return;
        }
        _missedChecks = 0;
        if (!EnsureWindow()) return;

        var isLight = AppSettings.IsTaskbarLight;
        var changed = bounds != _placed || isLight != _isLight || !_isVisible;
        (_placed, _isLight) = (bounds, isLight);
        if (changed) Render();
        SetVisible(true);
        KeepOnTop();
        if (_mode == Mode.Embedded) VerifyEmbedded();
    }

    /// <summary>今のタスクバーに合ったウィンドウを用意する。エクスプローラーが再起動すると作り直しになる。</summary>
    private bool EnsureWindow()
    {
        if (Handle != 0 && _taskbar == _currentTaskbar) return true;
        if (Handle != 0) DestroyHandle();
        if (_taskbar != _currentTaskbar) (_taskbar, _embedFailed) = (_currentTaskbar, false);
        if (_host == StripHost.Auto && !_embedFailed) _mode = Mode.Embedded;
        (_isVerified, _verifyFailures, _verifyUnknowns) = (false, 0, 0);

        // どちらの方式でもタスクバーを親 (重ねる方式では所有者) にして、重なり順を Windows に任せる
        var parameters = new CreateParams { Caption = Program.AppName, Width = 1, Height = 1, Parent = _taskbar };
        if (_mode == Mode.Embedded)
        {
            parameters.Style = NativeMethods.WS_CHILD | NativeMethods.WS_CLIPSIBLINGS;
            parameters.ExStyle = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_NOPARENTNOTIFY;
        }
        else
        {
            parameters.Style = NativeMethods.WS_POPUP;
            parameters.ExStyle = NativeMethods.WS_EX_LAYERED | NativeMethods.WS_EX_TOOLWINDOW |
                                 NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST;
        }
        try
        {
            CreateHandle(parameters);
            return true;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            if (_mode == Mode.Embedded) AbandonEmbedding($"ウィンドウを作れませんでした: {e.Message}");
            return false;
        }
    }

    private void Switch(Mode mode)
    {
        if (Handle != 0) DestroyHandle();
        _mode = mode;
    }

    private void AbandonEmbedding(string reason)
    {
        ErrorLog.Write($"タスクバーへの組み込みをやめ、重ねる方式に切り替えました: {reason}");
        _embedFailed = true;
        Switch(Mode.Overlay);
    }

    protected override void OnHandleChange()
    {
        base.OnHandleChange();
        if (Handle == 0) (_isVisible, _hovered) = (false, false);
    }

    private void SetVisible(bool visible)
    {
        if (_isVisible == visible || Handle == 0) return;
        _isVisible = visible;
        NativeMethods.ShowWindow(Handle, visible ? NativeMethods.SW_SHOWNOACTIVATE : NativeMethods.SW_HIDE);
    }

    private void KeepOnTop()
    {
        if (KeepOrder) return;
        const uint flags = NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE;
        if (_mode == Mode.Embedded)
        {
            // タスクバーの他の部品 (アイコンの並びなど) より手前にする
            if (NativeMethods.GetWindow(Handle, NativeMethods.GW_HWNDPREV) != 0)
                NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOP, 0, 0, 0, 0, flags);
            return;
        }
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0, flags);
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOP, 0, 0, 0, 0, flags);
    }

    /// <summary>
    /// 組み込んだ帯が本当に映っているか、帯の範囲だけ画面の色を読み取って、描いた色と比べる。
    /// </summary>
    private void VerifyEmbedded()
    {
        if (_isVerified || System.Diagnostics.Stopwatch.GetElapsedTime(_renderedAt) < TimeSpan.FromMilliseconds(250)) return;
        switch (IsShownOnScreen())
        {
            case true:
                _isVerified = true;
                break;
            case false when ++_verifyFailures >= VerifyAttempts:
                AbandonEmbedding("画面に映っていませんでした");
                break;
            // 確認できないまま、映っていない帯を放置しない
            case null when ++_verifyUnknowns >= VerifyUnknownLimit:
                AbandonEmbedding("画面に映っているか確認できませんでした");
                break;
        }
    }

    /// <returns>別のウィンドウに隠れている、画面がロックされているなどで判断できなければ null。</returns>
    private bool? IsShownOnScreen()
    {
        if (_samples.Count == 0) return null;
        var probe = _samples[_samples.Count / 2].Position;
        if (!IsTaskbarOrStripAt(new Point(_placed.X + probe.X, _placed.Y + probe.Y))) return null;
        using var screen = NativeMethods.CaptureScreen(_placed);
        if (screen is null) return null;
        return _samples.Count(s => IsSimilar(screen.GetPixel(s.Position.X, s.Position.Y), s.Color)) >= _samples.Count * 0.6;
    }

    private static bool IsSimilar(Color a, Color b) => Math.Abs(a.R - b.R) + Math.Abs(a.G - b.G) + Math.Abs(a.B - b.B) < 90;

    private bool IsTaskbarOrStripAt(Point point)
    {
        var window = NativeMethods.WindowFromPoint(point);
        return window == Handle || NativeMethods.GetAncestor(window, NativeMethods.GA_ROOT) == _taskbar;
    }

    /// <summary>帯を置く位置。タスクバーがない・縦置きのときと、重ねる方式で隠すべきときは null。</summary>
    private Rectangle? FindPlacement()
    {
        var taskbar = NativeMethods.FindWindowEx(0, 0, "Shell_TrayWnd", null);
        if (taskbar == 0 || !NativeMethods.GetWindowRect(taskbar, out var rect)) return null;

        var bar = rect.ToRectangle();
        var screen = Screen.FromRectangle(bar).Bounds;
        if (bar.Width <= bar.Height) return null;
        // 組み込んだ帯は、タスクバーが自動的に隠れるときも全画面アプリの間も、タスクバーと一緒に動くので調べなくてよい
        if (_mode == Mode.Overlay && (Rectangle.Intersect(bar, screen).Height < bar.Height * 0.6 || IsFullScreenAppActive(taskbar, screen))) return null;

        (_currentTaskbar, _bar) = (taskbar, bar);
        var right = bar.Right;
        var tray = NativeMethods.FindWindowEx(taskbar, 0, "TrayNotifyWnd", null);
        if (tray != 0 && NativeMethods.GetWindowRect(tray, out var trayRect) && trayRect.Left > bar.Left + bar.Width / 4)
            right = trayRect.Left;

        var scale = _scale = Math.Max(96, NativeMethods.GetDpiForWindow(taskbar)) / 96f;
        _layout = Layouts.First(l => l.Size == StripSize.Small ||
            l.Size <= _size && l.Width * scale <= bar.Width * 0.7f);
        var width = (int)(_layout.Width * scale);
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
        // スタートメニューなど、画面全体を覆うだけの Windows 自身の画面と区別するため、Windows の判断も確かめる
        if (NativeMethods.SHQueryUserNotificationState(out var state) == 0 &&
            state is not (NativeMethods.QUNS_BUSY or NativeMethods.QUNS_RUNNING_D3D_FULL_SCREEN or NativeMethods.QUNS_PRESENTATION_MODE)) return false;
        var window = NativeMethods.GetForegroundWindow();
        if (window == 0 || window == taskbar || !NativeMethods.GetWindowRect(window, out var rect)) return false;
        if (!rect.ToRectangle().Contains(screen)) return false;
        // デスクトップやタスクビューなど、エクスプローラー自身の画面は全画面アプリではない
        NativeMethods.GetWindowThreadProcessId(window, out var process);
        NativeMethods.GetWindowThreadProcessId(taskbar, out var explorer);
        return process != explorer;
    }

    private void Render()
    {
        if (Handle == 0 || _placed.Width <= 0 || _placed.Height <= 0) return;
        using var bitmap = new Bitmap(_placed.Width, _placed.Height, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bitmap)) Draw(g, _placed.Size);

        var location = _placed.Location;
        if (_mode == Mode.Embedded) NativeMethods.ScreenToClient(_taskbar, ref location);
        NativeMethods.SetWindowPos(Handle, 0, location.X, location.Y, _placed.Width, _placed.Height,
            NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_NOZORDER);
        // 子ウィンドウの位置は親が基準なので、SetWindowPos に任せる
        if (!NativeMethods.SetLayeredBitmap(Handle, bitmap, _mode == Mode.Embedded ? null : _placed.Location) && _mode == Mode.Embedded)
        {
            AbandonEmbedding("半透明の表示を設定できませんでした");
            return;
        }
        if (_mode == Mode.Embedded && !_isVerified) TakeSamples(bitmap);
        _renderedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    }

    private void TakeSamples(Bitmap bitmap)
    {
        _samples.Clear();
        for (var y = bitmap.Height / 6; y < bitmap.Height; y += Math.Max(1, bitmap.Height / 4))
            for (var x = 4; x < bitmap.Width; x += Math.Max(1, bitmap.Width / 60))
                if (bitmap.GetPixel(x, y) is { A: 255 } color) _samples.Add((new Point(x, y), color));
    }

    private void Draw(Graphics g, Size size)
    {
        var scale = _scale;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

        var isDarkBack = _content.Alert is not null || !_isLight;
        var text = isDarkBack ? Palette.Text : Color.FromArgb(0x1A, 0x1A, 0x1A);
        var sub = _content.Alert is not null ? Color.White : isDarkBack ? Palette.SubText : Color.FromArgb(0x50, 0x50, 0x50);
        // アルファ0の部分はクリックが素通りするので、ごく薄く塗っておく
        var back = _content.Alert ?? Color.FromArgb(_hovered ? 28 : 1, isDarkBack ? Color.White : Color.Black);

        // 限られた高さを使い切るため、上下の余白は最小限にする
        var body = new RectangleF(0, scale, size.Width - 1, size.Height - 2 * scale);
        using (var path = Palette.RoundedRectangle(body, 5 * scale))
        using (var brush = new SolidBrush(back)) g.FillPath(brush, path);

        // 各部の大きさはタスクバーの高さから決めるので、「小さいタスクバー」でも重ならない
        var badgeHeight = body.Height * 0.84f;
        var badge = new RectangleF(5 * scale, (size.Height - badgeHeight) / 2, badgeHeight * 1.18f, badgeHeight);
        if (_content.Badge is { } word) Palette.DrawBadge(g, badge, word);
        else Palette.DrawBadge(g, badge, _content.BadgeScale);

        var right = size.Width - 2 * scale;
        if (HasMap)
        {
            var map = Rectangle.Round(new RectangleF(right - _layout.MapWidth * scale, body.Top, _layout.MapWidth * scale, body.Height));
            if (_content.Map is { } scene) DrawMap(g, map, scale, scene);
            right = map.Left - 5 * scale;
            if (_content.Side is { } side)
            {
                DrawSide(g, new RectangleF(right - _layout.SideWidth * scale, body.Top, _layout.SideWidth * scale, body.Height), side, text, sub);
                right -= (_layout.SideWidth + 4) * scale;
            }
        }

        var left = badge.Right + 6 * scale;
        var lineHeight = body.Height * 0.47f;
        var top = (size.Height - lineHeight * 2) / 2;
        using var font1 = Palette.FittingFont(g, _content.Line1, lineHeight * 0.7f, FontStyle.Bold, right - left);
        using var font2 = Palette.FittingFont(g, _content.Line2, lineHeight * 0.62f, FontStyle.Regular, right - left);
        using var brush1 = new SolidBrush(_content.IsWarning ? (isDarkBack ? Palette.Warning : Color.FromArgb(0xB0, 0x50, 0x00)) : text);
        using var brush2 = new SolidBrush(sub);
        using var format = new StringFormat(StringFormatFlags.NoWrap)
        {
            Trimming = StringTrimming.EllipsisCharacter,
            LineAlignment = StringAlignment.Center,
        };
        g.DrawString(_content.Line1, font1, brush1, new RectangleF(left, top, right - left, lineHeight), format);
        g.DrawString(_content.Line2, font2, brush2, new RectangleF(left, top + lineHeight, right - left, lineHeight), format);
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

    private static void DrawSide(Graphics g, RectangleF bounds, (string Caption, string Value) side, Color text, Color sub)
    {
        using var caption = Palette.Font(bounds.Height * 0.235f);
        using var value = Palette.FittingFont(g, side.Value, bounds.Height * 0.56f, FontStyle.Bold, bounds.Width);
        using var captionBrush = new SolidBrush(sub);
        using var valueBrush = new SolidBrush(text);
        using var format = new StringFormat(StringFormatFlags.NoWrap) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.DrawString(side.Caption, caption, captionBrush, new RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height * 0.32f), format);
        g.DrawString(side.Value, value, valueBrush, new RectangleF(bounds.X, bounds.Y + bounds.Height * 0.29f, bounds.Width, bounds.Height * 0.71f), format);
    }

    // ---- マウス操作 ----

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case NativeMethods.WM_MOUSEACTIVATE:
                // クリックしても、使っているウィンドウから操作を奪わない
                m.Result = NativeMethods.MA_NOACTIVATE;
                return;
            case NativeMethods.WM_SETCURSOR:
                Cursor.Current = _dragging ? Cursors.SizeWE : Cursors.Hand;
                m.Result = 1;
                return;
            case NativeMethods.WM_MOUSEMOVE:
                OnMouseMove();
                return;
            case NativeMethods.WM_MOUSELEAVE:
                SetHovered(false);
                return;
            case NativeMethods.WM_LBUTTONDOWN:
                NativeMethods.SetCapture(Handle);
                _pressedX = Cursor.Position.X;
                _grabX = _pressedX - _placed.X;
                return;
            case NativeMethods.WM_LBUTTONUP:
                // ドラッグし終えて指を離す操作は、クリックとして扱わない
                var isClick = _grabX is not null && !_dragging;
                EndDrag();
                NativeMethods.ReleaseCapture();
                if (isClick) Clicked?.Invoke(MouseButtons.Left);
                return;
            case NativeMethods.WM_RBUTTONUP:
                Clicked?.Invoke(MouseButtons.Right);
                return;
            case NativeMethods.WM_CAPTURECHANGED:
                EndDrag();
                return;
            case NativeMethods.WM_MOUSEWHEEL:
                OnMouseWheel((short)(m.WParam >> 16));
                return;
        }
        base.WndProc(ref m);
    }

    private void OnMouseWheel(int delta)
    {
        if (!HasMap || _dragging) return;
        _zoomTarget = Math.Clamp(_zoomTarget * Math.Pow(1.25, delta / 120.0), MapView.MinZoom, MapView.MaxZoom);
        _zoomTimer.Stop();
        _zoomTimer.Start();
        if (_zoomAnimation.Enabled) return;
        _zoomFrameAt = System.Diagnostics.Stopwatch.GetTimestamp();
        _zoomAnimation.Start();
    }

    /// <summary>
    /// 地図の倍率を目標に近づける。ホイールの1目盛りごとに描くと、速く回したときに描画が追いつかず、止めた後も動き続けてしまう。
    /// </summary>
    private void OnZoomFrame()
    {
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(_zoomFrameAt).TotalMilliseconds;
        _zoomFrameAt = System.Diagnostics.Stopwatch.GetTimestamp();
        var rest = Math.Log(_zoomTarget / _map.Zoom) * Math.Exp(-elapsed / 50);
        var isDone = Math.Abs(rest) < 0.005;
        _map.Zoom = isDone ? _zoomTarget : _zoomTarget / Math.Exp(rest);
        if (isDone) _zoomAnimation.Stop();
        if (_isVisible) Render();
    }

    private void SetHovered(bool hovered)
    {
        if (_hovered == hovered) return;
        _hovered = hovered;
        if (hovered) NativeMethods.TrackMouseLeave(Handle);
        if (_isVisible) Render();
    }

    private void OnMouseMove()
    {
        SetHovered(true);
        if (_grabX is not { } grab) return;
        var x = Cursor.Position.X;
        // 少し動いただけならクリックとして扱う
        if (!_dragging && Math.Abs(x - _pressedX) <= Math.Max(4, SystemInformation.DragSize.Width) * _scale) return;
        _dragging = true;
        Cursor.Current = Cursors.SizeWE;
        var moved = ClampToBar(x - grab, _placed.Width);
        if (moved == _placed.X) return;
        _placed.X = moved;
        Render();
    }

    private void EndDrag()
    {
        _grabX = null;
        if (!_dragging) return;
        _dragging = false;
        // 画面の大きさが変わっても見た目の位置が保たれるよう、近い方の端からの距離で覚える
        int fromLeft = _placed.Left - _bar.Left, fromRight = _bar.Right - _placed.Right;
        _placement = fromRight < fromLeft
            ? new StripPlacement(StripPosition.Custom, FromRight: true, Math.Round(fromRight / _scale, 2))
            : new StripPlacement(StripPosition.Custom, FromRight: false, Math.Round(fromLeft / _scale, 2));
        Moved?.Invoke(_placement);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _placementTimer.Dispose();
        _zoomTimer.Dispose();
        _zoomAnimation.Dispose();
        if (_hook != 0) NativeMethods.UnhookWinEvent(_hook);
        if (Handle != 0) DestroyHandle();
        _map.Dispose();
    }
}
