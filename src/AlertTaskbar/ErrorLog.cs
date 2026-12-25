namespace AlertTaskbar;

/// <summary>予期しないエラーを %APPDATA%\AlertTaskbar\error.log に残す。</summary>
internal static class ErrorLog
{
    private const long MaxBytes = 256 * 1024;

    public static string FilePath { get; } = Path.Combine(AppSettings.DirectoryPath, "error.log");

    public static void Write(object? error)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DirectoryPath);
            var file = new FileInfo(FilePath);
            if (file.Exists && file.Length > MaxBytes) file.Delete();
            File.AppendAllText(FilePath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz} {error}\n\n");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 記録できなくても本体の動作は止めない
        }
    }
}
