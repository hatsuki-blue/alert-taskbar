using System.Net.NetworkInformation;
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

    /// <summary>津波警報の電文より先に地震情報で「津波警報を発表」と伝えられたとき、それを帯に出しておく時間。</summary>
    private static readonly TimeSpan TsunamiHintTime = TimeSpan.FromMinutes(30);
    /// <summary>津波警報の発表中に別の地震が起きたとき、その地震を帯に出す時間。</summary>
    private static readonly TimeSpan NewQuakeTime = TimeSpan.FromMinutes(5);
    /// <summary>南海トラフ臨時情報などを帯に出す時間。その後は一覧にだけ出す。</summary>
    private static readonly TimeSpan SpecialStripTime = TimeSpan.FromHours(1);

    private readonly IReadOnlyList<Func<QuakeMonitor, FeedClient>> _feedFactories;
    private readonly TimeProvider _time = TimeProvider.System;
    private readonly QuakeMonitor _monitor;
    private readonly NoticeMonitor _notices;
    private readonly TaskbarStrip _strip;
    /// <summary>メニューの持ち主にする見えないウィンドウ。持ち主を前面にしておかないと、メニューの外を押しても閉じない。</summary>
    private readonly NativeWindow _menuOwner = new();
    private readonly AlertPopup _popup;
    private readonly QuakeListForm _list;
    private readonly NotifyIcon _tray;
    private readonly System.Windows.Forms.Timer _clock = new() { Interval = 1000 };
    /// <summary>訓練の進行。動いている間は訓練中。</summary>
    private readonly System.Windows.Forms.Timer _drill = new() { Interval = 200 };
    private Queue<(TimeSpan After, Func<FeedMessage> Create)> _drillSteps = new();
    private long _drillStartedAt;
    private TimeSpan _drillLength;
    private readonly SynchronizationContext _ui;

    private AppSettings _settings = AppSettings.Load();
    private CancellationTokenSource _feed = new();
    private readonly List<FeedClient> _clients = [];
    /// <summary>ネットワークの変化は続けて何度も知らされるので、落ち着くのを待ってからつなぎ直す。</summary>
    private readonly System.Windows.Forms.Timer _networkSettled = new() { Interval = 700 };
    /// <summary>つながっていない配信元と、切れた時点。</summary>
    private readonly Dictionary<FeedSource, long> _offlineSince = [];
    private readonly Uri _axisApiUri;
    /// <summary>AXIS のトークンが使えなかった理由。使えているか、まだ試していなければ null。</summary>
    private AxisTokenProblem? _axisProblem;
    /// <summary>AXIS から緊急地震速報が最後に届いた時刻。起動してからまだなければ null。</summary>
    private DateTime? _axisReceivedAt;
    private AxisForm? _axisForm;
    private SettingsForm? _settingsForm;
    private (string Text, int Scale, TsunamiGrade Tsunami, bool Offline)? _iconState;
    private bool _isRefreshQueued;
    /// <summary>緊急地震速報ごとの、最後に音を鳴らしたときの強さ。</summary>
    private readonly Dictionary<string, int> _sounded = [];
    /// <summary>緊急地震速報や津波の表示中に届いて、まだ見せていない臨時情報。</summary>
    private SpecialReport? _pendingSpecial;
    /// <summary>地震情報の主な経路 (P2P地震情報) が切れているか。</summary>
    private bool _isMainFeedDown;
    private long _feedsStartedAt, _lastTickAt;

    /// <param name="axisApiUri">AXIS の接続先。利用者がトークンを登録したときだけ使う。</param>
    public TrayApp(IReadOnlyList<Func<QuakeMonitor, FeedClient>> feedFactories, Uri axisApiUri)
    {
        (_feedFactories, _axisApiUri) = (feedFactories, axisApiUri);
        SynchronizationContext.SetSynchronizationContext(_ui = new WindowsFormsSynchronizationContext());
        _strip = new TaskbarStrip(AreaCatalog.Default, _ui);
        _monitor = new QuakeMonitor(AreaCatalog.Default, _time);
        _notices = new NoticeMonitor(CoastCatalog.Default, _time);
        _menuOwner.CreateHandle(new CreateParams());
        _popup = new AlertPopup(_monitor, _time, () => _strip.PlacedBounds, () => _list is { Visible: true } list ? list.Bounds : null);
        _list = new QuakeListForm(_monitor, CreateBanners);

        _tray = new NotifyIcon();
        _tray.MouseClick += (_, e) => OnClick(e.Button, Cursor.Position);
        // 2回目を押した時点で一覧は閉じているので、ダブルクリックでも開いたままになるようにする
        _tray.MouseDoubleClick += (_, e) => { if (e.Button == MouseButtons.Left) Open(); };
        _strip.Clicked += button => OnClick(button, new Point(Cursor.Position.X, _strip.PlacedBounds?.Top ?? Cursor.Position.Y));

        _strip.Moved += placement =>
        {
            UpdateSettings(_settings with { Placement = placement });
            _settingsForm?.SelectDraggedPosition();
        };
        _strip.ZoomChanged += zoom => UpdateSettings(_settings with { StripMapZoom = zoom });
        _list.QuakeSelected += quake => { if (!_popup.ShowDetail(quake)) _list.ClearSelection(); };
        _list.VisibleChanged += (_, _) =>
        {
            if (!_list.Visible) _popup.CloseDetail();
            // 警報などを出している間に一覧を開け閉めしたら、重ならない位置に移す
            if (_popup.Visible) _popup.Arrange();
        };
        _popup.DetailDismissed += _list.ClearSelection;

        _monitor.EewAlert += OnEewAlert;
        _monitor.QuakeAlert += OnQuakeAlert;
        _monitor.Changed += OnMonitorChanged;
        _notices.TsunamiAlert += OnTsunamiAlert;
        _notices.SpecialAlert += OnSpecialAlert;
        _notices.Changed += OnMonitorChanged;
        _clock.Tick += (_, _) =>
        {
            DetectResume();
            UpdateDisplay();
        };
        _drill.Tick += (_, _) => OnDrillTick();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        _networkSettled.Tick += (_, _) =>
        {
            _networkSettled.Stop();
            _clients.ForEach(c => c.Refresh());
        };

        KeepStartupPathCurrent();
        ApplySettings();
        StartFeeds();
        _lastTickAt = _time.GetTimestamp();
        _clock.Start();
        if (_monitor.Home is { } home) _ui.Post(_ => Prepare(home), null);
        else _ui.Post(_ => ShowSettings(), null);
    }

    /// <summary>最初の警報の表示が描画の準備で遅れないよう、起動時に見えないところで一度描いておく。</summary>
    private void Prepare(Municipality home)
    {
        var now = _time.GetUtcNow();
        var area = new EewArea(home.Pref, home.Area, 45, 50, EewArrival.Expected, now.AddSeconds(20)) { IsWarned = true };
        var eew = new EewStatus(new EewReport("", now, "", 1, now, false, false, now.AddSeconds(-10), new Hypocenter(" ", home.Lat, home.Lon, 10, 5), [area]),
            area, IsDrill: true, _time.GetTimestamp());
        var coast = _notices.Coasts.SeasideOf(home).FirstOrDefault() ?? _notices.Coasts.Coasts.First().Name;
        var warned = new TsunamiArea(coast, TsunamiGrade.Warning, "3m", now.AddMinutes(20), "");
        var tsunami = new TsunamiStatus(new TsunamiReport("", now, now, [warned]), warned, IsDrill: true);
        _strip.Prepare(NoticeText.Strip(tsunami, warned, home, _strip.HasMap, isStale: false));
        _strip.Prepare(ComposeEew(eew));
        _popup.Prepare(eew, NoticeText.Popup(tsunami, TsunamiChange.Raised, home));
    }

    /// <summary>自動起動を設定したあとに exe を移動しても、次回から新しい場所で起動するようにする。</summary>
    private static void KeepStartupPathCurrent()
    {
        try
        {
            if (!AppSettings.IsRunningFromTemporaryFolder && AppSettings.RunAtStartup) AppSettings.RunAtStartup = true;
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
        _monitor.NotifyForecast = _settings.NotifyForecast;
        _notices.NotifyAll = _settings.NotifyAllEew;
        _notices.Home = _monitor.Home;
        _strip.Configure(_settings.Placement, _settings.StripSize, _settings.StripMapZoom, _settings.StripHost);
        OnMonitorChanged();
    }

    // ---- 受信 ----

    /// <summary>すべての配信元につなぐ。どれかが止まっても、ほかで補う。</summary>
    private void StartFeeds()
    {
        _feedsStartedAt = _time.GetTimestamp();
        _feed.Cancel();
        var stop = _feed = new CancellationTokenSource();
        _clients.Clear();
        _clients.AddRange(_feedFactories.Select(create => create(_monitor)));
        _offlineSince.Remove(FeedSource.Axis);
        if (_settings.AxisToken is { Length: > 0 } token) _clients.Add(CreateAxis(token, stop.Token));
        foreach (var client in _clients)
        {
            _offlineSince.TryAdd(client.Source, _time.GetTimestamp());
            client.MessageReceived += message => _ui.Post(_ => Receive(message), null);
            client.HistoryReceived += (messages, now) => _ui.Post(_ =>
            {
                _monitor.HandleHistory(messages, now);
                foreach (var message in messages) _notices.Handle(message);
            }, null);
            client.StateChanged += state => _ui.Post(_ => { if (!stop.IsCancellationRequested) OnFeedState(client.Source, state); }, null);
            _ = Task.Run(() => KeepRunningAsync(client, stop.Token));
        }
    }

    /// <summary>止められるまで受信を続ける。想定していないエラーで受信が終わっても、気づかれないまま止まらないように再開する。</summary>
    private static async Task KeepRunningAsync(FeedClient client, CancellationToken stop)
    {
        using var _ = client;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await client.RunAsync(stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // 終了・再接続のための停止
            }
            catch (Exception e)
            {
                ErrorLog.Write(e);
                await Task.Delay(TimeSpan.FromSeconds(5), stop).ContinueWith(_ => { });
            }
        }
    }

    private AxisClient CreateAxis(string token, CancellationToken stop)
    {
        var client = new AxisClient(_axisApiUri, token, _time)
        {
            ConnectionLifetime = TimeSpan.FromHours(12),
            MayRefreshToken = () =>
            {
                if (_time.GetUtcNow() - _settings.AxisRefreshTriedAt < TimeSpan.FromDays(1)) return false;
                _ui.Send(_ => UpdateSettings(_settings with { AxisRefreshTriedAt = _time.GetUtcNow() }), null);
                return true;
            },
        };
        client.TokenRefreshed += renewed => _ui.Post(_ => { if (!stop.IsCancellationRequested) UpdateSettings(_settings with { AxisToken = renewed }); }, null);
        client.TokenFailed += problem => _ui.Post(_ =>
        {
            // スリープから復帰するたびに、同じことを知らせない
            if (stop.IsCancellationRequested || _axisProblem == problem) return;
            _axisProblem = problem;
            var status = GetAxisStatus();
            _tray.ShowBalloonTip(15000, Program.AppName, $"AXIS の{status.Headline}。{status.Detail}\nほかの配信元では、これまでどおり受信しています。", ToolTipIcon.Warning);
        }, null);
        return client;
    }

    private AxisStatus GetAxisStatus()
    {
        if (_settings.AxisToken is not { Length: > 0 } token) return new("まだ登録されていません", "", SystemColors.GrayText);
        if (_axisProblem is { } problem)
            return problem == AxisTokenProblem.Expired
                ? new("トークンの期限が切れました", "AXIS のページで発行し直して、登録してください。", AxisStatus.Bad)
                : new("トークンが受け付けられませんでした", "AXIS のページで確認して、登録し直してください。", AxisStatus.Bad);

        // 期限は月末の24時 (翌月1日の0時) なので、使える最後の日を出す
        var expiry = AxisToken.ExpiresAt(token) is { } at ? $"トークンは{at.ToLocalTime().AddSeconds(-1):M月d日}まで使えます。近づくと自動で更新します。" : "";
        if (_offlineSince.ContainsKey(FeedSource.Axis))
            return new("接続しています…", "長く続くときは、インターネットの接続を確かめてください。\n" + expiry, AxisStatus.Waiting);
        // つながっていても、速報が出るまでは何も届かない。止まっているように見えないよう、待っている状態だと伝える
        var received = _axisReceivedAt is { } last ? $"最後に届いた速報: {last:M/d HH:mm}" : "緊急地震速報が出ると、AXIS からも届きます。今は待っている状態です。";
        var channel = _axisReceivedAt is not null || AxisToken.MentionsEew(token) ? "" : "速報が届かないときは、AXIS のページでチャンネルの「eew」を選んであるか確かめてください。\n";
        return new("✓ AXIS につながっています", $"{received}\n{channel}{expiry}", AxisStatus.Good);
    }

    private void SaveAxisToken(string token)
    {
        (_axisProblem, _axisReceivedAt) = (null, null);
        UpdateSettings(_settings with { AxisToken = token, AxisRefreshTriedAt = null });
        StartFeeds();
    }

    private void Receive(FeedMessage message)
    {
        // 地震が起きたようなら、地震情報や津波の発表がほかの経路で届かなくても、早めに気象庁のデータで補う
        if (message is EewReport or QuakeReport or QuakeHint or FeltReport { Confidence: > 0 }) Client<JmaClient>()?.Hurry();
        if (message is EewReport { Source: FeedSource.Axis }) _axisReceivedAt = _time.GetLocalNow().DateTime;
        if (message is EewReport or QuakeReport) _monitor.HandleLive(message);
        else _notices.Handle(message);
    }

    private T? Client<T>() where T : FeedClient => _clients.OfType<T>().FirstOrDefault();

    private void OnFeedState(FeedSource source, FeedState state)
    {
        if (state == FeedState.Connected) _offlineSince.Remove(source);
        else _offlineSince.TryAdd(source, _time.GetTimestamp());
        switch (source, state)
        {
            case (FeedSource.P2pQuake, FeedState.Connected):
                _isMainFeedDown = false;
                break;
            case (FeedSource.P2pQuake, FeedState.Disconnected) when !_isMainFeedDown:
                // 地震情報の主な経路が切れたら、つながるまでの間の分をほかの経路で早めに補う。つなぎ直しに失敗するたびには繰り返さない
                _isMainFeedDown = true;
                Client<WolfxClient>()?.RequestQuakes();
                Client<JmaClient>()?.Hurry();
                break;
            case (FeedSource.Wolfx, FeedState.Connected) when _isMainFeedDown:
                // 予備の経路も切れていた間の分
                Client<WolfxClient>()?.RequestQuakes();
                break;
            case (FeedSource.Axis, FeedState.Connected):
                _axisProblem = null;
                break;
        }
        UpdateDisplay();
    }

    private bool IsOffline(FeedSource source) =>
        _offlineSince.TryGetValue(source, out var since) && _time.GetElapsedTime(since) > DisconnectGrace;

    /// <summary>緊急地震速報は P2P地震情報・Wolfx・AXIS から、地震情報は気象庁からも届く。すべて切れたら受信できない。</summary>
    private bool IsEewOffline => _clients.Where(c => c.Source != FeedSource.Jma).All(c => IsOffline(c.Source));
    private bool IsQuakeOffline => IsEewOffline && IsOffline(FeedSource.Jma);

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) _ui.Post(_ => OnResumed(), null);
    }

    /// <summary>
    /// 1秒ごとの更新が長く止まっていたら、スリープから復帰したとみなす。モダンスタンバイのノートPCなどでは、復帰の知らせが届かないことがある。
    /// </summary>
    private void DetectResume()
    {
        var gap = _time.GetElapsedTime(_lastTickAt);
        _lastTickAt = _time.GetTimestamp();
        if (gap > TimeSpan.FromSeconds(10)) OnResumed();
    }

    /// <summary>スリープ中に切れた接続の検出を待たず、すぐつなぎ直す。</summary>
    private void OnResumed()
    {
        // 復帰の知らせと更新の空白の両方で気づいたときに、2回はつなぎ直さない
        if (_time.GetElapsedTime(_feedsStartedAt) > TimeSpan.FromSeconds(5)) StartFeeds();
    }

    /// <summary>Wi-Fi の切り替えなどで接続が使えなくなったことに、応答が途絶えるのを待たずに対応する。別のスレッドから呼ばれる。</summary>
    private void OnNetworkChanged(object? sender, EventArgs e) => _ui.Post(_ =>
    {
        _networkSettled.Stop();
        _networkSettled.Start();
    }, null);

    // ---- 通知 ----

    private void OnEewAlert(EewStatus eew, bool isFirst)
    {
        EndDrillFor(eew.IsDrill);
        if (_settings.ShowEewPopup) _popup.ShowEew(eew, isFirst);
        if (eew.Report.IsCancelled || !_settings.PlaySound) return;
        // 続報のたびには鳴らさず、初回・警報への切り替わり・予想が強まったときだけ鳴らす
        var eventId = eew.Report.EventId;
        if (!isFirst && _sounded.TryGetValue(eventId, out var level) && eew.AlertLevel <= level) return;
        if (_sounded.Count > 50) _sounded.Clear();
        _sounded[eventId] = eew.AlertLevel;
        // 現在地に強い揺れの予想がなければ、ほかの地域の警報も知らせる設定のとき以外は、控えめな音にする
        if (eew.IsLocalStrong || (eew.Report.IsWarning && _settings.NotifyAllEew)) AlertSound.PlayEew();
        else AlertSound.PlayQuake();
    }

    /// <summary>訓練の途中で本物の情報が届いたら、紛らわしくないように訓練を終える。</summary>
    private void EndDrillFor(bool isDrill)
    {
        if (!isDrill) StopDrill();
    }

    private void OnQuakeAlert(QuakeRecord quake, LocalIntensity local)
    {
        EndDrillFor(quake.IsDrill);
        if (_settings.ShowQuakePopup) _popup.ShowQuake(quake);
        if (_settings.PlaySound) AlertSound.PlayQuake();
    }

    private void OnTsunamiAlert(TsunamiStatus tsunami, TsunamiChange change)
    {
        EndDrillFor(tsunami.IsDrill);
        if (_settings.ShowTsunamiPopup) _popup.ShowNotice(NoticeText.Popup(tsunami, change, _monitor.Home));
        if (change != TsunamiChange.Raised || !_settings.PlaySound) return;
        if (tsunami.Local is { Grade: >= TsunamiGrade.Warning }) AlertSound.PlayTsunami();
        else AlertSound.PlayQuake();
    }

    private void OnSpecialAlert(SpecialReport special)
    {
        if (_settings.SeenSpecials.Contains(special.Key)) return;
        _pendingSpecial = special;
        if (_settings is { ShowSpecialPopup: true, PlaySound: true }) AlertSound.PlayQuake();
        ShowPendingSpecial();
    }

    /// <summary>まだ見せていない臨時情報を出す。起きている地震や津波の表示は隠さず、終わるのを待つ (その間は一覧の見出しで知らせる)。</summary>
    private void ShowPendingSpecial()
    {
        if (_pendingSpecial is not { } special || _monitor.ActiveEew is not null || _notices.Tsunami is { IsLocalInEffect: true }) return;
        _pendingSpecial = null;
        UpdateSettings(_settings with { SeenSpecials = [.. _settings.SeenSpecials.TakeLast(9), special.Key] });
        if (_settings.ShowSpecialPopup && _notices.Specials.Contains(special)) _popup.ShowNotice(NoticeText.Popup(special));
    }

    /// <summary>一覧の上に並べる、発表中の津波と臨時情報。</summary>
    private IReadOnlyList<QuakeListForm.Banner> CreateBanners()
    {
        var banners = new List<QuakeListForm.Banner>();
        if (_notices.Tsunami is { } tsunami)
            banners.Add(new(NoticeText.Banner(tsunami), NoticeText.HeaderColor(tsunami.IsLocalInEffect ? tsunami.Local!.Grade : tsunami.Report.Grade),
                () => _popup.ShowNotice(NoticeText.Popup(tsunami, null, _monitor.Home), isDetail: true)));
        banners.AddRange(_notices.Specials.Select(special => new QuakeListForm.Banner(NoticeText.Banner(special), NoticeText.SpecialColor,
            () => _popup.ShowNotice(NoticeText.Popup(special), isDetail: true))));
        return banners;
    }

    /// <summary>
    /// 大地震の直後のように情報が立て続けに届いても遅れないよう、溜まっている分を受け取り終えてから1回だけ描き直す。
    /// </summary>
    private void OnMonitorChanged()
    {
        if (_isRefreshQueued) return;
        _isRefreshQueued = true;
        _ui.Post(_ =>
        {
            _isRefreshQueued = false;
            if (_list.Visible) _list.Reload();
            _popup.RefreshContent();
            UpdateDisplay();
        }, null);
    }

    // ---- 表示 ----

    private void UpdateDisplay()
    {
        ShowPendingSpecial();
        if (_notices.Tsunami is { } tsunami) _popup.UpdateNotice(NoticeText.Popup(tsunami, null, _monitor.Home));
        AlertSound.RepeatsEewWhenUnmuted = _settings.PlaySound && _monitor.ActiveEew?.IsUrgent(_monitor.Home, _time) == true;
        _strip.SetContent(ComposeStrip());
        UpdateTrayIcon();
        // 秒読みの間だけ細かく更新し、普段は負荷を抑える
        var interval = _monitor.ActiveEew is null ? 1000 : 200;
        if (_clock.Interval != interval) _clock.Interval = interval;
    }

    /// <summary>
    /// 帯に出す緊急地震速報。近くの海岸に津波警報・注意報が出ている間は、現在地がこれから揺れるとき以外は津波を優先する。
    /// </summary>
    private EewStatus? ShownEew => _monitor.ActiveEew is { } eew && (_notices.Tsunami is not { IsLocalInEffect: true } || eew.IsUrgent(_monitor.Home, _time)) ? eew : null;

    private StripContent ComposeStrip()
    {
        if (ShownEew is { } eew) return ComposeEew(eew);
        var latest = _monitor.Records.FirstOrDefault();
        var isOffline = IsEewOffline;
        if (_monitor.Home is { } here && _notices.Tsunami is { IsLocalInEffect: true } tsunami &&
            // 津波の発表の後に別の地震で揺れたら、少しの間はその震度を出す。PCの時計が遅れていても、津波を隠し続けないようにする
            !(latest is not null && latest.OccurredAt > tsunami.Report.IssuedAt && (_time.GetUtcNow() - latest.OccurredAt).Duration() < NewQuakeTime &&
              latest.LocalIntensityAt(here, _monitor.Catalog) is not null))
            return NoticeText.Strip(tsunami, tsunami.Local!, here, _strip.HasMap, isStale: IsQuakeOffline);

        if (isOffline)
            return new StripContent(Intensity.Unknown, IsQuakeOffline ? "地震情報を受信できていません" : "緊急地震速報を受信できていません",
                IsQuakeOffline ? "再接続しています…" : "地震情報は受信中。再接続しています…", IsWarning: true);
        if (_monitor.Home is not { } home)
            return new StripContent(Intensity.Unknown, "現在地を登録してください", "ここをクリックして設定", IsWarning: true);
        if (_notices.Specials is [var special, ..] && _time.GetUtcNow() - special.IssuedAt < SpecialStripTime &&
            !(latest is not null && latest.OccurredAt > special.IssuedAt))
            return NoticeText.Strip(special, HomeMap);
        // 気象庁の発表が届いたら、利用者の報告より優先する
        if (_settings.ShowFeltReports && _notices.Felt is { Prefs.Count: > 0 } felt && !(latest is not null && latest.OccurredAt > felt.StartedAt - TimeSpan.FromMinutes(3)))
            return NoticeText.Strip(felt, home, HomeMap);
        if (latest is null)
            return new StripContent(Intensity.Unknown, home.Name, _offlineSince.ContainsKey(FeedSource.P2pQuake) ? "接続中…" : "地震情報を待っています", Map: HomeMap);
        return ComposeQuake(latest, home);
    }

    private StripContent ComposeQuake(QuakeRecord quake, Municipality home)
    {
        var local = quake.LocalIntensityAt(home, _monitor.Catalog);
        var now = _time.GetUtcNow();
        var when = quake.OccurredAt.ToString(quake.OccurredAt.Date == now.ToOffset(quake.OccurredAt.Offset).Date ? "HH:mm" : "M/d HH:mm");
        var tsunami = _notices.Tsunami is { } inEffect ? NoticeText.Name(inEffect.Report.Grade) + "発表中"
            // 津波の発表そのものがまだ届いていなければ、地震情報に書かれた内容を出す
            : quake.HasTsunamiWarning && now - quake.OccurredAt < TsunamiHintTime && !(_notices.TsunamiIssuedAt >= quake.OccurredAt)
                ? quake.DomesticTsunami == "Watch" ? "津波注意報" : "津波警報など"
            : null;
        return new StripContent(local?.Scale ?? Intensity.Unknown,
            (quake.IsDrill ? "【訓練】" : "") + quake.LocalText(home, _monitor.Catalog),
            $"{when} {quake.PlaceText} " + (quake.Hypocenter.Name.Length > 0 ? quake.Hypocenter.MagnitudeText + " " : "") +
            (tsunami ?? (quake.IsForeign ? "海外" : "最大" + Intensity.Label(quake.MaxScale))),
            IsWarning: tsunami is not null,
            Side: quake.Hypocenter.Location is { } source ? ("震源まで", $"{Geo.DistanceKm(source, home.Location):#,0}km") : null,
            Map: new MapScene(quake.AreaIntensities(_monitor.Catalog), quake.Hypocenter.Location, home));
    }

    /// <summary>表示する地震がないときの、現在地だけの地図。</summary>
    private MapScene HomeMap => new(MapScene.NoAreas, null, _monitor.Home);

    private StripContent ComposeEew(EewStatus eew)
    {
        var drill = eew.IsDrill ? "【訓練】" : "";
        var report = eew.Report;
        if (report.IsCancelled)
            return new StripContent(Intensity.Unknown, $"{drill}緊急地震速報は取り消されました", report.SourceText, Map: HomeMap);

        var arrival = eew.ArrivalAt(_monitor.Home, _time);
        var side = EewText.Side(arrival);
        var line2 = report.SourceText;
        // 幅が狭い表示には到達時間の欄がないので、2行目に入れる
        if (!_strip.HasMap && side is { } s) line2 = $"{(arrival.Kind == ArrivalKind.Estimate ? "到達の目安 " : "")}{s.Value} {line2}";
        var map = new MapScene(eew.AreaIntensities(_monitor.Catalog), report.Hypocenter.Location, _monitor.Home,
            WaveModel.Create(report, eew.Local, _monitor.Home), eew.TimeSinceOrigin(_time));

        if (eew.Local is { } local)
            return new StripContent(local.PeakScale,
                $"{drill}{(report.IsWarning ? "緊急地震速報" : "緊急地震速報（予報）")} 震度{local.ScaleText}", line2,
                EewText.HeaderColor(eew), Side: side, Map: map);

        // 到達時間を示せないほど遠ければ、距離を出す
        side ??= report.Hypocenter.Location is { } source && _monitor.Home is { } home
            ? ("震源まで", $"{Geo.DistanceKm(source, home.Location):#,0}km")
            : report.IsWarning ? ("現在地は", "対象外") : ("震源は", "推定中");
        return report.IsWarning
            ? new StripContent(eew.MaxScale, EewText.Title(eew), $"{line2} {(_strip.HasMap ? "現在地は" : "")}対象外", IsWarning: true, Side: side, Map: map)
            : new StripContent(eew.MaxScale, $"{EewText.Title(eew)}{report.SerialText}", $"{line2} 最大{Intensity.Label(eew.MaxScale)}", Side: side, Map: map);
    }

    private void UpdateTrayIcon()
    {
        var scale = Intensity.Unknown;
        string status;
        var grade = TsunamiGrade.None;
        var offline = IsEewOffline;
        if (ShownEew is { Report.IsCancelled: false } eew)
        {
            scale = eew.PeakScale;
            status = $"{EewText.Title(eew)} {eew.Report.SourceText}";
            // 片方の配信元が切れていても、警報の表示を優先する
            offline = false;
        }
        else if (offline)
        {
            status = $"{(IsQuakeOffline ? "地震情報" : "緊急地震速報")}を受信できていません（再接続中）";
        }
        else if (_notices.Tsunami is { IsLocalInEffect: true } tsunami)
        {
            grade = tsunami.Local!.Grade;
            status = NoticeText.Banner(tsunami);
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

        if (!offline && IsOffline(FeedSource.Wolfx) && (IsOffline(FeedSource.Axis) || Client<AxisClient>() is null)) status = "緊急地震速報の予報を受信できていません（警報は受信中）\n" + status;
        else if (!offline && (IsOffline(FeedSource.P2pQuake) || IsOffline(FeedSource.Wolfx))) status = "予備の経路で受信しています\n" + status;
        var state = (status.Length > 127 ? status[..127] : status, scale, grade, offline);
        if (state == _iconState) return;
        _iconState = state;

        var size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            var bounds = new RectangleF(0, 0, size.Width - 0.5f, size.Height - 0.5f);
            if (Intensity.IsKnown(scale) && !offline) Palette.DrawBadge(g, bounds, scale);
            else if (grade > TsunamiGrade.None) Palette.DrawBadge(g, bounds, NoticeText.Badge(grade) with { Text = "津" });
            else DrawIdleIcon(g, bounds, offline);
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
            PopupMenu.Show(_strip.MenuOwner is not 0 and var owner ? owner : _menuOwner.Handle, bottom,
            [
                // 押し間違えて警報の音が鳴らないよう、訓練は、よく使う項目やポインタから離れた一番上に置く。
                // 画面はメニューの処理が終わってから開く
                new(_drill.Enabled ? "訓練を最初からやり直す" : "訓練表示（動作確認）", () => _ui.Post(_ => StartDrill(), null)),
                PopupMenu.Item.Separator,
                new("最近の地震", ShowList),
                new("強震モニタを開く（ブラウザ）", OpenKyoshinMonitor),
                PopupMenu.Item.Separator,
                new("現在地と通知の設定…", () => _ui.Post(_ => ShowSettings(), null)),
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

    /// <summary>
    /// 防災科研の強震モニタを公式ページで開く。画像から揺れを読み取って表示・配信することは、利用条件で控えるよう求められているので行わない。
    /// https://www.kyoshin.bosai.go.jp/ja/about_kmoni/
    /// </summary>
    private static void OpenKyoshinMonitor()
    {
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("http://www.kmoni.bosai.go.jp/") { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ErrorLog.Write(e);
        }
    }

    private void OnPrimaryClick()
    {
        // 通知アイコンを押すと、その時点で一覧は前面でなくなって閉じている
        if (_list.Visible) _list.Hide();
        else if (!_list.WasJustDismissed) Open();
    }

    private void Open()
    {
        if (_monitor.Home is null) ShowSettings();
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
        _settingsForm.AxisRequested += ShowAxisForm;
        _settingsForm.FormClosed += (_, _) => _settingsForm = null;
        _settingsForm.Show();
        _settingsForm.Activate();
    }

    private void ShowAxisForm()
    {
        if (_axisForm is not null)
        {
            _axisForm.Activate();
            return;
        }
        _axisForm = new AxisForm(_settings.AxisToken.Length > 0, GetAxisStatus);
        _axisForm.Saved += SaveAxisToken;
        _axisForm.FormClosed += (_, _) => _axisForm = null;
        _axisForm.Show(_settingsForm);
        _axisForm.Activate();
    }

    private void SaveSettings(AppSettings settings, bool runAtStartup)
    {
        // 設定画面を開いている間に帯が動かされたり、お知らせが届いたりしていたら、その状態を使う
        _settings = settings with
        {
            Placement = settings.StripPosition == StripPosition.Custom ? _settings.Placement : settings.Placement,
            StripMapZoom = _settings.StripMapZoom,
            SeenSpecials = _settings.SeenSpecials,
            ProtectedAxisToken = _settings.ProtectedAxisToken,
            AxisRefreshTriedAt = _settings.AxisRefreshTriedAt,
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
        if (runAtStartup && AppSettings.IsRunningFromTemporaryFolder)
            MessageBox.Show("ZIP の中から直接起動しているようです。このままでは、次の Windows の起動時に自動で始まりません。\n\n" +
                            "ZIP を右クリックして「すべて展開」を選び、取り出した AlertTaskbar.exe を起動してください。",
                Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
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

    /// <summary>訓練を始める。途中でもう一度選ばれたら、最初からやり直す。</summary>
    private void StartDrill()
    {
        if (_monitor.Home is not { } home)
        {
            ShowSettings();
            return;
        }
        StopDrill();
        // 本物の警報を訓練で上書きしない
        if (_monitor.ActiveEew is not null || _notices.Tsunami is { IsLocalInEffect: true })
        {
            MessageBox.Show(_monitor.ActiveEew is not null
                    ? "本物の緊急地震速報を表示しているため、訓練は始められません。\n表示が終わってから（長くて3分ほど）、もう一度選んでください。"
                    : "近くの海岸に本物の津波警報・注意報が出ているため、訓練は始められません。",
                Program.AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        _drillSteps = new(DrillScenario.Create(home));
        (_drillStartedAt, _drillLength) = (_time.GetTimestamp(), DrillScenario.ClearAfter(home));
        _drill.Start();
    }

    private void StopDrill()
    {
        if (!_drill.Enabled) return;
        _drill.Stop();
        _monitor.ClearDrill();
        _notices.ClearDrill();
        _popup.CloseDrill();
    }

    private void OnDrillTick()
    {
        var elapsed = _time.GetElapsedTime(_drillStartedAt);
        while (_drillSteps.TryPeek(out var step) && step.After <= elapsed)
        {
            _drillSteps.Dequeue();
            if (_monitor.ActiveEew is { IsDrill: false }) continue;
            var message = step.Create();
            if (message is TsunamiReport tsunami) _notices.HandleDrill(tsunami);
            else _monitor.HandleDrill(message);
        }
        if (elapsed >= _drillLength) StopDrill();
    }

    protected override void ExitThreadCore()
    {
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        _networkSettled.Dispose();
        _feed.Cancel();
        _clock.Stop();
        _drill.Stop();
        _tray.Visible = false;
        _tray.Dispose();
        _axisForm?.Dispose();
        _settingsForm?.Dispose();
        _popup.Dispose();
        _list.Dispose();
        _strip.Dispose();
        _menuOwner.DestroyHandle();
        base.ExitThreadCore();
    }
}
