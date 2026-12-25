using AlertTaskbar.Core;

namespace AlertTaskbar;

internal static class Program
{
    public const string AppName = "地震速報タスクバー";

    /// <summary>引数 --ws, --api, --wolfx-ws, --wolfx-api, --jma, --axis で接続先を変更できる (開発・動作確認用)。</summary>
    [STAThread]
    private static void Main(string[] args)
    {
        using var mutex = new Mutex(initiallyOwned: true, @"Local\AlertTaskbar.SingleInstance", out var isFirst);
        // 常駐して警報を待つアプリなので、画面処理の一時的なエラーでは終了せず、記録して続ける
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ErrorLog.Write(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => ErrorLog.Write(e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => ErrorLog.Write(e.Exception);

        ProcessPriority.PreferResponsiveness();
        ApplicationConfiguration.Initialize();
        if (!isFirst)
        {
            MessageBox.Show("すでに起動しています。\n\n新しい版に入れ替えるときは、タスクバーの表示か通知領域のアイコンを右クリックして" +
                            "「終了」を選んでから、もう一度起動してください。", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        Application.Run(new TrayApp(
        [
            _ => new P2pQuakeClient(
                UriArgument(args, "--ws") ?? P2pQuakeClient.DefaultSocketUri,
                UriArgument(args, "--api") ?? P2pQuakeClient.DefaultApiBaseUri, TimeProvider.System),
            monitor => new WolfxClient(
                UriArgument(args, "--wolfx-ws") ?? WolfxClient.DefaultSocketUri,
                UriArgument(args, "--wolfx-api") ?? WolfxClient.DefaultApiBaseUri, monitor.HasReport, TimeProvider.System),
            monitor => new JmaClient(UriArgument(args, "--jma") ?? JmaClient.DefaultBaseUri, monitor.HasReport, TimeProvider.System),
        ], UriArgument(args, "--axis") ?? AxisClient.DefaultApiBaseUri));
    }

    private static Uri? UriArgument(string[] args, string name)
    {
        var index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? new Uri(args[index + 1]) : null;
    }
}
