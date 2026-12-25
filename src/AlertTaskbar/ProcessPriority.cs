using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AlertTaskbar;

/// <summary>
/// ふだんは動かずに待っているアプリなので、Windows は省電力のために処理を遅らせることがある。
/// 警報の表示が遅れないよう、その対象から外す。待っている間の負荷は変わらない。
/// </summary>
internal static class ProcessPriority
{
    public static void PreferResponsiveness()
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            process.PriorityClass = ProcessPriorityClass.AboveNormal;

            const int ProcessPowerThrottling = 4;
            const uint EXECUTION_SPEED = 0x1, IGNORE_TIMER_RESOLUTION = 0x4;
            // 対象の項目を指定して値を 0 にすると、「省電力のために遅くしない」という意味になる
            var state = new NativeMethods.PROCESS_POWER_THROTTLING_STATE { Version = 1, ControlMask = EXECUTION_SPEED | IGNORE_TIMER_RESOLUTION };
            // Windows 10 では後者の項目がないので、使えるものだけを指定し直す
            if (NativeMethods.SetProcessInformation(process.Handle, ProcessPowerThrottling, state, Marshal.SizeOf(state))) return;
            state.ControlMask = EXECUTION_SPEED;
            NativeMethods.SetProcessInformation(process.Handle, ProcessPowerThrottling, state, Marshal.SizeOf(state));
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or EntryPointNotFoundException)
        {
            // 速くならないだけなので、そのまま続ける
        }
    }
}
