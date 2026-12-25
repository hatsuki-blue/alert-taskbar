using AlertTaskbar.Core;

namespace AlertTaskbar.Tests;

public class SilenceWatchTests
{
    private readonly SilenceWatch _watch = new();

    [Fact]
    public void ReportsOnlyTheMomentTheSoundComesBack() =>
        Assert.Equal([false, false, false, true, false, false, true], new bool?[] { true, false, false, true, true, false, true }.Select(_watch.Update));

    [Fact]
    public void NoticesTheSoundWasOffFromTheBeginning() => Assert.Equal([false, true], new bool?[] { false, true }.Select(_watch.Update));

    [Fact]
    public void WaitsWhileTheStateIsUnknown() => Assert.Equal([false, false, true], new bool?[] { false, null, true }.Select(_watch.Update));

    [Fact]
    public void ForgetsWhenReset()
    {
        _watch.Update(false);
        _watch.Reset();
        Assert.False(_watch.Update(true));
    }
}
