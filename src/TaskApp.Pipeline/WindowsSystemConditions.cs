using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TaskApp.Pipeline;

/// <summary>
/// Power and idle state from Win32: <c>GetSystemPowerStatus</c> (what WinForms' <c>SystemInformation.PowerStatus</c>
/// wraps, called directly so this net10.0 project needs no WinForms) and <c>GetLastInputInfo</c>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsSystemConditions : ISystemConditions
{
    public bool OnAcPower => GetSystemPowerStatus(out var s) && s.ACLineStatus == 1; // 0 battery, 255 unknown

    public TimeSpan IdleFor
    {
        get
        {
            var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
            // Both are 32-bit millisecond tick counts; unsigned subtraction handles the 49.7-day wrap.
            return TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.dwTime));
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

#pragma warning disable SYSLIB1054 // LibraryImport needs unsafe blocks; DllImport is fine for two calls
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
#pragma warning restore SYSLIB1054
}
