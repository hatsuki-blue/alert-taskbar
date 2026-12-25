using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AlertTaskbar.Core;
using Microsoft.Win32;

namespace AlertTaskbar;

/// <summary>値は設定ファイルに保存されるので変えないこと。</summary>
internal enum StripPosition
{
    /// <summary>時計の左隣に自動で置く。</summary>
    Auto = 0,
    Left = 1,
    Hidden = 2,
    /// <summary>ドラッグで決めた位置。</summary>
    Custom = 3,
}

/// <summary>帯をタスクバーに付ける方法。値は設定ファイルに保存されるので変えないこと。</summary>
internal enum StripHost
{
    /// <summary>タスクバーに組み込む。うまく表示できなければ、自動で重ねる方式にする。</summary>
    Auto = 0,
    /// <summary>タスクバーの上に重ねる。</summary>
    Overlay = 1,
}

/// <summary>帯の横幅。高さはどれもタスクバーに収める。値は設定ファイルに保存されるので変えないこと。</summary>
internal enum StripSize
{
    /// <summary>地図なし。</summary>
    Small = 0,
    Standard = 1,
    Large = 2,
}

/// <param name="FromRight">タスクバーの右端からの距離なら true、左端からなら false。</param>
/// <param name="Distance">端までの距離 (96dpi 換算)。</param>
internal sealed record StripPlacement(StripPosition Position, bool FromRight = false, double Distance = 0);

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
    /// <summary>座標で指定した現在地。市区町村で選んだときは null で、その代表点を使う。</summary>
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public int NotifyScale { get; init; } = 30;
    public bool NotifyAllEew { get; init; }
    public bool NotifyForecast { get; init; }
    public bool PlaySound { get; init; } = true;
    public bool ShowEewPopup { get; init; } = true;
    public bool ShowQuakePopup { get; init; } = true;
    public bool ShowTsunamiPopup { get; init; } = true;
    /// <summary>南海トラフ地震臨時情報と、北海道・三陸沖後発地震注意情報。</summary>
    public bool ShowSpecialPopup { get; init; } = true;
    /// <summary>P2P地震情報の利用者による揺れの報告を帯に出す。</summary>
    public bool ShowFeltReports { get; init; } = true;
    /// <summary>AXIS のアクセストークン。この Windows の利用者にしか読めないように暗号化してある。未登録なら空。</summary>
    public string ProtectedAxisToken { get; init; } = "";
    /// <summary>AXIS のトークンの更新を最後に試した時刻。更新は1日1回までに抑える。</summary>
    public DateTimeOffset? AxisRefreshTriedAt { get; init; }
    /// <summary>すでに知らせた臨時情報。1週間続くので、起動するたびに知らせないようにする。</summary>
    public IReadOnlyList<string> SeenSpecials { get; init; } = [];
    public StripSize StripSize { get; init; } = StripSize.Large;
    public StripHost StripHost { get; init; }
    /// <summary>帯の地図の倍率 (ホイールで変える)。</summary>
    public double StripMapZoom { get; init; } = 1;
    public StripPosition StripPosition { get; init; }
    public bool StripFromRight { get; init; }
    public double StripDistance { get; init; }

    /// <summary>1.0.0 にあった「位置の微調整」。読み込み時にドラッグ位置へ置き換える。</summary>
    [JsonPropertyName("StripOffset"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int LegacyStripOffset { get; init; }

    /// <summary>1.2.0 にあった、地図を表示するかどうかの設定。</summary>
    [JsonPropertyName("ShowStripMap"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyShowStripMap { get; init; }

    [JsonIgnore]
    public GeoPoint? Point
    {
        get => Latitude is { } lat && Longitude is { } lon ? new GeoPoint(lat, lon) : null;
        init => (Latitude, Longitude) = (value?.Lat, value?.Lon);
    }

    [JsonIgnore]
    public string AxisToken
    {
        get
        {
            try
            {
                return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(ProtectedAxisToken), null, DataProtectionScope.CurrentUser));
            }
            catch (Exception e) when (e is CryptographicException or FormatException)
            {
                // 未登録か、別のパソコンから設定ファイルを写したとき
                return "";
            }
        }
        init => ProtectedAxisToken = value.Length == 0 ? ""
            : Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    }

    [JsonIgnore]
    public StripPlacement Placement
    {
        get => new(StripPosition, StripFromRight, StripDistance);
        init => (StripPosition, StripFromRight, StripDistance) = (value.Position, value.FromRight, value.Distance);
    }

    public static AppSettings Load()
    {
        // 起動時は、ウイルス対策ソフトなどがファイルを使っていて読めないことがある。
        // 読めないまま始めると、登録した現在地がなくなり、次の保存で元の設定も上書きしてしまう
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                return Parse(File.ReadAllText(FilePath));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && File.Exists(FilePath))
            {
                Thread.Sleep(200);
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
                // 初めての起動か、ファイルが壊れている
                break;
            }
        }
        return new AppSettings();
    }

    private static AppSettings Parse(string json)
    {
        var settings = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
        if (settings is { LegacyStripOffset: > 0 and var offset, StripPosition: StripPosition.Left })
            settings = settings with { Placement = new StripPlacement(StripPosition.Custom, FromRight: false, offset) };
        if (settings.LegacyShowStripMap == false) settings = settings with { StripSize = StripSize.Small };
        return settings with { LegacyStripOffset = 0, LegacyShowStripMap = null };
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        // 書き込み中に電源が落ちても設定が壊れないよう、別名で書いてから置き換える
        var temporary = FilePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(temporary, FilePath, overwrite: true);
    }

    /// <summary>
    /// ZIP を展開せずに開くと、一時的な場所に取り出されて動く。そこはあとで消えるので、次の Windows の起動時に自動で始められない。
    /// </summary>
    public static bool IsRunningFromTemporaryFolder { get; } = new[]
    {
        // 環境変数では「C:\Users\ABCDEF~1」のような短い書き方のことがあるので、既定の場所とも比べる
        Path.GetTempPath(), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Temp") + Path.DirectorySeparatorChar,
    }.Any(folder => Environment.ProcessPath?.StartsWith(folder, StringComparison.OrdinalIgnoreCase) == true);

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
