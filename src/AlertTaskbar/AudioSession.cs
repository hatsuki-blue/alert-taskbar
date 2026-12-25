using System.Runtime.InteropServices;

namespace AlertTaskbar;

/// <summary>
/// Windows の音量ミキサーにある、このアプリだけの音量。0 やミュートにすると、パソコン全体の音量を上げても鳴らず、
/// アプリが音を出していない間はミキサーにも出てこないので、元に戻せなくなってしまう。
/// </summary>
internal static class AudioSession
{
    /// <summary>このアプリだけ音が消されていたら、元に戻す。</summary>
    /// <returns>消されていたら true。</returns>
    public static bool RestoreIfSilenced() => RestoreIfSilenced(Open());

    internal static bool RestoreIfSilenced(ISimpleAudioVolume volume)
    {
        Marshal.ThrowExceptionForHR(volume.GetMasterVolume(out var level));
        Marshal.ThrowExceptionForHR(volume.GetMute(out var isMuted));
        if (level > 0 && !isMuted) return false;
        if (level <= 0) Marshal.ThrowExceptionForHR(volume.SetMasterVolume(1, 0));
        if (isMuted) Marshal.ThrowExceptionForHR(volume.SetMute(false, 0));
        return true;
    }

    /// <summary>このアプリの音が聞こえる状態か。パソコン全体の音量と、このアプリだけの音量の両方を見る。</summary>
    public static bool IsAudible()
    {
        var master = Activate<IAudioEndpointVolume>();
        Marshal.ThrowExceptionForHR(master.GetMasterVolumeLevelScalar(out var masterLevel));
        Marshal.ThrowExceptionForHR(master.GetMute(out var isMasterMuted));
        if (masterLevel <= 0 || isMasterMuted) return false;
        var volume = Open();
        Marshal.ThrowExceptionForHR(volume.GetMasterVolume(out var level));
        Marshal.ThrowExceptionForHR(volume.GetMute(out var isMuted));
        return level > 0 && !isMuted;
    }

    /// <summary>既定の再生機器での、このアプリの音量。再生機器がなければ <see cref="COMException"/>。</summary>
    internal static ISimpleAudioVolume Open()
    {
        Marshal.ThrowExceptionForHR(Activate<IAudioSessionManager>().GetSimpleAudioVolume(0, 0, out var volume));
        return volume;
    }

    /// <summary>既定の再生機器の機能を1つ取り出す。</summary>
    private static T Activate<T>()
    {
        const int eRender = 0, eConsole = 0, CLSCTX_ALL = 0x17;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out var device));
        Marshal.ThrowExceptionForHR(device.Activate(typeof(T).GUID, CLSCTX_ALL, 0, out var result));
        return (T)result;
    }

    // 使わないメソッドも、呼び出し位置を合わせるために並べてある

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out nint devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(in Guid iid, int context, nint parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(nint notify);
        [PreserveSig] int UnregisterControlChangeNotify(nint notify);
        [PreserveSig] int GetChannelCount(out uint count);
        [PreserveSig] int SetMasterVolumeLevel(float decibels, nint context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, nint context);
        [PreserveSig] int GetMasterVolumeLevel(out float decibels);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float decibels, nint context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, nint context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float decibels);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, nint context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }

    [ComImport, Guid("BFA971F1-4D5E-40BB-935E-967039BFBEE4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager
    {
        [PreserveSig] int GetAudioSessionControl(nint sessionId, uint flags, out nint control);
        [PreserveSig] int GetSimpleAudioVolume(nint sessionId, uint flags, out ISimpleAudioVolume volume);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, nint context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool isMuted, nint context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool isMuted);
    }
}
