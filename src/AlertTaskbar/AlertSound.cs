using System.Runtime.InteropServices;

namespace AlertTaskbar;

/// <summary>
/// 通知音。放送局や携帯電話の緊急地震速報の音は使わず、独自の音をその場で合成する。
/// </summary>
internal static class AlertSound
{
    private const int SampleRate = 22050;

    private static readonly byte[] EewWave = CreateWave(
        [.. Enumerable.Repeat<(double, double)[]>([(988, 0.12), (1319, 0.12), (988, 0.12), (1319, 0.22), (0, 0.18)], 4).SelectMany(x => x)]);
    private static readonly byte[] QuakeWave = CreateWave([(784, 0.14), (0, 0.03), (1047, 0.32)]);

    private static readonly byte[] TsunamiWave = CreateWave(
        [.. Enumerable.Repeat<(double, double)[]>([(440, 0.45), (659, 0.45), (0, 0.15)], 4).SelectMany(x => x)]);

    public static void PlayTsunami() => Play(TsunamiWave);
    public static void PlayEew() => Play(EewWave);
    public static void PlayQuake() => Play(QuakeWave);

    /// <summary>
    /// Bluetooth 機器などは鳴り始めるまで時間がかかることがあるので、警報の表示を待たせないよう別スレッドで鳴らす。
    /// 再生機器がなくて失敗しても、画面の警報は続ける。
    /// </summary>
    private static void Play(byte[] wave) => Task.Run(() =>
    {
        if (!NativeMethods.PlaySound(Marshal.UnsafeAddrOfPinnedArrayElement(wave, 0), 0,
                NativeMethods.SND_ASYNC | NativeMethods.SND_MEMORY | NativeMethods.SND_NODEFAULT))
            ErrorLog.Write("通知音を鳴らせませんでした");
        try
        {
            // 音を遅らせないよう、鳴らし始めてから確かめる
            if (AudioSession.RestoreIfSilenced()) ErrorLog.Write("音量ミキサーでこのアプリの音が消されていたため、元に戻しました");
        }
        catch (Exception e) when (e is COMException or InvalidCastException)
        {
            // 再生機器がないなど。画面の警報は続ける
        }
    });

    private static byte[] CreateWave((double Frequency, double Seconds)[] notes)
    {
        var samples = new List<short>();
        foreach (var (frequency, seconds) in notes)
        {
            var count = (int)(SampleRate * seconds);
            for (var i = 0; i < count; i++)
            {
                var t = (double)i / SampleRate;
                // 音の出始めと終わりをなめらかにして「プツッ」という雑音を防ぐ
                var envelope = Math.Min(1, Math.Min(i, count - i) / (SampleRate * 0.008));
                var tone = Math.Sin(2 * Math.PI * frequency * t) + 0.35 * Math.Sin(4 * Math.PI * frequency * t);
                samples.Add((short)(tone / 1.35 * envelope * 0.6 * short.MaxValue));
            }
        }

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var bytes = samples.Count * 2;
        writer.Write("RIFF"u8);
        writer.Write(36 + bytes);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(bytes);
        foreach (var s in samples) writer.Write(s);
        writer.Flush();
        // 再生が終わるまで Windows が直接読み続けるので、メモリ上で動かないように固定しておく
        var pinned = GC.AllocateUninitializedArray<byte>((int)stream.Length, pinned: true);
        stream.ToArray().CopyTo(pinned, 0);
        return pinned;
    }
}
