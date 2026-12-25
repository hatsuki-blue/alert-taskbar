using AlertTaskbar.Core;
using Microsoft.Win32;

namespace AlertTaskbar;

/// <summary>通知領域アイコン・帯・ポップアップ・受信処理をまとめる、アプリの本体。</summary>
internal sealed class TrayApp : ApplicationContext
{
    /// <summary>瞬間的な切断では警告を出さず、この時間を超えて切れたら知らせる。</summary>
    private static readonly TimeSpan DisconnectGrace = TimeSpan.FromSeconds(8);
    /// <summary>通知アイコンに震度を出しておく時間。</summary>
    private static readonly TimeSpan IconIntensityTime = TimeSpan.FromHours(1);

    private static readonly TimeSpan TsunamiStripTime = TimeSpan.FromHours(12);

    private readonly Uri _socketUri, _apiUri;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly QuakeMonitor _monitor;
    private readonly TaskbarStrip _strip = new(AreaCatalog.Default);
    private readonly AlertPopup _popup;
    private readonly QuakeListForm _list;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    private readonly System.Windows.Forms.Timer _drill = new() { Interval = 200 };
    private readonly SynchronizationContext _ui;

    private AppSettings _settings = AppSettings.Load();
    private CancellationTokenSource _feed = new();
    private long? _offlineSince;
    private SettingsForm? _settingsForm;
    private (string Text, int Scale, bool Offline)? _iconState;
    private int _soundedScale = Intensity.Unknown;

    public TrayApp(Uri socketUri, Uri apiUri)
    {
        (_socketUri, _apiUri) = (socketUri, apiUri);
        _ui = SynchronizationContext.Current ?? throw new InvalidOperationException("UIスレッドで作成してください");
        _monitor = new QuakeMonitor(AreaCatalog.Default, _time);
        _popup = new AlertPopup(_monitor, _time, () => _strip.PlacedBounds);
        _list = new QuakeListForm(_monitor);

        _tray = new NotifyIcon();
        _tray.MouseClick += (_, e) => OnClick(e.Button, Cursor.Position);
        _strip.MouseClick += (_, e) => OnClick(e.Button, new Point(Cursor.Position.X, _strip.PlacedBounds?.Top ?? Cursor.Position.Y));

        _strip.Moved += placement =>
        {
            UpdateSettings(_settings with { Placement = placement });
            _settingsForm?.SelectDraggedPosition();
        };
        _strip.ZoomChanged += zoom => UpdateSettings(_settings with { StripMapZoom = zoom });
        _list.QuakeSelected += quake => _popup.ShowDetail(quake, _list.Bounds);
        _list.VisibleChanged += (_, _) => { if (!_list.Visible) _popup.CloseDetail(); };

        _monitor.EewAlert += OnEewAlert;
        _monitor.QuakeAlert += OnQuakeAlert;
        _monitor.Changed += OnMonitorChanged;
        _clock.Tick += (_, _) => UpdateDisplay();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        KeepStartupPathCurrent();
        ApplySettings();
        _offlineSince = _time.GetTimestamp();
        StartFeed();
        _clock.Start();
        if (_monitor.Home is null) _ui.Post(_ => ShowSettings(), null);
        else _ui.Post(_ => _popup.Prepare(), null);
    }

    /// <summary>自動起動を設定したあとに exe を移動しても、次回から新しい場所で起動するようにする。</summary>
    private static void KeepStartupPathCurrent()
    {
        try
        {
            if (AppSettings.RunAtStartup) AppSettings.RunAtStartup = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            ErrorLog.Write(e);
        }
    }

    private void ApplySettings()
    {
        var home = _monitor.Catalog.Find(_settings.Pref, _settings.Municipality);
        _monitor.Home = home is not null && _settings.Point is { } point ? home with { Lat = point.Lat, Lon = point.Lon } : home;
        _monitor.NotifyScale = _settings.NotifyScale;
        _monitor.NotifyAllEew = _settings.NotifyAllEew;
        _strip.Configure(_settings.Placement, _settings.StripSize, _settings.StripMapZoom);
        OnMonitorChanged();
    }

    // ---- 受信 ----

    private void StartFeed()
    {
        _feed.Cancel();
        var source = _feed = new CancellationTokenSource();
        var client = new P2pQuakeClient(_socketUri, _apiUri);
        client.MessageReceived += message => _ui.Post(_ => _monitor.HandleLive(message), null);
        client.HistoryReceived += (messages, now) => _ui.Post(_ => _monitor.HandleHistory(messages, now), null);
        client.StateChanged += state => _ui.Post(_ => { if (!source.IsCancellationRequested) OnFeedState(state); }, null);
        _ = Task.Run(async () =>
        {
            using (client)
            {
                try
                {
                    await client.RunAsync(source.Token);
                }
                catch (OperationCanceledException)
                {
                    // 終了・再接続のための停止
                }
            }
        });
    }

    private void OnFeedState(FeedState state)
    {
        if (state == FeedState.Connected) _offlineSince = null;
        else _offlineSince ??= _time.GetTimestamp();
        UpdateDisplay();
    }

    private bool IsOffline => _offlineSince is { } since && _time.GetElapsedTime(since) > DisconnectGrace;

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        // スリープ中に切れた接続の検出を待たず、復帰したらすぐつなぎ直す
        if (e.Mode == PowerModes.Resume) _ui.Post(_ => StartFeed(), null);
    }

    // ---- 通知 ----

    private void OnEewAlert(EewStatus eew, bool isFirst)
    {
        if (_settings.ShowEewPopup) _popup.ShowEew(eew);
        if (eew.Report.IsCancelled) return;
        // 初回と、予想震度が上がったときだけ鳴らす
        var scale = AlertPopup.PeakScale(eew);
        if (isFirst || scale > _soundedScale)
        {
            _soundedScale = scale;
            if (_settings.PlaySound) AlertSound.PlayEew();
        }
    }

    private void OnQuakeAlert(QuakeRecord quake, LocalIntensity local)
    {
        if (_settings.ShowQuakePopup) _popup.ShowQuake(quake);
        if (_settings.PlaySound) AlertSound.PlayQuake();
    }

    private void OnMonitorChanged()
    {
        if (_list.Visible) _list.Reload();
        _popup.RefreshContent();
        UpdateDisplay();
    }

    // ---- 表示 ----

    private void UpdateDisplay()
    {
        _strip.SetContent(ComposeStrip());
        UpdateTrayIcon();
        // 秒読みの間だけ細かく更新し、普段は負荷を抑える
        var interval = _monitor.ActiveEew is null ? 1000 : 200;
        if (_clock.Interval != interval) _clock.Interval = interval;
    }

    private StripContent ComposeStrip()
    {
        if (_monitor.ActiveEew is { } eew) return ComposeEew(eew);
        if (IsOffline)
            return new StripContent(Intensity.Unknown, "地震情報を受信できていません", "再接続しています…", IsWarning: true);
        if (_monitor.Home is not { } home)
            return new StripContent(Intensity.Unknown, "現在地を登録してください", "ここをクリックして設定", IsWarning: true);
        if (_monitor.Records is not [var latest, ..])
            return new StripContent(Intensity.Unknown, home.Name, _offlineSince is null ? "地震情報を待っています" : "接続中…", Map: HomeMap);

        var local = latest.LocalIntensityAt(home, _monitor.Catalog);
        var today = _time.GetUtcNow().ToOffset(latest.OccurredAt.Offset).Date;
        var when = latest.OccurredAt.ToString(latest.OccurredAt.Date == today ? "HH:mm" : "M/d HH:mm");
        // 津波の発表は時間が経つと解除されている可能性があるので、半日だけ帯に出す
        var tsunami = latest.HasTsunamiWarning && _time.GetUtcNow() - latest.OccurredAt < TsunamiStripTime;
        return new StripContent(local?.Scale ?? Intensity.Unknown,
            (latest.IsDrill ? "【訓練】" : "") + latest.LocalText(home, _monitor.Catalog),
            $"{when} {latest.PlaceText} {latest.Hypocenter.MagnitudeText} " +
            (tsunami ? latest.DomesticTsunami == "Watch" ? "津波注意報" : "津波警報など" : latest.IsForeign ? "海外" : "最大" + Intensity.Label(latest.MaxScale)),
            IsWarning: tsunami,
            Side: latest.Hypocenter.Location is { } source ? ("震源まで", $"{Geo.DistanceKm(source, home.Location):#,0}km") : null,
            Map: new MapScene(latest.AreaIntensities(_monitor.Catalog), latest.Hypocenter.Location, home));
    }

    /// <summary>表示する地震がないときの、現在地だけの地図。</summary>
    private MapScene HomeMap => new(NoAreas, null, _monitor.Home);
    private static readonly IReadOnlyDictionary<AreaShape, int> NoAreas = new Dictionary<AreaShape, int>();

    private StripContent ComposeEew(EewStatus eew)
    {
        var drill = eew.IsDrill ? "【訓練】" : "";
        var hypocenter = eew.Report.Hypocenter;
        var source = hypocenter.Name.Length > 0 ? $"{hypocenter.Name} {hypocenter.MagnitudeText}" : "震源調査中";
        if (eew.Report.IsCancelled)
            return new StripContent(Intensity.Unknown, $"{drill}緊急地震速報は取り消されました", source, Map: HomeMap);

        var map = new MapScene(eew.AreaIntensities(_monitor.Catalog), hypocenter.Location, _monitor.Home,
            WaveModel.Create(eew.Report, eew.Local, _monitor.Home), eew.TimeSinceOrigin(_time));
        if (eew.Local is not { } local)
            return new StripContent(eew.MaxScale, drill + (_strip.HasMap ? "緊急地震速報（警報）" : "緊急地震速報（現在地は対象外）"), source, IsWarning: true,
                Side: ("現在地は", "対象外"), Map: map);

        var arrival = eew.TimeToArrival(_time) switch
        {
            { TotalSeconds: > 0 } left => $"あと{Math.Ceiling(left.TotalSeconds)}秒",
            null when !local.HasArrived => "すぐ",
            _ => "到達",
        };
        // 幅が狭い表示には到達時間の欄がないので、2行目に入れる
        return new StripContent(local.PeakScale, $"{drill}緊急地震速報 震度{local.ScaleText}",
            _strip.HasMap ? source : $"{arrival} {source}", Palette.Eew, Side: ("揺れの到達", arrival), Map: map);
    }

    private void UpdateTrayIcon()
    {
        var scale = Intensity.Unknown;
        string status;
        if (IsOffline)
        {
            status = "地震情報を受信できていません（再接続中）";
        }
        else if (_monitor.ActiveEew is { Report.IsCancelled: false } eew)
        {
            scale = AlertPopup.PeakScale(eew);
            status = "緊急地震速報 発表中";
        }
        else if (_monitor.Records is [var latest, ..])
        {
            if (_time.GetUtcNow() - latest.OccurredAt < IconIntensityTime)
                scale = latest.LocalIntensityAt(_monitor.Home, _monitor.Catalog)?.Scale ?? Intensity.Unknown;
            status = $"{latest.OccurredAt:M/d HH:mm} {latest.PlaceText} {latest.MaxScaleText}\n{latest.LocalText(_monitor.Home, _monitor.Catalog)}";
        }
        else
        {
            status = Program.AppName;
        }

        var state = (status.Length > 127 ? status[..127] : status, scale, IsOffline);
        if (state == _iconState) return;
        _iconState = state;

        var size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var bounds = new RectangleF(0, 0, size.Width - 0.5f, size.Height - 0.5f);
            if (Intensity.IsKnown(scale) && !IsOffline) Palette.DrawBadge(g, bounds, scale);
            else DrawIdleIcon(g, bounds, IsOffline);
        }
        var previous = _tray.Icon;
        var handle = bitmap.GetHicon();
        _tray.Icon = (Icon)Icon.FromHandle(handle).Clone();
        NativeMethods.DestroyIcon(handle);
        previous?.Dispose();
        _tray.Text = state.Item1;
        _tray.Visible = true;
    }

    private static void DrawIdleIcon(Graphics g, RectangleF bounds, bool offline)
    {
        using var path = Palette.RoundedRectangle(bounds, bounds.Height * 0.18f);
        using var back = new SolidBrush(offline ? Palette.Warning : Color.FromArgb(0x1F, 0x5F, 0xA8));
        using var fore = new SolidBrush(offline ? Color.Black : Color.White);
        using var font = Palette.Font(bounds.Height * 0.72f, FontStyle.Bold);
        using var format = new StringFormat(StringFormat.GenericTypographic) { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.FillPath(back, path);
        g.DrawString(offline ? "!" : "震", font, fore, bounds, format);
    }

    // ---- 操作 ----

    private void OnClick(MouseButtons button, Point menuBottom)
    {
        if (button == MouseButtons.Left) OnPrimaryClick();
        else if (button == MouseButtons.Right) ShowMenu(menuBottom);
    }

    private void ShowMenu(Point bottom)
    {
        if (_strip.KeepOrder) return;
        _strip.KeepOrder = true;
        try
        {
            PopupMenu.Show(_strip.Handle, bottom,
            [
                new("最近の地震", ShowList),
                // 画面はメニューの処理が終わってから開く
                new("現在地と通知の設定…", () => _ui.Post(_ => ShowSettings(), null)),
                new("訓練表示（動作確認）", StartDrill),
                PopupMenu.Item.Separator,
                .. SettingsForm.SizeNames.Select(n => new PopupMenu.Item($"大きさ: {n.Name}", () => ChangeSize(n.Size), n.Size == _settings.StripSize)),
                PopupMenu.Item.Separator,
                new("終了", ExitThread),
            ]);
        }
        finally
        {
            _strip.KeepOrder = false;
        }
    }

    private void OnPrimaryClick()
    {
        if (_monitor.Home is null) ShowSettings();
        else if (_list.Visible) _list.Hide();
        else ShowList();
    }

    private void ShowList() => _list.ShowAbove(_strip.PlacedBounds ?? new Rectangle(Cursor.Position, Size.Empty));

    private void ShowSettings()
    {
        if (_settingsForm is not null)
        {
            _settingsForm.Activate();
            return;
        }
        // 設定中に警報が出ても操作できるよう、モーダルにはしない
        _settingsForm = new SettingsForm(_monitor.Catalog, _settings, AppSettings.RunAtStartup);
        _settingsForm.Saved += SaveSettings;
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    private void SaveSettings(AppSettings settings, bool runAtStartup)
    {
        // 設定画面を開いている間に帯が動かされたり拡大されたりしていたら、その状態を使う
        _settings = settings with
        {
            Placement = settings.StripPosition == StripPosition.Custom ? _settings.Placement : settings.Placement,
            StripMapZoom = _settings.StripMapZoom,
        };
        ApplySettings();
        try
        {
            _settings.Save();
            AppSettings.RunAtStartup = runAtStartup;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            MessageBox.Show($"設定を保存できませんでした。次回の起動時には元の設定に戻ります。\n{e.Message}",
                Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private void ChangeSize(StripSize size)
    {
        UpdateSettings(_settings with { StripSize = size });
        _settingsForm?.SelectSize(size);
        ApplySettings();
    }

    /// <summary>設定画面を使わない変更 (ドラッグなど) を保存する。</summary>
    private void UpdateSettings(AppSettings settings)
    {
        _settings = settings;
        try
        {
            _settings.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 次回の起動時に元に戻るだけなので、操作は妨げず記録にとどめる
            ErrorLog.Write(e);
        }
    }

    private void StartDrill()
    {
        if (_monitor.Home is not { } home)
        {
            ShowSettings();
            return;
        }
        // 本物の警報を訓練で上書きしない
        if (_drill.Enabled || _monitor.ActiveEew is not null) return;

        var steps = new Queue<(TimeSpan After, Func<FeedMessage> Create)>(DrillScenario.Create(home));
        var startedAt = _time.GetTimestamp();
        EventHandler? tick = null;
        tick = (_, _) =>
        {
            var elapsed = _time.GetElapsedTime(startedAt);
            while (steps.TryPeek(out var step) && step.After <= elapsed)
            {
                steps.Dequeue();
                if (_monitor.ActiveEew is not { IsDrill: false }) _monitor.HandleDrill(step.Create());
            }
            if (elapsed < DrillScenario.ClearAfter) return;
            _drill.Stop();
            _drill.Tick -= tick;
            _monitor.ClearDrill();
            _popup.CloseDrill();
        };
        _drill.Tick += tick;
        _drill.Start();
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _feed.Cancel();
        _clock.Stop();
        _drill.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        _settingsForm?.Dispose();
        _popup.Dispose();
        _list.Dispose();
        _strip.Dispose();
        base.ExitThreadCore();
    }
}
