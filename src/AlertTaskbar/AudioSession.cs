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

    /// <summary>既定の再生機器での、このアプリの音量。再生機器がなければ <see cref="COMException"/>。</summary>
    internal static ISimpleAudioVolume Open()
    {
        const int eRender = 0, eConsole = 0, CLSCTX_ALL = 0x17;
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        Marshal.ThrowExceptionForHR(enumerator.GetDefaultAudioEndpoint(eRender, eConsole, out var device));
        Marshal.ThrowExceptionForHR(device.Activate(typeof(IAudioSessionManager).GUID, CLSCTX_ALL, 0, out var manager));
        Marshal.ThrowExceptionForHR(((IAudioSessionManager)manager).GetSimpleAudioVolume(0, 0, out var volume));
        return volume;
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
