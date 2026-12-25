using System.Drawing.Text;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>画面右下に出す警報・地震情報。操作中のウィンドウからフォーカスを奪わない。</summary>
internal sealed class AlertPopup : Form
{
    private const int MapTop = 202, MapHeight = 236, FooterHeight = 30;
    private static readonly Size LogicalSize = new(440, MapTop + MapHeight + FooterHeight);
    private static readonly TimeSpan QuakeDisplayTime = TimeSpan.FromSeconds(40);

    private readonly QuakeMonitor _monitor;
    private readonly TimeProvider _time;
    private readonly MapView _map;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 200 };
    private EewStatus? _eew;
    private QuakeRecord? _quake;
    /// <summary>津波などのお知らせ。緊急地震速報や地震情報を出している間は後ろで待ち、終わったら再び出す。</summary>
    private PopupNotice? _notice;
    private long _shownAt, _noticeSince;
    /// <summary>一覧から選んで開いた表示。自動では閉じず、一覧の隣に出す。</summary>
    private Rectangle? _detailBeside;
    private float _scale = 1;
    /// <summary>利用者が閉じた緊急地震速報。予想震度が上がらない限り、続報で開き直さない。</summary>
    private (string EventId, int Scale)? _dismissed;

    private readonly Func<Rectangle?> _stripBounds;

    /// <param name="stripBounds">タスクバー上の帯の位置。帯を隠さないようその上に出す。</param>
    public AlertPopup(QuakeMonitor monitor, TimeProvider time, Func<Rectangle?> stripBounds)
    {
        (_monitor, _time, _stripBounds) = (monitor, time, stripBounds);
        _map = new MapView(monitor.Catalog);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        DoubleBuffered = true;
        BackColor = Palette.Surface;
        Text = Program.AppName;
        Cursor = Cursors.Hand;
        _timer.Tick += (_, _) => OnTick();
        Click += (_, _) => OnUserDismiss();
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOPMOST;
            return p;
        }
    }

    /// <summary>
    /// 最初の警報の表示が描画の準備で遅れないよう、起動時に見えないところで一度描いておく。
    /// </summary>
    public void Prepare()
    {
        if (_monitor.Home is not { } home || Visible) return;
        _ = Handle;
        using var bitmap = new Bitmap(LogicalSize.Width, LogicalSize.Height);
        using var g = Graphics.FromImage(bitmap);
        var now = DateTimeOffset.UtcNow;
        var area = new EewArea(home.Pref, home.Area, 45, 50, EewArrival.Expected, now.AddSeconds(20));
        var report = new EewReport("", now, "", 1, now, false, false, now.AddSeconds(-10),
            new Hypocenter(" ", home.Lat, home.Lon, 10, 5), [area]);
        DrawEew(g, new EewStatus(report, area, IsDrill: true, _time.GetTimestamp()));
    }

    /// <param name="isFirst">初めての通知か、予報から警報に変わったとき。閉じられていても必ず出す。</param>
    public void ShowEew(EewStatus status, bool isFirst)
    {
        var eventId = status.Report.EventId;
        // 津波の発表中は、現在地がこれから揺れるときだけ割り込む。取り消しのお知らせなどで津波警報を隠さない
        if (_notice is { IsUrgent: true } && !status.IsUrgent(_time))
        {
            if (_eew?.Report.EventId == eventId) CloseQuake();
            return;
        }
        // 別の地震の、より優先すべき速報を表示している間は割り込ませない
        if (_eew is { } shown && shown.Report.EventId != eventId && _monitor.IsEewActive(shown.Report.EventId) &&
            _monitor.ActiveEew?.Report.EventId != eventId) return;
        if (!isFirst && !status.Report.IsCancelled && _dismissed is { } d && d.EventId == eventId && status.PeakScale <= d.Scale) return;
        _dismissed = null;
        if (_eew?.Report.EventId != eventId) _quake = null;
        _eew = status;
        _detailBeside = null;
        Present();
    }

    private void OnUserDismiss()
    {
        if (_eew is { } eew) _dismissed = (eew.Report.EventId, eew.PeakScale);
        else if (_quake is null) _notice = null;
        CloseQuake();
    }

    /// <summary>津波などのお知らせを出す。緊急地震速報の表示中は、終わるのを待ってから出す。</summary>
    /// <param name="list">一覧から選んで開いたときの、一覧の位置。</param>
    public void ShowNotice(PopupNotice notice, Rectangle? list = null)
    {
        (_notice, _noticeSince) = (notice, _time.GetTimestamp());
        if (notice.IsUrgent && _eew?.IsUrgent(_time) == false) _eew = null;
        // 新しく届いたお知らせを、先に出ていた地震情報より優先する
        if (_eew is null) (_quake, _detailBeside) = (null, list);
        Present();
    }

    /// <summary>表示中のお知らせと同じ種類の続報なら、内容を差し替える。</summary>
    public void UpdateNotice(PopupNotice notice)
    {
        if (_notice?.Key == notice.Key) _notice = notice;
    }

    /// <summary>一覧で選んだ地震を、一覧の左隣に表示する。警報の表示中は警報を優先する。</summary>
    public void ShowDetail(QuakeRecord record, Rectangle list)
    {
        if (_eew is { Report.IsCancelled: false }) return;
        _eew = null;
        _quake = record;
        _detailBeside = list;
        Present();
    }

    public void CloseDetail()
    {
        if (_detailBeside is null) return;
        if (_quake is null) _notice = null;
        CloseQuake();
    }

    /// <summary>訓練が終わったら、訓練の表示も一緒に片付ける。</summary>
    public void CloseDrill()
    {
        if (_notice is { IsDrill: true }) _notice = null;
        if (_eew is { IsDrill: true } || _quake is { IsDrill: true } || (Visible && _eew is null && _quake is null)) CloseQuake();
    }

    public void ShowQuake(QuakeRecord record)
    {
        _quake = record;
        _detailBeside = null;
        // 緊急地震速報が有効な間はそちらを優先し、終わってから地震情報に切り替える
        if (_eew is { } eew && (eew.Report.IsCancelled || !_monitor.IsEewActive(eew.Report.EventId))) _eew = null;
        Present();
    }

    /// <summary>表示中の地震に続報が入ったときに描き直す。</summary>
    public void RefreshContent()
    {
        if (Visible) Invalidate();
    }

    /// <summary>緊急地震速報と地震情報を閉じる。後ろで待っているお知らせがあれば、それを出す。</summary>
    private void CloseQuake()
    {
        (_eew, _quake, _detailBeside) = (null, null, null);
        if (_notice is not null)
        {
            Present();
            return;
        }
        _timer.Stop();
        Hide();
    }

    private void Present()
    {
        _shownAt = _time.GetTimestamp();
        // 主モニターの右下に置く。Show 前に位置を決めて、別の場所に一瞬出るのを防ぐ
        var area = Screen.PrimaryScreen!.WorkingArea;
        // 小さい画面でも全体が収まるように縮める
        _scale = Math.Min(DeviceDpi / 96f, area.Height * 0.94f / LogicalSize.Height);
        var size = new Size((int)(LogicalSize.Width * _scale), (int)(LogicalSize.Height * _scale));
        var margin = (int)(12 * _scale);
        var bottom = _stripBounds() is { } strip && strip.IntersectsWith(area) ? Math.Min(area.Bottom, strip.Top) : area.Bottom;
        var x = area.Right - size.Width - margin;
        if (_detailBeside is { } list)
        {
            var left = list.Left - size.Width - margin;
            x = left >= area.Left ? left : Math.Min(list.Right + margin, x);
        }
        Bounds = new Rectangle(x, Math.Max(area.Top, bottom - size.Height - margin), size.Width, size.Height);
        if (!Visible) Show();
        NativeMethods.SetWindowPos(Handle, NativeMethods.HWND_TOPMOST, 0, 0, 0, 0,
            NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);
        _timer.Start();
        Invalidate();
    }

    private void OnTick()
    {
        if (_eew is { } eew)
        {
            if (_monitor.IsEewActive(eew.Report.EventId) && (_notice is not { IsUrgent: true } || eew.IsUrgent(_time)))
            {
                Invalidate();
                return;
            }
            _eew = null;
            if (_quake is null) CloseQuake();
            else Present();
        }
        else if (_quake is not null)
        {
            if (_detailBeside is null && _time.GetElapsedTime(_shownAt) > QuakeDisplayTime) CloseQuake();
        }
        else if (_notice is { } notice && _time.GetElapsedTime(_noticeSince) > notice.DisplayTime)
        {
            _notice = null;
            CloseQuake();
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.ScaleTransform(_scale, _scale);
        if (_eew is { } eew) DrawEew(g, eew);
        else if (_quake is { } quake) DrawQuake(g, quake);
        else if (_notice is { } notice) DrawNotice(g, notice);
    }

    private void DrawNotice(Graphics g, PopupNotice notice)
    {
        DrawHeader(g, notice.Back, Color.White, notice.Title, notice.Note);
        if (notice.Map is null)
        {
            // 文章が中心のお知らせ
            var y = 56;
            if (notice.Headline.Length > 0)
            {
                DrawText(g, notice.Headline, 20, FontStyle.Bold, Palette.Warning, 20, y, 400, 30);
                y += 34;
            }
            DrawText(g, notice.Advice, 15, FontStyle.Bold, Palette.Text, 20, y, 400, 46, wrap: true);
            y += 52;
            DrawText(g, notice.Body, 12.5f, FontStyle.Regular, Palette.SubText, 20, y, 400, MapTop + MapHeight - y - 6, wrap: true);
        }
        else
        {
            var left = 20;
            if (notice.Badge is { } badge)
            {
                Palette.DrawBadge(g, new RectangleF(20, 60, 86, 72), badge);
                left = 122;
            }
            var width = 428 - left;
            DrawText(g, notice.Caption, 13, FontStyle.Regular, Palette.SubText, left, 56, width, 20);
            DrawText(g, notice.Headline, 19, FontStyle.Bold, Palette.Text, left, 76, width, 30);
            DrawText(g, notice.Emphasis, 17, FontStyle.Bold, Palette.Warning, left, 106, width, 28);
            DrawText(g, notice.Advice, 14, FontStyle.Bold, Palette.Text, 20, 144, 408, 24);
            DrawText(g, notice.Detail, 12.5f, FontStyle.Regular, Palette.SubText, 20, 172, 408, 22);
            DrawMap(g, notice.Map);
        }
        DrawFooter(g, notice.IsDrill);
    }

    private void DrawEew(Graphics g, EewStatus eew)
    {
        var report = eew.Report;
        var drill = eew.IsDrill ? "【訓練】" : "";
        if (report.IsCancelled)
        {
            DrawHeader(g, Color.FromArgb(0x4A, 0x4F, 0x57), Color.White, $"{drill}緊急地震速報の取り消し", "");
            DrawText(g, "先ほどの緊急地震速報は取り消されました", 16, FontStyle.Bold, Palette.Text, 20, 76, 400, 30);
            DrawMap(g, new MapScene(new Dictionary<AreaShape, int>(), report.Hypocenter.Location, _monitor.Home));
            DrawFooter(g, eew.IsDrill);
            return;
        }

        DrawHeader(g, EewText.HeaderColor(eew), Color.White, EewText.Title(eew), report.SerialText);
        var hypocenter = report.Hypocenter;
        var source = report.IsAssumed || hypocenter.Name.Length == 0
            ? $"震源 {report.SourceText}"
            : $"震源 {hypocenter.Name}　{hypocenter.MagnitudeText}　{hypocenter.DepthText}{DistanceText(hypocenter)}";
        var arrival = eew.ArrivalAt(_monitor.Home, _time);

        Palette.DrawBadge(g, new RectangleF(20, 60, 86, 72), eew.PeakScale);
        if (eew.Local is { } local)
        {
            DrawText(g, $"{_monitor.Home?.Name}（{local.Name}）", 13, FontStyle.Regular, Palette.SubText, 122, 56, 306, 20);
            DrawText(g, $"予想震度 {local.ScaleText}", 20, FontStyle.Bold, Palette.Text, 122, 76, 306, 30);
            DrawText(g, EewText.Sentence(arrival), 18, FontStyle.Bold, Palette.Warning, 122, 106, 306, 28);
            DrawText(g, "頭を守り、丈夫な机の下など安全な場所へ", 14, FontStyle.Bold, Palette.Text, 20, 144, 400, 24);
        }
        else
        {
            var prefs = string.Join("・", report.Areas.Select(a => _monitor.Catalog.FindArea(a.Name)?.Pref ?? a.Pref).Where(p => p.Length > 0).Distinct());
            DrawText(g, "予想される最大震度", 13, FontStyle.Regular, Palette.SubText, 122, 56, 306, 20);
            DrawText(g, $"震度{Intensity.Label(eew.MaxScale)}" + (prefs.Length > 0 ? $"（{prefs}）" : ""), 18, FontStyle.Bold, Palette.Text, 122, 76, 306, 30);
            DrawText(g, EewText.Sentence(arrival), 16, FontStyle.Bold, Palette.Warning, 122, 106, 306, 28);
            DrawText(g, EewText.NoLocalForecast(report), 14, FontStyle.Regular, Palette.Text, 20, 144, 400, 24);
        }
        DrawText(g, source, 13.5f, FontStyle.Regular, Palette.Text, 20, 172, 408, 22);
        DrawMap(g, new MapScene(eew.AreaIntensities(_monitor.Catalog), hypocenter.Location, _monitor.Home,
            WaveModel.Create(report, eew.Local, _monitor.Home), eew.TimeSinceOrigin(_time), EewText.HomeNote(arrival)));
        DrawFooter(g, eew.IsDrill);
    }

    private string DistanceText(Hypocenter hypocenter) =>
        hypocenter.Location is { } source && _monitor.Home is { } home
            ? $"　現在地から約{Geo.DistanceKm(source, home.Location):0}km"
            : "";

    private void DrawMap(Graphics g, MapScene scene)
    {
        var top = (int)(MapTop * _scale);
        _map.Draw(g, new Rectangle(0, top, ClientSize.Width, (int)((MapTop + MapHeight) * _scale) - top), _scale, scene);
    }

    private void DrawQuake(Graphics g, QuakeRecord quake)
    {
        var local = quake.LocalIntensityAt(_monitor.Home, _monitor.Catalog);
        var (back, fore) = Palette.ForScale(local?.Scale ?? quake.MaxScale);
        DrawHeader(g, back, fore, (quake.IsDrill ? "【訓練】" : "") + "地震情報", $"{quake.OccurredAt:M/d HH:mm} ごろ発生");

        Palette.DrawBadge(g, new RectangleF(20, 60, 86, 72), local?.Scale ?? Intensity.Unknown);
        DrawText(g, "登録した現在地の震度", 13, FontStyle.Regular, Palette.SubText, 122, 60, 306, 20);
        DrawText(g, quake.LocalText(_monitor.Home, _monitor.Catalog), 19, FontStyle.Bold, Palette.Text, 122, 82, 306, 50, wrap: true);

        DrawText(g, quake.Hypocenter.Name.Length == 0
                ? "震源 調査中"
                : $"震源 {quake.PlaceText}　{quake.Hypocenter.MagnitudeText}　{quake.Hypocenter.DepthText}{DistanceText(quake.Hypocenter)}",
            13.5f, FontStyle.Regular, Palette.Text, 20, 144, 408, 22);
        DrawText(g, quake.MaxScaleText, 13.5f, FontStyle.Regular, Palette.Text, 20, 170, 130, 22);
        DrawText(g, quake.TsunamiText, 13.5f, quake.HasTsunamiWarning ? FontStyle.Bold : FontStyle.Regular,
            quake.HasTsunamiWarning ? Palette.Warning : Palette.Text, 150, 170, 278, 22);
        DrawMap(g, new MapScene(quake.AreaIntensities(_monitor.Catalog), quake.Hypocenter.Location, _monitor.Home));
        DrawFooter(g, quake.IsDrill);
    }

    private static void DrawHeader(Graphics g, Color back, Color fore, string title, string note)
    {
        using var brush = new SolidBrush(back);
        g.FillRectangle(brush, 0, 0, LogicalSize.Width, 44);
        DrawText(g, title, 18, FontStyle.Bold, fore, 16, 8, 296, 28);
        DrawText(g, note, 13, FontStyle.Regular, fore, 270, 11, 154, 22, StringAlignment.Far);
    }

    private static void DrawFooter(Graphics g, bool isDrill)
    {
        using var brush = new SolidBrush(Palette.SurfaceAlt);
        g.FillRectangle(brush, 0, MapTop + MapHeight, LogicalSize.Width, FooterHeight);
        DrawText(g, isDrill ? "訓練です。実際の地震ではありません。" : EewText.Credit, 11.5f, FontStyle.Regular, Palette.SubText, 16, MapTop + MapHeight + 4, 304, 22);
        DrawText(g, "クリックで閉じる", 11.5f, FontStyle.Regular, Palette.SubText, 324, MapTop + MapHeight + 4, 104, 22, StringAlignment.Far);
    }

    private static void DrawText(Graphics g, string text, float size, FontStyle style, Color color,
        float x, float y, float width, float height, StringAlignment alignment = StringAlignment.Near, bool wrap = false)
    {
        using var font = Palette.Font(size, style);
        using var brush = new SolidBrush(color);
        using var format = new StringFormat(wrap ? StringFormatFlags.LineLimit : StringFormatFlags.NoWrap)
        {
            Alignment = alignment,
            LineAlignment = wrap ? StringAlignment.Near : StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
        };
        g.DrawString(text, font, brush, new RectangleF(x, y, width, height), format);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _map.Dispose();
        }
        base.Dispose(disposing);
    }
}
