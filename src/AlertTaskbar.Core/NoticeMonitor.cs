namespace AlertTaskbar.Core;

public enum TsunamiChange
{
    /// <summary>新たに発表されたか、より重い発表に切り替わったか、予想される高さが上がった。</summary>
    Raised,
    /// <summary>より軽い発表に切り替わったが、まだ注意報以上が続いている。</summary>
    Lowered,
    /// <summary>注意報以上ではなくなった。</summary>
    Lifted,
}

/// <param name="Local">登録地点の近くの海岸への発表。なければ null。</param>
public sealed record TsunamiStatus(TsunamiReport Report, TsunamiArea? Local, bool IsDrill)
{
    public bool IsLocalInEffect => Local is { Grade: >= TsunamiGrade.Watch };
}

/// <summary>
/// 地震の震度と緊急地震速報のほかの情報 (津波、南海トラフ臨時情報など、揺れの報告) をまとめる。UIスレッドから呼ぶこと。
/// </summary>
public sealed class NoticeMonitor(CoastCatalog coasts, TimeProvider time)
{
    private static readonly TimeSpan FeltDisplayTime = TimeSpan.FromSeconds(90);

    private TsunamiReport? _tsunami, _drill;
    /// <summary>通知済みの内容。同じ発表が別の配信元から届いても、二重に通知しないために使う。</summary>
    private Level _notified;
    private Municipality? _home;
    private readonly Dictionary<SpecialKind, SpecialReport> _specials = [];
    private (FeltReport Report, long Timestamp)? _felt;

    public CoastCatalog Coasts => coasts;

    /// <summary>近くの海岸が対象外でも、津波警報・注意報を通知する。</summary>
    public bool NotifyAll { get; set; }

    public Municipality? Home
    {
        get => _home;
        set
        {
            if (_home == value) return;
            _home = value;
            // 発表中に現在地を登録・変更したときは、新しい場所について改めて判断する
            _notified = default;
            if (_tsunami is not null) NotifyTsunami(_tsunami, isDrill: false);
        }
    }

    public event Action? Changed;
    public event Action<TsunamiStatus, TsunamiChange>? TsunamiAlert;
    public event Action<SpecialReport>? SpecialAlert;

    /// <summary>発表中の津波警報・注意報。注意報以上がどこにも出ていなければ null。</summary>
    public TsunamiStatus? Tsunami =>
        _tsunami is { InEffect.Count: > 0 } real ? Status(real, isDrill: false)
        : _drill is { InEffect.Count: > 0 } drill ? Status(drill, isDrill: true)
        : null;

    /// <summary>最後に受け取った津波の発表の時刻。解除の発表も含む。</summary>
    public DateTimeOffset? TsunamiIssuedAt => _tsunami?.IssuedAt;

    /// <summary>注意が続いている臨時情報など。新しい順。</summary>
    public IReadOnlyList<SpecialReport> Specials =>
        [.. _specials.Values.Where(IsValid).OrderByDescending(s => s.IssuedAt)];

    /// <summary>今まさに集まっている揺れの報告。古くなったら null。</summary>
    public FeltReport? Felt =>
        _felt is { } f && f.Report.Confidence > 0 && time.GetElapsedTime(f.Timestamp) < FeltDisplayTime ? f.Report : null;

    private TsunamiStatus Status(TsunamiReport report, bool isDrill) => new(report, coasts.FindLocal(report, _home), isDrill);

    private bool IsValid(SpecialReport s) => !s.IsCancelled && time.GetUtcNow() - s.IssuedAt < s.Duration;

    public void Handle(FeedMessage message)
    {
        switch (message)
        {
            case TsunamiReport tsunami:
                // 同じ発表が複数の配信元から届く。遅れて届いた古い発表で上書きしない
                if (_tsunami is not null && tsunami.IssuedAt <= _tsunami.IssuedAt) return;
                _tsunami = tsunami;
                NotifyTsunami(tsunami, isDrill: false);
                break;
            case SpecialReport special:
                if (_specials.TryGetValue(special.Kind, out var known) && special.IssuedAt <= known.IssuedAt) return;
                _specials[special.Kind] = special;
                if (IsValid(special)) SpecialAlert?.Invoke(special);
                break;
            case FeltReport felt:
                // 起動時などに届いた過去の報告は使わない
                if (felt.ReceivedAt - felt.StartedAt > TimeSpan.FromMinutes(5)) return;
                _felt = (felt, time.GetTimestamp());
                break;
            default:
                return;
        }
        Changed?.Invoke();
    }

    public void HandleDrill(TsunamiReport report)
    {
        _drill = report;
        if (_tsunami is not { InEffect.Count: > 0 }) NotifyTsunami(report, isDrill: true);
        Changed?.Invoke();
    }

    public void ClearDrill()
    {
        if (_drill is null) return;
        _drill = null;
        Changed?.Invoke();
    }

    private void NotifyTsunami(TsunamiReport report, bool isDrill)
    {
        var status = Status(report, isDrill);
        var level = status is { IsLocalInEffect: true, Local: { } local } ? new Level(true, local.Grade, local.HeightMeters)
            : NotifyAll && report.Grade >= TsunamiGrade.Watch ? new Level(false, report.Grade, 0)
            : default;
        if (isDrill)
        {
            if (level.Grade > TsunamiGrade.None) TsunamiAlert?.Invoke(status, TsunamiChange.Raised);
            return;
        }

        var previous = _notified;
        _notified = level;
        if (FindChange(previous, level) is { } change) TsunamiAlert?.Invoke(status, change);
    }

    /// <summary>通知した発表の重さ。</summary>
    /// <param name="IsLocal">近くの海岸への発表か。ほかの地域への発表がどれだけ重くても、それより優先する。</param>
    /// <param name="Height">近くの海岸に予想される高さ (m)。</param>
    private readonly record struct Level(bool IsLocal, TsunamiGrade Grade, double Height);

    private static TsunamiChange? FindChange(Level previous, Level now)
    {
        if (now.IsLocal != previous.IsLocal) return now.IsLocal ? TsunamiChange.Raised : TsunamiChange.Lifted;
        if (now.Grade != previous.Grade)
            return now.Grade > previous.Grade ? TsunamiChange.Raised : now.Grade == TsunamiGrade.None ? TsunamiChange.Lifted : TsunamiChange.Lowered;
        // 同じ種類の発表のままでも、「5m」から「10m超」のように高くなったら改めて知らせる
        return now.Height > previous.Height ? TsunamiChange.Raised : null;
    }
}
