using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using TabletDisplay;
using System.Threading;
using System.Web.Script.Serialization;

internal static class P1Checks
{
    private static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private static void CheckTargetTopology(JavaScriptSerializer json)
    {
        var main = new DisplayPaths.DesktopTarget {
            Key = "1:0", AdapterLuid = 1, TargetId = 0, PrimarySource = true,
            SourceName = @"\\.\DISPLAY1", CloneGroup = "position:0:0"
        };
        var first = new DisplayPaths.DesktopTarget {
            Key = "2:0", AdapterLuid = 2, TargetId = 0, Mtt = true,
            SourceName = @"\\.\DISPLAY2", DevicePath = "private-instance-fixture",
            CloneGroup = "group:5", Width = 2560, Height = 1440, RefreshHz = 119.88, HdrEnabled = true
        };
        var second = new DisplayPaths.DesktopTarget {
            Key = "2:1", AdapterLuid = 2, TargetId = 1, Mtt = true,
            SourceName = first.SourceName, CloneGroup = first.CloneGroup
        };
        var targets = new[] { main, first, second };
        var layout = new DisplayPaths.DesktopLayout(new DisplayPaths.DesktopSource[0], targets, "clone");
        DisplayPaths.NormalizeCloneGroups(targets);
        Check(layout.FindTarget(first.Key) == first && layout.FindTarget(second.Key) == second &&
            layout.FindTarget(first.DevicePath) == first && first.CloneGroup == second.CloneGroup,
            "shared virtual source preserves both target keys and legacy persisted identity");
        Check(DisplayPaths.WithoutTarget(targets, target => target.Key, first.Key).SequenceEqual(new[] {main, second}) &&
            DisplayPaths.WithoutTarget(targets, target => target.Key, second.Key).SequenceEqual(new[] {main, first}),
            "disabling either shared virtual target retains the other target and main");
        first.CloneGroup = main.CloneGroup = "position:0:0";
        first.SourceName = main.SourceName;
        second.CloneGroup = "position:1920:0";
        second.SourceName = @"\\.\DISPLAY3";
        DisplayPaths.NormalizeCloneGroups(targets);
        Check(first.CloneGroup == main.CloneGroup && second.CloneGroup == null &&
            layout.FindTarget(first.Key) != layout.FindTarget(second.Key),
            "main and virtual clone are identified while third screen remains extended");
        Check(DisplayPaths.WithoutTarget(targets, target => target.Key, second.Key)
            .All(target => target.CloneGroup == main.CloneGroup),
            "turning off third screen preserves main and virtual clone");
        string report = json.Serialize(DiagnosticReport.DescribeTargets(targets));
        Check(report.Contains("gdiSource") && report.Contains("cloneGroup\":1") &&
            report.Contains("adapterLuid") && report.Contains("targetId") && report.Contains("119.88") &&
            report.Contains("hdrEnabled\":true") && !report.Contains("private-instance-fixture"), "per-target report is redacted and retains Hz, HDR and clone group");
        var capture = DiagnosticReport.ParseCapture("Capture size: 1920x1080\nOffset: 0x0\nDesktop resolution [1920x1080]\n" +
            "Capture size: 1280x720\nOffset: 1920x0\nCapture format [DXGI_FORMAT_B8G8R8A8_UNORM]");
        var output = new DisplayPaths.DesktopLayout(new[] { new DisplayPaths.DesktopSource {
            Name = second.SourceName, X = 1920, Width = 1280, Height = 720
        }}, targets, "capture");
        string captureJson = json.Serialize(DiagnosticReport.DescribeCapture(2, output, capture.Bounds,
            capture.Backend, capture.Rebuilds, second, null, 1, 123456L));
        Check(capture.Backend == "WGC" && capture.Rebuilds == 1 &&
            captureJson.Contains("outputTargets\":[\"2:1\"]") && captureJson.Contains("hostGeneration\":123456"),
            "capture report resolves output, backend, observed rebuild and host process generation");
        Check(!ControlPanel.ShouldRestoreTarget(false, true, true, true) &&
            !ControlPanel.ShouldRestoreTarget(false, true, true, false),
            "display-only and duplicate events never restore targets");
        Check(ControlPanel.ShouldRestoreTarget(true, true, true, true) &&
            !ControlPanel.ShouldRestoreTarget(true, false, true, true) &&
            !ControlPanel.ShouldRestoreTarget(true, true, false, true),
            "resume restores only previously independent missing targets in occupied slots");
        var driver = new ControlPanel.TargetRecovery();
        driver.Remember(first.Key);
        Check(!driver.ObserveAvailability(true) && driver.Target == null,
            "available but disabled target is treated as a user topology change");
        driver.Remember(first.Key);
        var driverSlots = new[] { new ControlPanel.TargetRecovery(), driver };
        Check(ControlPanel.CanSkipTopologyRecovery(false, "same", "same", driverSlots),
            "an unchanged non-resume topology skips recovery when neither slot waits");
        driver.ObserveAvailability(false);
        Check(driver.Waiting && !ControlPanel.CanSkipTopologyRecovery(false, "same", "same", driverSlots),
            "an unavailable target bypasses the unchanged topology fast path on non-resume events");
        Check(!driver.ObserveAvailability(false) && driver.Target == first.Key && driver.ObserveAvailability(true) &&
            !driver.ObserveAvailability(true), "driver disconnect and return grants only one recovery attempt");
        first.CloneGroup = null;
        first.SourceName = @"\\.\DISPLAY2";
        Check(ControlPanel.CanCommitCapture(5, 5, first.Key, first.SourceName, first) &&
            ControlPanel.CanCommitCapture(5, 5, second.Key, second.SourceName, second) &&
            !ControlPanel.CanCommitCapture(5, 6, second.Key, second.SourceName, second) &&
            !ControlPanel.CanCommitCapture(5, 5, first.Key, second.SourceName, second),
            "independent sessions accept only matching target, source and topology generation");
    }

    private static void CheckProbe()
    {
        var cache = new DisplayPaths.TopologyCache();
        int calls = 0;
        Func<DisplayPaths.DesktopLayout> query = () => {
            calls++;
            return new DisplayPaths.DesktopLayout(new DisplayPaths.DesktopSource[0],
                new DisplayPaths.DesktopTarget[0], "same topology");
        };
        var first = cache.Read(1, 100, false, query);
        var cached = cache.Read(2, 100, false, query);
        var refreshed = cache.Read(3, 100, true, query);
        Check(first == cached && calls == 2 && first.Generation == refreshed.Generation,
            "polling reuses CCD snapshot and forced unchanged reads preserve its generation");
        cache.Invalidate();
        var next = cache.Read(4, 100, false, query);
        Check(calls == 3 && next.Generation > first.Generation, "display notifications invalidate cached generation");

        var gate = new object();
        using (var started = new ManualResetEvent(false))
        using (var finish = new ManualResetEvent(false))
        using (var committed = new ManualResetEvent(false))
        {
            bool commitOwnsLock = false;
            lock (gate)
            {
                ControlPanel.QueueCaptureProbe(gate, () => {
                    started.Set();
                    return finish.WaitOne(2500) ? 2 : -1;
                }, index => {
                    commitOwnsLock = index == 2 && Monitor.IsEntered(gate);
                    committed.Set();
                });
                Check(started.WaitOne(2500), "DXGI probe runs while another thread holds displayLifecycle");
                finish.Set();
                Check(!committed.WaitOne(50), "DXGI result waits for displayLifecycle before applying");
            }
            Check(committed.WaitOne(2500) && commitOwnsLock, "DXGI apply reacquires displayLifecycle");
        }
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
        CheckTargetTopology(new JavaScriptSerializer());
        CheckProbe();
        string file = Path.Combine(args[0], "fixture.log");
        File.WriteAllText(file, "Info: Found encoder NVENC private=secret-fixture\nError: encoder AMF failed C:\\Users\\private-user\n");
        string report = new JavaScriptSerializer().Serialize(DiagnosticReport.Collect(file, args[0], true, "coexist", 50989, 51089));
        Check(report.Contains("hostIsolation\":\"coexist") && report.Contains("supportLevel") &&
            report.Contains("50989") && report.Contains("NVENC") && report.Contains("AMF") &&
            !report.Contains("secret-fixture") && !report.Contains("private-user"), "diagnostic reports safe encoder/fallback, support and isolation");
        return 0;
    }
}
