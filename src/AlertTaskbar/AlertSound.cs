using System.Diagnostics;
using System.Runtime.InteropServices;
using AlertTaskbar.Core;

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

    private static readonly Lock Gate = new();
    /// <summary>鳴っている音の重さと、鳴り終わる時点。</summary>
    private static (int Level, long EndsAt) _playing;

    /// <summary>音量を確かめる間隔。音量を戻してから鳴るまでの遅れになる。</summary>
    private const int VolumeCheckInterval = 200;
    private static readonly SilenceWatch Silence = new();
    private static readonly System.Threading.Timer VolumeTimer = new(_ => CheckVolume());
    private static volatile bool _isRepeating;

    /// <summary>
    /// 現在地がこれから揺れるか、揺れている間は true にする。その間に音量を 0 から戻したら、警報の音をもう一度鳴らす。
    /// 警報の音は出たときと予想が強まったときにしか鳴らないので、音を消していた間に鳴り終わると、戻しても何も聞こえず気づけない。
    /// </summary>
    public static bool RepeatsEewWhenUnmuted
    {
        set
        {
            // 警報の表示を遅らせないよう、音量の確認が終わるのを待たない
            if (_isRepeating == value) return;
            _isRepeating = value;
            if (value) VolumeTimer.Change(0, Timeout.Infinite);
        }
    }

    private static void CheckVolume()
    {
        lock (Silence)
        {
            if (!_isRepeating)
            {
                Silence.Reset();
                return;
            }
            bool? isAudible = null;
            try
            {
                isAudible = AudioSession.IsAudible();
            }
            catch (Exception e) when (e is COMException or InvalidCastException)
            {
                // 再生機器がないなど。次にまた確かめる
            }
            if (Silence.Update(isAudible)) PlayEew();
            VolumeTimer.Change(VolumeCheckInterval, Timeout.Infinite);
        }
    }

    public static void PlayEew() => Play(EewWave, 3);
    public static void PlayTsunami() => Play(TsunamiWave, 2);
    public static void PlayQuake() => Play(QuakeWave, 1);

    /// <summary>
    /// Bluetooth 機器などは鳴り始めるまで時間がかかることがあるので、警報の表示を待たせないよう別スレッドで鳴らす。
    /// 再生機器がなくて失敗しても、画面の警報は続ける。
    /// </summary>
    /// <param name="level">音の重さ。新しい音を鳴らすと前の音は止まるので、重い音が鳴っている間は、軽い音を後に回す。</param>
    private static void Play(byte[] wave, int level) => Task.Run(async () =>
    {
        var length = TimeSpan.FromSeconds((wave.Length - 44) / 2.0 / SampleRate);
        while (true)
        {
            TimeSpan wait;
            lock (Gate)
            {
                var now = Stopwatch.GetTimestamp();
                wait = level < _playing.Level ? Stopwatch.GetElapsedTime(now, _playing.EndsAt) : TimeSpan.Zero;
                if (wait <= TimeSpan.Zero) _playing = (level, now + (long)(length.TotalSeconds * Stopwatch.Frequency));
            }
            if (wait <= TimeSpan.Zero) break;
            await Task.Delay(wait);
        }
        if (!NativeMethods.PlaySound(Marshal.UnsafeAddrOfPinnedArrayElement(wave, 0), 0,
                NativeMethods.SND_ASYNC | NativeMethods.SND_MEMORY | NativeMethods.SND_NODEFAULT))
            ErrorLog.Write("通知音を鳴らせませんでした");
        try
        {
            // 音を遅らせないよう、鳴らし始めてから確かめる
            lock (Silence)
            {
                if (!AudioSession.RestoreIfSilenced()) return;
                // 利用者が戻したのではないので、もう一度鳴らさない
                Silence.Reset();
            }
            ErrorLog.Write("音量ミキサーでこのアプリの音が消されていたため、元に戻しました");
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
