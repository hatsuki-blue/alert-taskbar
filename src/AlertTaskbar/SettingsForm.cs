using System.Globalization;
using AlertTaskbar.Core;

namespace AlertTaskbar;

internal sealed class SettingsForm : Form
{
    private sealed record Choice<T>(string Text, T Value)
    {
        public override string ToString() => Text;
    }

    public static readonly (StripSize Size, string Name)[] SizeNames =
    [
        (StripSize.Small, "小（地図なし）"),
        (StripSize.Standard, "中（地図を小さめに）"),
        (StripSize.Large, "大"),
    ];

    private readonly AreaCatalog _catalog;
    private readonly AppSettings _original;
    private readonly ComboBox _pref = CreateCombo(150);
    private readonly ComboBox _city = CreateCombo(210);
    private readonly TextBox _coordinate = new() { Width = 250, PlaceholderText = "例: 35.6812, 139.7671" };
    /// <summary>入力欄の座標を読み取ったもの。空欄か、読み取れなければ null。</summary>
    private GeoPoint? _point;
    /// <summary>プログラムから欄を書き換えている間は、利用者の操作として扱わない。</summary>
    private bool _syncing;
    private readonly Button _locate = new() { Text = "現在地を自動で取得", AutoSize = true, Padding = new Padding(8, 3, 8, 3) };
    /// <summary>説明文の行数が変わっても下のボタンが動かないよう、2行分の高さを確保する。</summary>
    private readonly Label _area = new() { AutoSize = true, MinimumSize = new Size(380, 40), MaximumSize = new Size(380, 0), Margin = new Padding(3, 6, 3, 6) };
    private readonly ComboBox _scale = CreateCombo(150);
    private readonly CheckBox _quakePopup = new() { Text = "地震情報のポップアップを出す", AutoSize = true };
    private readonly CheckBox _eewPopup = new() { Text = "緊急地震速報のポップアップを出す", AutoSize = true };
    private readonly CheckBox _tsunamiPopup = new() { Text = "津波警報・注意報のポップアップを出す", AutoSize = true };
    private readonly CheckBox _specialPopup = new() { Text = "南海トラフ臨時情報などのポップアップを出す", AutoSize = true };
    private readonly CheckBox _felt = new() { Text = "利用者からの揺れの報告をタスクバーに出す", AutoSize = true };
    private readonly CheckBox _allEew = new() { Text = "現在地が対象外の警報や津波の発表も通知する", AutoSize = true };
    private readonly CheckBox _forecast = new() { Text = "弱い揺れの緊急地震速報（予報）も通知する", AutoSize = true };
    private readonly CheckBox _sound = new() { Text = "通知音を鳴らす", AutoSize = true };
    private readonly ComboBox _size = CreateCombo(260);
    private readonly ComboBox _position = CreateCombo(210);
    private readonly ComboBox _host = CreateCombo(210);
    private readonly CheckBox _startup = new() { Text = "Windows の起動時に自動で開始する", AutoSize = true };

    /// <summary>追加の配信元 (AXIS) の設定を開くボタンが押されたとき。</summary>
    public event Action? AxisRequested;
    /// <summary>「保存」が押されたとき、新しい設定と、自動起動するかどうかを渡す。</summary>
    public event Action<AppSettings, bool>? Saved;

    public SettingsForm(AreaCatalog catalog, AppSettings settings, bool runAtStartup)
    {
        (_catalog, _original) = (catalog, settings);
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Yu Gothic UI", 9.5f);
        Text = Program.AppName + " の設定";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        (MaximizeBox, MinimizeBox) = (false, false);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);

        _pref.Items.AddRange([.. catalog.Prefectures]);
        _scale.Items.AddRange([.. Intensity.Levels.Select(s => new Choice<int>($"震度{Intensity.Label(s)}以上", s))]);
        _size.Items.AddRange([.. SizeNames.Select(n => new Choice<StripSize>(n.Name, n.Size))]);
        _host.Items.AddRange([
            new Choice<StripHost>("組み込む（おすすめ）", StripHost.Auto),
            new Choice<StripHost>("上に重ねる", StripHost.Overlay)]);
        _position.Items.AddRange([
            new Choice<StripPosition>("自動（時計の左隣）", StripPosition.Auto),
            new Choice<StripPosition>("左端", StripPosition.Left),
            new Choice<StripPosition>("表示しない（通知アイコンのみ）", StripPosition.Hidden)]);

        var ok = new Button { Text = "保存", AutoSize = true, Padding = new Padding(14, 3, 14, 3) };
        var cancel = new Button { Text = "キャンセル", AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
        ok.Click += (_, _) => Accept();
        cancel.Click += (_, _) => Close();
        (AcceptButton, CancelButton) = (ok, cancel);

        // 縦に長くなって画面からはみ出さないよう、2列に並べる
        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 2, RowCount = 3, Dock = DockStyle.Fill };
        layout.Controls.Add(CreateGroup("現在地",
            _locate,
            CreateRow(CreateLabel("市区町村"), _pref, _city),
            CreateRow(CreateLabel("座標で指定（緯度, 経度）"), _coordinate),
            CreateNote("座標は、Google マップで場所を右クリックし、一番上の数字を押すとコピーできます。"),
            _area), 0, 0);
        layout.Controls.Add(CreateGroup("表示",
            CreateRow(CreateLabel("表示の大きさ"), _size),
            CreateRow(CreateLabel("タスクバー上の位置"), _position),
            CreateRow(CreateLabel("タスクバーへの付け方"), _host),
            CreateNote("表示は左右にドラッグして動かせます。地図の上でマウスホイールを回すと、拡大・縮小できます。"),
            _startup), 0, 1);
        var axis = new Button { Text = "緊急地震速報の配信元を追加（AXIS）…", AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
        axis.Click += (_, _) => AxisRequested?.Invoke();
        var notifications = CreateGroup("通知",
            CreateRow(CreateLabel("現在地が"), _scale, CreateLabel("のとき地震情報を通知する")),
            _quakePopup,
            _eewPopup,
            _tsunamiPopup,
            _specialPopup,
            _allEew,
            _forecast,
            _felt,
            _sound,
            CreateNote("現在地に震度4以上の予想が出たときと、近くの海岸に津波警報・注意報が出たときは、震度の設定に関係なく通知します。\n" +
                       "通知しない情報も、タスクバーには表示します。\n" +
                       "ポップアップを出さないときも、タスクバーの表示と通知音は変わりません。\n" +
                       "音を止めるときは「通知音を鳴らす」を外してください。Windows の音量ミキサーでこのアプリだけ音を消しても、次に鳴らすときに元に戻します。"),
            axis);
        layout.Controls.Add(notifications, 1, 0);
        layout.SetRowSpan(notifications, 2);
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, ok]);
        layout.Controls.Add(buttons, 0, 2);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);

        _pref.SelectedIndexChanged += (_, _) => FillCities();
        _city.SelectedIndexChanged += (_, _) => OnCityChanged();
        _coordinate.TextChanged += (_, _) => OnCoordinateChanged();
        _locate.Click += async (_, _) => await LocateAsync();

        SetLocation(catalog.Find(settings.Pref, settings.Municipality), settings.Point);
        SelectValue(_scale, settings.NotifyScale);
        if (settings.StripPosition == StripPosition.Custom) SelectDraggedPosition();
        else SelectValue(_position, settings.StripPosition);
        _allEew.Checked = settings.NotifyAllEew;
        _forecast.Checked = settings.NotifyForecast;
        _quakePopup.Checked = settings.ShowQuakePopup;
        _eewPopup.Checked = settings.ShowEewPopup;
        _tsunamiPopup.Checked = settings.ShowTsunamiPopup;
        _specialPopup.Checked = settings.ShowSpecialPopup;
        _felt.Checked = settings.ShowFeltReports;
        _sound.Checked = settings.PlaySound;
        SelectValue(_size, settings.StripSize);
        SelectValue(_host, settings.StripHost);
        _startup.Checked = runAtStartup;
        ShowArea();
        ResumeLayout(true);
    }

    private static ComboBox CreateCombo(int width) => new()
    {
        DropDownStyle = ComboBoxStyle.DropDownList,
        Width = width,
        MaxDropDownItems = 20,
    };

    private static Label CreateLabel(string text) => new() { Text = text, AutoSize = true, Margin = new Padding(3, 7, 3, 3) };

    private static Label CreateNote(string text) => new()
    {
        Text = text, AutoSize = true, MaximumSize = new Size(380, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(3, 3, 3, 6),
    };

    private static FlowLayoutPanel CreateRow(params Control[] controls)
    {
        var row = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0, 2, 0, 2) };
        row.Controls.AddRange(controls);
        return row;
    }

    private static GroupBox CreateGroup(string title, params Control[] controls)
    {
        var inner = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Dock = DockStyle.Fill, Padding = new Padding(6, 4, 6, 4),
        };
        inner.Controls.AddRange(controls);
        var group = new GroupBox
        {
            Text = title, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Dock = DockStyle.Fill, Margin = new Padding(3, 3, 3, 8),
        };
        group.Controls.Add(inner);
        return group;
    }

    private static void SelectValue<T>(ComboBox combo, T value) =>
        combo.SelectedItem = combo.Items.OfType<Choice<T>>().FirstOrDefault(c => Equals(c.Value, value)) ?? combo.Items[0];

    private static T SelectedValue<T>(ComboBox combo) => ((Choice<T>)combo.SelectedItem!).Value;

    /// <summary>メニューから変えた大きさを選択欄に反映する。</summary>
    public void SelectSize(StripSize size) => SelectValue(_size, size);

    /// <summary>帯がドラッグされた位置にあることを選択欄に反映する。</summary>
    public void SelectDraggedPosition()
    {
        if (!_position.Items.OfType<Choice<StripPosition>>().Any(c => c.Value == StripPosition.Custom))
            _position.Items.Insert(0, new Choice<StripPosition>("ドラッグで決めた位置", StripPosition.Custom));
        SelectValue(_position, StripPosition.Custom);
    }

    /// <summary>市区町村と座標の欄をまとめて書き換える。</summary>
    private void SetLocation(Municipality? municipality, GeoPoint? point)
    {
        _syncing = true;
        if (municipality is not null)
        {
            _pref.SelectedItem = municipality.Pref;
            _city.SelectedItem = municipality;
        }
        _coordinate.Text = point is { } p ? string.Create(CultureInfo.InvariantCulture, $"{p.Lat:0.######}, {p.Lon:0.######}") : "";
        _point = point;
        _syncing = false;
        ShowArea();
    }

    private void FillCities()
    {
        _city.BeginUpdate();
        _city.Items.Clear();
        _city.Items.AddRange([.. _catalog.Municipalities.Where(m => m.Pref == (string?)_pref.SelectedItem)]);
        _city.EndUpdate();
        OnCityChanged();
    }

    /// <summary>市区町村を選び直したら、前の座標は使わない。</summary>
    private void OnCityChanged()
    {
        if (!_syncing) SetLocation(null, null);
    }

    /// <summary>座標が入力されたら、その場所の市区町村を自動で選ぶ。</summary>
    private void OnCoordinateChanged()
    {
        if (_syncing) return;
        _point = null;
        if (_coordinate.Text.Trim().Length == 0)
        {
            ShowArea();
            return;
        }
        if (CoordinateParser.Parse(_coordinate.Text) is not { } point)
        {
            ShowError("座標を読み取れません。「35.6812, 139.7671」のように、緯度と経度を入力してください。");
            return;
        }
        if (_catalog.FindByLocation(point.Lat, point.Lon) is not { } found)
        {
            ShowError("日本国内の座標ではありません。緯度と経度を確認してください。");
            return;
        }
        // 入力中の文字を書き換えないよう、市区町村の欄だけを合わせる
        _syncing = true;
        _pref.SelectedItem = found.Pref;
        _city.SelectedItem = found;
        _syncing = false;
        _point = point;
        ShowArea("この座標を現在地として使います。");
    }

    private void ShowArea(string? note = null)
    {
        _area.ForeColor = SystemColors.ControlText;
        var text = _city.SelectedItem is Municipality m
            ? $"{m.FullName}（気象庁の区域: {m.Area}）"
            : "「自動で取得」を押すか、市区町村か座標を指定してください。";
        _area.Text = note is null ? text : $"{text}\n{note}";
    }

    private void ShowError(string message)
    {
        _area.ForeColor = Color.Firebrick;
        _area.Text = message;
    }

    private async Task LocateAsync()
    {
        _locate.Enabled = false;
        _area.ForeColor = SystemColors.ControlText;
        _area.Text = "現在地を取得しています…";
        try
        {
            var location = await DeviceLocation.GetAsync();
            if (IsDisposed) return;
            if (_catalog.FindByLocation(location.Latitude, location.Longitude) is not { } found)
                throw new LocationUnavailableException("取得した位置が日本国内ではありませんでした。都道府県と市区町村を選んでください。");
            // 誤差が大きいときは、座標を使うとかえって不正確になるので市区町村だけを使う
            var isAccurate = location.AccuracyMeters <= 3000;
            SetLocation(found, isAccurate ? new GeoPoint(Math.Round(location.Latitude, 5), Math.Round(location.Longitude, 5)) : null);
            ShowArea(isAccurate
                ? "取得しました。違う場合は選び直してください。"
                : $"位置の誤差が約{location.AccuracyMeters / 1000:0}kmあります。市区町村が正しいか確認してください。");
        }
        catch (LocationUnavailableException e)
        {
            if (IsDisposed) return;
            ShowError(e.Message);
        }
        finally
        {
            if (!IsDisposed) _locate.Enabled = true;
        }
    }

    private void Accept()
    {
        if (_coordinate.Text.Trim().Length > 0 && _point is null)
        {
            _coordinate.Focus();
            return;
        }
        if (_city.SelectedItem is not Municipality m)
        {
            ShowError("現在地の市区町村か座標を指定してください。");
            _pref.Focus();
            return;
        }
        if (!(_eewPopup.Checked && _tsunamiPopup.Checked) && !_sound.Checked && MessageBox.Show(this,
                "緊急地震速報か津波のポップアップと、通知音が両方オフです。\n警報が出てもタスクバーの表示が変わるだけなので、気づかないおそれがあります。\n\nこのまま保存しますか？",
                Program.AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        var result = _original with
        {
            Pref = m.Pref,
            Municipality = m.Name,
            Point = _point,
            NotifyScale = SelectedValue<int>(_scale),
            NotifyAllEew = _allEew.Checked,
            NotifyForecast = _forecast.Checked,
            PlaySound = _sound.Checked,
            ShowQuakePopup = _quakePopup.Checked,
            ShowEewPopup = _eewPopup.Checked,
            ShowTsunamiPopup = _tsunamiPopup.Checked,
            ShowSpecialPopup = _specialPopup.Checked,
            ShowFeltReports = _felt.Checked,
            StripSize = SelectedValue<StripSize>(_size),
            StripPosition = SelectedValue<StripPosition>(_position),
            StripHost = SelectedValue<StripHost>(_host),
        };
        Saved?.Invoke(result, _startup.Checked);
        Close();
    }
}
