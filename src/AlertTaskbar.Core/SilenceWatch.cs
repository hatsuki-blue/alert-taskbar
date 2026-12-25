namespace AlertTaskbar.Core;

/// <summary>音が聞こえない状態 (音量 0 やミュート) から、聞こえる状態に戻った瞬間を見つける。</summary>
public sealed class SilenceWatch
{
    private bool _wasSilent;

    /// <param name="isAudible">今、音が聞こえる状態か。再生機器がないなどで分からなければ null。</param>
    /// <returns>聞こえない状態から戻ったところなら true。</returns>
    public bool Update(bool? isAudible)
    {
        // 分からない間は、直前の状態のまま待つ (再生機器をつなぎ替えている間など)
        if (isAudible is not { } audible) return false;
        var isRestored = audible && _wasSilent;
        _wasSilent = !audible;
        return isRestored;
    }

    public void Reset() => _wasSilent = false;
}
