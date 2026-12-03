using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

internal static class P1Checks
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private static int Main(string[] args)
    {
        Check(WindowsEnvironment.SupportLevel("x64", 26100, false) == "full" &&
              WindowsEnvironment.SupportsAudioFollow("x64", 26100), "Win11 24H2 enables audio follow");
        Check(WindowsEnvironment.SupportLevel("x64", 22631, false) == "basic" &&
              !WindowsEnvironment.SupportsAudioFollow("x64", 22631), "Win11 23H2 disables audio follow");
        Check(WindowsEnvironment.SupportLevel("x64", 19041, false) == "basic" &&
              WindowsEnvironment.SupportLevel("x64", 19045, false) == "basic" &&
              !WindowsEnvironment.SupportsAudioFollow("x64", 19045), "Win10 2004 and 22H2 default to basic with no audio follow");
        Check(WindowsEnvironment.SupportLevel("x64", 18362, false) == "blocked" &&
              WindowsEnvironment.SupportLevel("x64", 18362, true) == "experimental-basic",
              "Win10 1903 admission requires the experimental option");
        Check(WindowsEnvironment.SupportLevel("ARM64", 26100, true) == "blocked" &&
              WindowsEnvironment.SupportLevel("x86", 26100, true) == "blocked", "native ARM64 and x86 remain blocked");

        var layout = new Dictionary<string, Rectangle> {
            { "100%", new Rectangle(0, 0, 1920, 1080) }, { "150%", new Rectangle(1920, 0, 2560, 1440) },
            { "200%", new Rectangle(-3840, -300, 3840, 2160) }
        };
        Check(ScreenArrangement.DisplayForPhysicalRect(new Rectangle(1820, 50, 350, 600), layout) == "150%" &&
              ScreenArrangement.DisplayForPhysicalRect(new Rectangle(-500, 80, 550, 700), layout) == "200%" &&
              ScreenArrangement.DisplayForPhysicalRect(new Rectangle(40, 40, 500, 300), layout) == "100%",
              "mixed DPI overlap consistently uses physical coordinates");
        using (var called = new ManualResetEvent(false))
        {
            int count = 0;
            bool resumed = false;
            var recovery = new ControlPanel.TopologyRecovery(180, value => {
                resumed = value;
                Interlocked.Increment(ref count);
                called.Set();
            });
            recovery.Schedule(false);
            recovery.Schedule(true);
            recovery.Schedule(false);
            Check(called.WaitOne(2500) && count == 1 && resumed, "display events coalesce without losing resume signal");
            recovery.Schedule(false);
            recovery.Dispose();
            Thread.Sleep(260);
            Check(count == 1, "disposing topology scheduler cancels callback");
        }
        string file = Path.Combine(args[0], "fixture.log");
        File.WriteAllText(file, "Info: Found encoder NVENC private=secret-fixture\nError: encoder AMF failed C:\\Users\\private-user\n");
        string report = new JavaScriptSerializer().Serialize(DiagnosticReport.Collect(file, args[0], true, "coexist", 50989, 51089));
        Check(report.Contains("hostIsolation\":\"coexist") && report.Contains("supportLevel") &&
            report.Contains("50989") && report.Contains("NVENC") && report.Contains("AMF") &&
            !report.Contains("secret-fixture") && !report.Contains("private-user"), "diagnostic reports safe encoder/fallback, support and isolation");
        return 0;
    }
}
