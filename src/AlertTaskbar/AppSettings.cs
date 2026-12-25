using System.Diagnostics;
using System.Text.Json;
using Microsoft.Win32;

namespace AlertTaskbar;

internal enum StripPosition { Right, Left, Hidden }

internal sealed record AppSettings
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "AlertTaskbar";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string DirectoryPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AlertTaskbar");

    private static string FilePath => Path.Combine(DirectoryPath, "settings.json");

    public string Pref { get; init; } = "";
    public string Municipality { get; init; } = "";
    public int NotifyScale { get; init; } = 30;
    public bool NotifyAllEew { get; init; }
    public bool PlaySound { get; init; } = true;
    public StripPosition StripPosition { get; init; } = StripPosition.Right;
    /// <summary>タスクバー上の表示位置の微調整 (右方向が正)。</summary>
    public int StripOffset { get; init; }

    public static AppSettings Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        // 書き込み中に電源が落ちても設定が壊れないよう、別名で書いてから置き換える
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temporary, FilePath, overwrite: true);
    }

    public static bool RunAtStartup
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(RunValue) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunValue, $"\"{Environment.ProcessPath}\"");
            else key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
    }

    public static bool IsTaskbarLight
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("SystemUsesLightTheme") is 1;
        }
    }
}
