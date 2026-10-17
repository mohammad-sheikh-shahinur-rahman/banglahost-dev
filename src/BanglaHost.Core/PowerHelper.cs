using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace BanglaHost.Core;

/// <summary>
/// Power and Memory management helper for Eco / Battery Saver mode.
/// Detects AC vs Battery status on Windows without external dependencies,
/// and provides memory working set trimming to keep BanglaHost ultra-lightweight.
/// </summary>
public static class PowerHelper
{
    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus; // 0: Offline (battery), 1: Online (AC), 255: Unknown
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte Reserved1;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("psapi.dll")]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    /// <summary>
    /// Checks whether the machine is currently running on battery power.
    /// </summary>
    public static bool IsRunningOnBattery()
    {
        try
        {
            if (GetSystemPowerStatus(out var status))
            {
                return status.ACLineStatus == 0; // 0 = AC offline (running on battery)
            }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// Trims the process memory working set to minimum working pages.
    /// Typically drops BanglaHost memory usage to ~15-25MB when minimized to tray.
    /// </summary>
    public static void TrimWorkingSet()
    {
        try
        {
            using var proc = Process.GetCurrentProcess();
            EmptyWorkingSet(proc.Handle);
        }
        catch { }
    }
}
