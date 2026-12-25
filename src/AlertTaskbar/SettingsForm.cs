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
    private readonly Button _locate = new() { Text = "現在地を自動で取得", AutoSize = true, Padding = new Padding(8, 3, 8, 3) };
    /// <summary>説明文の行数が変わっても下のボタンが動かないよう、2行分の高さを確保する。</summary>
    private readonly Label _area = new() { AutoSize = true, MinimumSize = new Size(380, 40), MaximumSize = new Size(380, 0), Margin = new Padding(3, 6, 3, 6) };
    private readonly ComboBox _scale = CreateCombo(150);
    private readonly CheckBox _allEew = new() { Text = "現在地が対象外の緊急地震速報も通知する", AutoSize = true };
    private readonly CheckBox _sound = new() { Text = "通知音を鳴らす", AutoSize = true };
    private readonly ComboBox _size = CreateCombo(260);
    private readonly ComboBox _position = CreateCombo(210);
    private readonly CheckBox _startup = new() { Text = "Windows の起動時に自動で開始する", AutoSize = true };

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
        _position.Items.AddRange([
            new Choice<StripPosition>("自動（時計の左隣）", StripPosition.Auto),
            new Choice<StripPosition>("左端", StripPosition.Left),
            new Choice<StripPosition>("表示しない（通知アイコンのみ）", StripPosition.Hidden)]);

        var ok = new Button { Text = "保存", AutoSize = true, Padding = new Padding(14, 3, 14, 3) };
        var cancel = new Button { Text = "キャンセル", AutoSize = true, Padding = new Padding(6, 3, 6, 3) };
        ok.Click += (_, _) => Accept();
        cancel.Click += (_, _) => Close();
        (AcceptButton, CancelButton) = (ok, cancel);

        var layout = new TableLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Dock = DockStyle.Fill };
        layout.Controls.Add(CreateGroup("現在地",
            _locate,
            CreateRow(_pref, _city),
            _area));
        layout.Controls.Add(CreateGroup("通知",
            CreateRow(CreateLabel("現在地が"), _scale, CreateLabel("のとき地震情報を通知する")),
            CreateNote("緊急地震速報（警報）は、現在地が対象なら上の設定に関係なく必ず通知します。"),
            _allEew,
            _sound));
        layout.Controls.Add(CreateGroup("表示",
            CreateRow(CreateLabel("表示の大きさ"), _size),
            CreateRow(CreateLabel("タスクバー上の位置"), _position),
            CreateNote("表示は左右にドラッグして動かせます。地図の上でマウスホイールを回すと、拡大・縮小できます。"),
            _startup));
        var buttons = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill };
        buttons.Controls.AddRange([cancel, ok]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        _pref.SelectedIndexChanged += (_, _) => FillCities();
        _city.SelectedIndexChanged += (_, _) => ShowArea();
        _locate.Click += async (_, _) => await LocateAsync();

        Select(catalog.Find(settings.Pref, settings.Municipality));
        SelectValue(_scale, settings.NotifyScale);
        if (settings.StripPosition == StripPosition.Custom) SelectDraggedPosition();
        else SelectValue(_position, settings.StripPosition);
        _allEew.Checked = settings.NotifyAllEew;
        _sound.Checked = settings.PlaySound;
        SelectValue(_size, settings.StripSize);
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

    private void Select(Municipality? municipality)
    {
        if (municipality is null) return;
        _pref.SelectedItem = municipality.Pref;
        _city.SelectedItem = municipality;
    }

    private void FillCities()
    {
        _city.BeginUpdate();
        _city.Items.Clear();
        _city.Items.AddRange([.. _catalog.Municipalities.Where(m => m.Pref == (string?)_pref.SelectedItem)]);
        _city.EndUpdate();
        ShowArea();
    }

    private void ShowArea(string? note = null)
    {
        _area.ForeColor = SystemColors.ControlText;
        var text = _city.SelectedItem is Municipality m
            ? $"気象庁の区域: {m.Area}"
            : "「自動で取得」を押すか、都道府県と市区町村を選んでください。";
        _area.Text = note is null ? text : $"{text}\n{note}";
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
            Select(found);
            ShowArea(location.AccuracyMeters > 3000
                ? $"位置の誤差が約{location.AccuracyMeters / 1000:0}kmあります。市区町村が正しいか確認してください。"
                : "取得しました。違う場合は一覧から選び直してください。");
        }
        catch (LocationUnavailableException e)
        {
            if (IsDisposed) return;
            _area.ForeColor = Color.Firebrick;
            _area.Text = e.Message;
        }
        finally
        {
            if (!IsDisposed) _locate.Enabled = true;
        }
    }

    private void Accept()
    {
        if (_city.SelectedItem is not Municipality m)
        {
            _area.ForeColor = Color.Firebrick;
            _area.Text = "現在地の都道府県と市区町村を選んでください。";
            _pref.Focus();
            return;
        }
        var result = _original with
        {
            Pref = m.Pref,
            Municipality = m.Name,
            NotifyScale = SelectedValue<int>(_scale),
            NotifyAllEew = _allEew.Checked,
            PlaySound = _sound.Checked,
            StripSize = SelectedValue<StripSize>(_size),
            StripPosition = SelectedValue<StripPosition>(_position),
        };
        Saved?.Invoke(result, _startup.Checked);
        Close();
    }
}
