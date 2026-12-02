using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

public static class WindowsEnvironment
{
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OsVersion
    {
        public int Size, Major, Minor, Build, Platform;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string ServicePack;
    }

    [DllImport("ntdll.dll")]
    private static extern int RtlGetVersion(ref OsVersion version);

    public static string ArchitectureName(ushort nativeMachine)
    {
        switch (nativeMachine)
        {
            case 0x8664: return "x64";
            case 0x014c: return "x86";
            case 0xaa64: return "ARM64";
            default: return "unknown";
        }
    }

    public static string NativeArchitecture()
    {
        try
        {
            using (var process = Process.GetCurrentProcess())
            {
                ushort processMachine, nativeMachine;
                if (IsWow64Process2(process.Handle, out processMachine, out nativeMachine))
                    return ArchitectureName(nativeMachine);
            }
        }
        catch (EntryPointNotFoundException) { }
        return "unknown";
    }

    public static int Build()
    {
        var version = new OsVersion { Size = Marshal.SizeOf(typeof(OsVersion)) };
        return RtlGetVersion(ref version) == 0 ? version.Build : 0;
    }
}
