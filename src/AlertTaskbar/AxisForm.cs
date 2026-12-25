using System.Diagnostics;
using AlertTaskbar.Core;

namespace AlertTaskbar;

/// <summary>AXIS の今の状態。</summary>
/// <param name="Headline">一目で分かる、短い結論。</param>
/// <param name="Detail">次に何が起きるか、何をすればよいか。</param>
internal sealed record AxisStatus(string Headline, string Detail, Color Color)
{
    public static readonly Color Good = Color.FromArgb(0x0B, 0x6A, 0x0B), Waiting = Color.FromArgb(0x8A, 0x4B, 0x00), Bad = Color.Firebrick;
}

/// <summary>緊急地震速報の追加の配信元 (AXIS) のアクセストークンを登録する画面。</summary>
internal sealed class AxisForm : Form
{
    private const string SiteUrl = "https://axis.prioris.jp/";

    private readonly TextBox _token = new() { Width = 380, UseSystemPasswordChar = true, PlaceholderText = "アクセストークンを貼り付け" };
    private readonly Label _headline = new() { AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 10, 3, 2) };
    /// <summary>状態が変わっても下のボタンが動かないよう、4行分の高さを確保する。</summary>
    private readonly Label _detail = new() { AutoSize = true, MinimumSize = new Size(380, 76), MaximumSize = new Size(380, 0), Margin = new Padding(3, 2, 3, 8) };
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 1000 };
    private readonly Func<AxisStatus> _getStatus;
    private bool _hasError;

    /// <summary>トークンが保存されたとき。削除されたときは空。</summary>
    public event Action<string>? Saved;

    public AxisForm(bool isRegistered, Func<AxisStatus> getStatus)
    {
        _getStatus = getStatus;
        SuspendLayout();
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Yu Gothic UI", 9.5f);
        Text = "追加の配信元（AXIS）";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        (MaximizeBox, MinimizeBox) = (false, false);
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(14);

        var open = CreateButton("AXIS のページを開く");
        var save = CreateButton("保存");
        var remove = CreateButton("登録を削除");
        var close = CreateButton("閉じる");
        remove.Enabled = isRegistered;
        open.Click += (_, _) => OpenSite();
        save.Click += (_, _) => Save(remove);
        remove.Click += (_, _) =>
        {
            Saved?.Invoke("");
            remove.Enabled = false;
            ShowStatus();
        };
        close.Click += (_, _) => Close();
        (AcceptButton, CancelButton) = (save, close);

        var layout = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.TopDown, WrapContents = false, Dock = DockStyle.Fill };
        layout.Controls.Add(CreateNote("任意の設定です。使わなくても、ほかの配信元で受信できます。\n\n" +
                                       "AXIS は、非商用なら無料で使える、登録制の緊急地震速報の配信サービスです。ほかの配信元が止まったときの備えになります。\n\n" +
                                       "1. AXIS のページで登録し（GitHub のアカウントが必要です）、チャンネルから「eew」を選びます。\n2. アクセストークンを発行して、下の欄に貼り付けます。"));
        layout.Controls.Add(open);
        layout.Controls.Add(_token);
        _headline.Font = new Font(Font.FontFamily, 11.5f, FontStyle.Bold);
        layout.Controls.Add(_headline);
        layout.Controls.Add(_detail);
        layout.Controls.Add(CreateNote("1つのトークンを同時に使えるのは2台までです。ほかの人に渡さず、使う人がそれぞれ登録してください。\n" +
                                       "トークンはこのパソコンの中に暗号化して保存し、AXIS への接続にだけ使います。"));
        var buttons = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0, 6, 0, 0) };
        buttons.Controls.AddRange([save, remove, close]);
        layout.Controls.Add(buttons);
        Controls.Add(layout);

        _token.TextChanged += (_, _) => _hasError = false;
        _timer.Tick += (_, _) => ShowStatus();
        _timer.Start();
        ShowStatus();
        ResumeLayout(true);
    }

    private static Button CreateButton(string text) => new() { Text = text, AutoSize = true, Padding = new Padding(8, 3, 8, 3) };

    private static Label CreateNote(string text) => new() { Text = text, AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(3, 3, 3, 8) };

    private void ShowStatus()
    {
        if (!_hasError) Show(_getStatus());
    }

    private void Show(AxisStatus status) => (_headline.Text, _headline.ForeColor, _detail.Text) = (status.Headline, status.Color, status.Detail);

    private void Save(Button remove)
    {
        var token = AxisToken.Clean(_token.Text);
        var problem = _token.Text.Trim().Length == 0 ? "アクセストークンを貼り付けてください。"
            : token.Length == 0 ? "アクセストークンの形ではありません。全体をコピーできているか確認してください。"
            : AxisToken.ExpiresAt(token) < DateTimeOffset.UtcNow ? "このトークンは期限が切れています。AXIS のページで発行し直してください。"
            : null;
        if (problem is not null)
        {
            _hasError = true;
            Show(new AxisStatus("保存できませんでした", problem, AxisStatus.Bad));
            return;
        }
        Saved?.Invoke(token);
        _token.Clear();
        remove.Enabled = true;
        ShowStatus();
    }

    private static void OpenSite()
    {
        try
        {
            using var _ = Process.Start(new ProcessStartInfo(SiteUrl) { UseShellExecute = true });
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ErrorLog.Write(e);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _timer.Dispose();
        base.Dispose(disposing);
    }
}
