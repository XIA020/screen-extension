using System;
using System.Diagnostics;
using System.IO;

internal static class VirtualAdapterTask
{
    private static int Main(string[] args)
    {
        if (args.Length == 2)
        {
            if ((args[0] != "enable" && args[0] != "disable") ||
                !System.Text.RegularExpressions.Regex.IsMatch(args[1], @"\AROOT\\MTTVDD\\[0-9A-F]{4}\z",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase)) return 2;
            try
            {
                using (var tool = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "pnputil.exe"),
                    "/" + args[0] + "-device \"" + args[1] + "\"") {
                        UseShellExecute = false, CreateNoWindow = true
                    }))
                {
                    tool.WaitForExit();
                    return tool.ExitCode;
                }
            }
            catch (System.ComponentModel.Win32Exception error) { return error.NativeErrorCode; }
        }
        return 2;
    }
}
