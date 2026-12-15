using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using TabletDisplay;
using System.Threading;
using System.Web.Script.Serialization;
using Ccd = TabletDisplay.DisplayPaths;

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

    private static Ccd.DisplayPath CcdPath(uint id, uint flags, uint sourceMode, uint targetMode)
    {
        return new Ccd.DisplayPath {
            Source = new Ccd.Source { Adapter = 1, Id = id, Mode = sourceMode },
            Target = new Ccd.Target { Adapter = 1, Id = id, Mode = targetMode },
            Flags = flags
        };
    }

    private static Ccd.DesktopLayout CcdLayout(Ccd.Mode[] modes, params Ccd.DisplayPath[] paths)
    {
        return new Ccd.DesktopLayout(paths, modes, source => @"\\.\DISPLAY" + source.Id,
            target => new Ccd.TargetName {
                FriendlyName = target.Id == 1 ? "VMware SVGA" : "VDD by MTT",
                DevicePath = "monitor-fixture-" + target.Id
            }, target => null);
    }

    private static void CheckCcdModeIndexes()
    {
        var modes = new[] {
            new Ccd.Mode { Type = 2, TargetWidth = 1024, TargetHeight = 519 },
            new Ccd.Mode { Type = 1, Adapter = 1, Id = 1, Width = 1024, Height = 519 },
            new Ccd.Mode { Type = 2, TargetWidth = 1920, TargetHeight = 1080 },
            new Ccd.Mode { Type = 1, Adapter = 1, Id = 2, Width = 1920, Height = 1080, X = 1024 }
        };
        var main = CcdPath(1, 0x1, 0x1ffff, 0xffff);
        var secondary = CcdPath(2, 0x1, 0x3ffff, 0x2ffff);
        var paths = new[] { main, secondary };
        var layout = CcdLayout(modes, paths);
        var primary = layout.Sources.Single(source => source.Name == @"\\.\DISPLAY1");
        Check(layout.Sources.Length == 2 && primary.Primary && primary.Width == 1024 && primary.Height == 519,
            "CCD A: VMware packed indexes without VirtualPath identify both sources and the 1024x519 primary");
        var primaryTarget = layout.Targets.Single(target => target.TargetId == 1);
        var virtualTarget = layout.Targets.Single(target => target.TargetId == 2);
        Check(Ccd.TargetIndex(main, modes) == 0 && Ccd.TargetIndex(secondary, modes) == 2 &&
            primaryTarget.PrimarySource && virtualTarget.Mtt && !virtualTarget.PrimarySource,
            "CCD A: packed target indexes resolve and only the physical target uses the primary source");
        Check(Ccd.RemovableOrphanedTargets(layout, false, null).SequenceEqual(new[] { virtualTarget }),
            "CCD A: orphan cleanup selects only the independent MTT target");
        Check(Ccd.CanDisableTarget(new[] { main }, modes, secondary) &&
            !Ccd.CanDisableTarget(new[] { secondary }, modes, main),
            "CCD A: disable permits the MTT target and protects the sole primary");
        Check(paths[0].Source.Mode == 0x1ffff && paths[0].Target.Mode == 0xffff &&
            paths[1].Source.Mode == 0x3ffff && paths[1].Target.Mode == 0x2ffff,
            "CCD A: parsing preserves raw mode fields for SetDisplayConfig");

        var virtualMain = CcdPath(1, 0x9, 0x1ffff, 0xffff);
        var cloneOne = CcdPath(2, 0x9, 0xffff0002, 0x2ffff);
        var cloneTwo = CcdPath(3, 0x9, 0xffff0002, 0x2ffff);
        layout = CcdLayout(modes, virtualMain, cloneOne, cloneTwo);
        Check(Ccd.SourceIndex(virtualMain, modes) == 1 && Ccd.TargetIndex(virtualMain, modes) == 0 &&
            layout.Sources.Single().Primary && layout.Targets.Single(target => target.TargetId == 1).PrimarySource,
            "CCD B: VirtualPath reads and validates packed source and target indexes");
        Check(Ccd.SourceIndex(cloneOne, modes) == uint.MaxValue &&
            layout.Targets.Where(target => target.TargetId != 1)
                .All(target => target.CloneGroup == "group:2" && !target.PrimarySource),
            "CCD B: VirtualPath sentinel still groups clones without a source mode");
        var wrongVirtual = CcdPath(1, 0x9, 0xffff, 0x1ffff);
        Check(Ccd.SourceIndex(wrongVirtual, modes) == uint.MaxValue && Ccd.TargetIndex(wrongVirtual, modes) == uint.MaxValue,
            "CCD B: packed entries of the wrong mode type are rejected");

        var legacy = CcdPath(1, 0x1, 1, 0);
        layout = CcdLayout(modes, legacy);
        Check(Ccd.SourceIndex(legacy, modes) == 1 && Ccd.TargetIndex(legacy, modes) == 0 &&
            layout.Sources.Single().Primary && layout.Targets.Single().PrimarySource,
            "CCD C: ordinary nonvirtual source and target indexes resolve directly");
        var wrongLegacy = CcdPath(1, 0x1, 2, 1);
        var sourceFirst = new[] { modes[1], modes[0], modes[2] };
        Check(Ccd.SourceIndex(wrongLegacy, sourceFirst) == uint.MaxValue &&
            Ccd.TargetIndex(wrongLegacy, modes) == uint.MaxValue &&
            CcdLayout(sourceFirst, wrongLegacy).Sources.Length == 0,
            "CCD C: wrong-type small indexes do not shift to the valid mode at index zero");
        var desktopImage = CcdPath(1, 0x1, 0x1ffff, 2);
        var imageModes = new[] { modes[0], modes[1], new Ccd.Mode { Type = 3 } };
        Check(Ccd.TargetIndex(desktopImage, imageModes) == 0,
            "CCD C: a desktop-image entry permits the packed target index fallback");

        var wrongTypeFirst = new[] { new Ccd.Mode { Type = 3 }, modes[1] };
        foreach (uint invalid in new uint[] { 0xffffffff, 0xffff0000, 0x0000ffff, 0x0009ffff })
        {
            var path = CcdPath(1, 0x1, invalid, invalid);
            layout = CcdLayout(wrongTypeFirst, path);
            Check(Ccd.SourceIndex(path, wrongTypeFirst) == uint.MaxValue &&
                Ccd.TargetIndex(path, wrongTypeFirst) == uint.MaxValue &&
                layout.Sources.Length == 0 && !layout.Targets.Single().PrimarySource &&
                !Ccd.CanDisableTarget(new Ccd.DisplayPath[0], wrongTypeFirst, path),
                "CCD D: invalid mode 0x" + invalid.ToString("X8") + " adds no source or primary");
        }
    }

    private static Ccd.DesktopLayout DualPhysicalWithOrphansLayout(uint pathFlags, bool packed)
    {
        var modes = new[] {
            new Ccd.Mode { Type = 2, TargetWidth = 1920, TargetHeight = 1080, VSyncNumerator = 60000, VSyncDenominator = 1000 },
            new Ccd.Mode { Type = 1, Adapter = 1, Id = 1, Width = 1920, Height = 1080, X = 0, Y = 0 },
            new Ccd.Mode { Type = 2, TargetWidth = 2560, TargetHeight = 1440, VSyncNumerator = 144000, VSyncDenominator = 1000 },
            new Ccd.Mode { Type = 1, Adapter = 1, Id = 2, Width = 2560, Height = 1440, X = 1920, Y = 0 },
            new Ccd.Mode { Type = 2, TargetWidth = 1920, TargetHeight = 1080, VSyncNumerator = 60000, VSyncDenominator = 1000 },
            new Ccd.Mode { Type = 1, Adapter = 1, Id = 10, Width = 1920, Height = 1080, X = 4480, Y = 0 },
            new Ccd.Mode { Type = 2, TargetWidth = 1920, TargetHeight = 1080, VSyncNumerator = 60000, VSyncDenominator = 1000 },
            new Ccd.Mode { Type = 1, Adapter = 1, Id = 11, Width = 1920, Height = 1080, X = 6400, Y = 0 }
        };
        Func<uint, uint> enc = idx => packed ? ((idx << 16) | 0xffffu) : idx;
        var paths = new[] {
            CcdPath(1, pathFlags, enc(1), enc(0)),
            CcdPath(2, pathFlags, enc(3), enc(2)),
            CcdPath(10, pathFlags, enc(5), enc(4)),
            CcdPath(11, pathFlags, enc(7), enc(6))
        };
        return new Ccd.DesktopLayout(paths, modes, source => @"\\.\DISPLAY" + source.Id,
            target => new Ccd.TargetName {
                FriendlyName = target.Id == 1 ? "Main Physical" : target.Id == 2 ? "Secondary Physical" : "VDD by MTT",
                DevicePath = target.Id <= 2 ? ("physical-monitor-" + target.Id) : ("mtt-monitor-" + target.Id)
            }, target => null);
    }

    private static void CheckApplyPositionsFallback()
    {
        const uint Active = 1, SetVirtual = 0x8000, Validate = 0x40, Apply = 0x80;
        var layout = new Ccd.DesktopLayout(
            new[] {
                CcdPath(1, Active, 0x1ffff, 0xffff),
                CcdPath(2, Active, 0x3ffff, 0x2ffff)
            },
            new[] {
                new Ccd.Mode { Type = 2, TargetWidth = 2560, TargetHeight = 1600 },
                new Ccd.Mode { Type = 1, Adapter = 1, Id = 1, Width = 2560, Height = 1600, X = 0, Y = 0 },
                new Ccd.Mode { Type = 2, TargetWidth = 1920, TargetHeight = 1080 },
                new Ccd.Mode { Type = 1, Adapter = 1, Id = 2, Width = 1920, Height = 1080, X = 2560, Y = 0 }
            },
            s => @"\\.\DISPLAY" + s.Id,
            t => new Ccd.TargetName { FriendlyName = t.Id == 2 ? "VDD by MTT" : "Physical 1", DevicePath = "dev-" + t.Id },
            t => null);
        uint appliedFlags = 0;
        Ccd.Mode[] appliedModes = null;
        int result = layout.ApplyPositionsCore(
            new Dictionary<string, Tuple<int, int>> { { @"\\.\DISPLAY2", Tuple.Create(320, 1600) } },
            (pathCount, paths, modeCount, modes, flags) => {
                if ((flags & SetVirtual) != 0) return 87;
                if ((flags & Apply) != 0)
                {
                    appliedFlags = flags;
                    appliedModes = modes;
                }
                return (flags & Validate) != 0 || (flags & Apply) != 0 ? 0 : 87;
            },
            () => { });
        Check(result == 0 && (appliedFlags & SetVirtual) == 0 && appliedModes != null &&
            appliedModes[3].X == 320 && appliedModes[3].Y == 1600,
            "ApplyPositionsCore unpacks to standard CCD when SetVirtual returns Win32 87");
    }

    private static void CheckOrphanRemovalPhysicalSafety()
    {
        const uint Active = 1, VirtualPath = 8, Validate = 0x40, Apply = 0x80, SaveToDatabase = 0x200, AllowChanges = 0x400, SetVirtual = 0x8000;

        // 1. Standard GPU topology: physical primary + physical secondary + 2 orphaned MTT displays
        var stdLayout = DualPhysicalWithOrphansLayout(Active | VirtualPath, true);
        var stdOrphans = Ccd.RemovableOrphanedTargets(stdLayout, false, null);
        Check(stdOrphans.Length == 2 &&
            stdOrphans.All(t => t.Mtt && (t.TargetId == 10 || t.TargetId == 11)) &&
            stdLayout.Targets.Count(t => !t.Mtt && !t.OtherVirtual) == 2,
            "Dual-physical: only the 2 MTT virtual targets are selected, both physical displays excluded");

        var stdKeys = new HashSet<string>(stdOrphans.Select(t => t.Key), StringComparer.Ordinal);
        uint appliedFlags = 0;
        Ccd.DisplayPath[] appliedPaths = null;
        Ccd.Mode[] appliedModes = null;
        int stdValidateCalls = 0, stdApplyCalls = 0;
        bool stdRemoved = stdLayout.RemoveTargetsCore(stdKeys, () => true,
            (pathCount, paths, modeCount, modes, flags) => {
                if ((flags & Validate) != 0) stdValidateCalls++;
                if ((flags & Apply) != 0)
                {
                    stdApplyCalls++;
                    appliedFlags = flags;
                    appliedPaths = paths;
                    appliedModes = modes;
                }
                return 0;
            },
            () => DualPhysicalWithOrphansLayout(Active | VirtualPath, true),
            () => { });
        Check(stdRemoved && stdValidateCalls == 1 && stdApplyCalls == 1 &&
            (appliedFlags & AllowChanges) == 0 && (appliedFlags & SaveToDatabase) != 0 &&
            appliedPaths.Length == 2 &&
            appliedPaths.Any(p => p.Target.Id == 1 && (p.Flags & Active) != 0) &&
            appliedPaths.Any(p => p.Target.Id == 2 && (p.Flags & Active) != 0) &&
            appliedModes[3].X == 1920 && appliedModes[3].Y == 0 && appliedModes[3].Width == 2560 && appliedModes[3].Height == 1440 &&
            appliedModes[2].VSyncNumerator == 144000,
            "Dual-physical standard GPU: exact mode succeeds without AllowChanges and preserves physical secondary position/resolution/Hz");

        // 2. VMware SVGA topology (Flags=0x1 with packed 0x1FFFF/0xFFFF): exact fails with 87, normalized VirtualPath succeeds without AllowChanges
        var vmwareLayout = DualPhysicalWithOrphansLayout(Active, true);
        var vmwareKeys = new HashSet<string>(Ccd.RemovableOrphanedTargets(vmwareLayout, false, null).Select(t => t.Key), StringComparer.Ordinal);
        var vmwareAfter = new Ccd.DesktopLayout(
            new[] { CcdPath(1, Active | VirtualPath, 0x1ffff, 0xffff), CcdPath(2, Active | VirtualPath, 0x3ffff, 0x2ffff) },
            new[] {
                new Ccd.Mode { Type = 2, TargetWidth = 1920, TargetHeight = 1080 },
                new Ccd.Mode { Type = 1, Adapter = 1, Id = 1, Width = 1920, Height = 1080, X = 0, Y = 0 },
                new Ccd.Mode { Type = 2, TargetWidth = 2560, TargetHeight = 1440 },
                new Ccd.Mode { Type = 1, Adapter = 1, Id = 2, Width = 2560, Height = 1440, X = 1920, Y = 0 }
            },
            s => @"\\.\DISPLAY" + s.Id,
            t => new Ccd.TargetName { FriendlyName = "Physical " + t.Id, DevicePath = "physical-" + t.Id },
            t => null);
        appliedFlags = 0;
        appliedPaths = null;
        int vmwareValidateCalls = 0;
        bool vmwareNormRemoved = vmwareLayout.RemoveTargetsCore(vmwareKeys, () => true,
            (pathCount, paths, modeCount, modes, flags) => {
                if ((flags & Validate) != 0)
                {
                    vmwareValidateCalls++;
                    // Reject SetVirtual when any path lacks VirtualPath flag and AllowChanges is off
                    if ((flags & SetVirtual) != 0 && (flags & AllowChanges) == 0 && paths.Any(p => (p.Flags & VirtualPath) == 0))
                        return 87;
                }
                if ((flags & Apply) != 0) { appliedFlags = flags; appliedPaths = paths; }
                return 0;
            },
            () => vmwareAfter,
            () => { });
        Check(vmwareNormRemoved && vmwareValidateCalls == 2 && (appliedFlags & AllowChanges) == 0 &&
            appliedPaths.Length == 2 && appliedPaths.All(p => (p.Flags & (Active | VirtualPath)) == (Active | VirtualPath)) &&
            appliedPaths.Any(p => p.Target.Id == 1) && appliedPaths.Any(p => p.Target.Id == 2),
            "Dual-physical VMware SVGA: VirtualPath normalization resolves Win32 87 without AllowChanges while keeping both physical displays");

        // 3. VMware / strict driver where all non-AllowChanges validate calls return 87 -> protected AllowChanges fallback succeeds
        appliedFlags = 0;
        appliedPaths = null;
        appliedModes = null;
        bool vmwareFallbackRemoved = vmwareLayout.RemoveTargetsCore(vmwareKeys, () => true,
            (pathCount, paths, modeCount, modes, flags) => {
                if ((flags & Validate) != 0 && (flags & AllowChanges) == 0) return 87;
                if ((flags & Apply) != 0) { appliedFlags = flags; appliedPaths = paths; appliedModes = modes; }
                return 0;
            },
            () => vmwareAfter,
            () => { });
        Check(vmwareFallbackRemoved && (appliedFlags & AllowChanges) != 0 &&
            appliedPaths.Length == 2 && appliedPaths.Any(p => p.Target.Id == 1) && appliedPaths.Any(p => p.Target.Id == 2) &&
            appliedModes != null && appliedModes[3].X == 1920 && appliedModes[3].Width == 2560 && appliedModes[3].Height == 1440,
            "Dual-physical fallback: AllowChanges keeps exact modes and both physical displays intact");

        // 4. Hard guard: passing a physical secondary key is rejected before SetDisplayConfig
        int blockedCalls = 0;
        bool rejectedPhysical = false;
        try
        {
            var physicalSecondaryKey = stdLayout.Targets.Single(t => t.TargetId == 2).Key;
            stdLayout.RemoveTargetsCore(new HashSet<string>(new[] { physicalSecondaryKey }, StringComparer.Ordinal),
                () => true, (a, b, c, d, e) => { blockedCalls++; return 0; }, () => vmwareAfter, () => { });
        }
        catch (InvalidOperationException) { rejectedPhysical = true; }
        Check(rejectedPhysical && blockedCalls == 0,
            "Dual-physical hard guard: refuses removal key targeting physical secondary before SetDisplayConfig");

        // 5. Post-apply physical-display disappearance guard triggers restore and throws
        var missingSecondaryAfter = new Ccd.DesktopLayout(
            new[] { CcdPath(1, Active | VirtualPath, 0x1ffff, 0xffff) },
            new[] {
                new Ccd.Mode { Type = 2, TargetWidth = 1920, TargetHeight = 1080 },
                new Ccd.Mode { Type = 1, Adapter = 1, Id = 1, Width = 1920, Height = 1080, X = 0, Y = 0 }
            },
            s => @"\\.\DISPLAY" + s.Id,
            t => new Ccd.TargetName { FriendlyName = "Physical 1", DevicePath = "physical-1" },
            t => null);
        int restorePathCount = 0;
        bool abortedOnMissingPhysical = false;
        try
        {
            vmwareLayout.RemoveTargetsCore(vmwareKeys, () => true,
                (pathCount, paths, modeCount, modes, flags) => {
                    if ((flags & Validate) != 0 && (flags & AllowChanges) == 0) return 87;
                    if ((flags & Apply) != 0 && pathCount == 4) restorePathCount = (int)pathCount;
                    return 0;
                },
                () => missingSecondaryAfter,
                () => { });
        }
        catch (InvalidOperationException) { abortedOnMissingPhysical = true; }
        Check(abortedOnMissingPhysical && restorePathCount == 4,
            "Dual-physical post-apply guard: detects missing physical secondary and attempts original topology restore");

        // 6. Window recovery boundary: never moves windows located on physical primary or physical secondary
        var desktopRects = new[] {
            new KeyValuePair<string, Rectangle>(@"\\.\DISPLAY1", new Rectangle(0, 0, 1920, 1080)),
            new KeyValuePair<string, Rectangle>(@"\\.\DISPLAY2", new Rectangle(1920, 0, 2560, 1440)),
            new KeyValuePair<string, Rectangle>(@"\\.\DISPLAY10", new Rectangle(4480, 0, 1920, 1080))
        };
        var removedSources = new HashSet<string>(new[] { @"\\.\DISPLAY10" }, StringComparer.OrdinalIgnoreCase);
        Check(!ScreenArrangement.ShouldRecoverWindow(new Rectangle(100, 100, 800, 600), desktopRects, removedSources) &&
            !ScreenArrangement.ShouldRecoverWindow(new Rectangle(2100, 100, 1200, 800), desktopRects, removedSources) &&
            ScreenArrangement.ShouldRecoverWindow(new Rectangle(4600, 100, 800, 600), desktopRects, removedSources),
            "Window recovery boundary: rescues only removed virtual display windows, never physical secondary windows");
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

    private static void CheckEnableVirtualStandardFallback()
    {
        var main = new Ccd.DisplayPath {
            Flags = 9, Source = new Ccd.Source { Adapter = 10, Id = 1, Mode = 0x0001ffff },
            Target = new Ccd.Target { Adapter = 10, Id = 20, Mode = 2, RefreshNumerator = 120, RefreshDenominator = 1 }
        };
        var secondary = new Ccd.DisplayPath {
            Flags = 1, Source = new Ccd.Source { Adapter = 10, Id = 2, Mode = 3 },
            Target = new Ccd.Target { Adapter = 10, Id = 21, Mode = 4 }
        };
        var mtt = new Ccd.DisplayPath {
            Flags = 8, Source = new Ccd.Source { Adapter = 11, Id = 2 },
            Target = new Ccd.Target { Adapter = 11, Id = 256, Available = 1 }
        };
        var virtualModes = new[] {
            new Ccd.Mode { Type = 2, Adapter = 10, Id = 20, VSyncNumerator = 120, VSyncDenominator = 1 },
            new Ccd.Mode { Type = 1, Adapter = 10, Id = 1, Width = 2560, Height = 1600 },
            new Ccd.Mode { Type = 3 },
            new Ccd.Mode { Type = 1, Adapter = 10, Id = 2, X = 2560, Width = 1920, Height = 1080 },
            new Ccd.Mode { Type = 2, Adapter = 10, Id = 21 }
        };
        var standardMain = main;
        standardMain.Flags = 1; standardMain.Source.Mode = 1; standardMain.Target.Mode = 0;
        var standardSecondary = secondary;
        standardSecondary.Source.Mode = 2; standardSecondary.Target.Mode = 3;
        var standardMtt = mtt;
        standardMtt.Flags = 0; standardMtt.Source.Id = 4;
        var original = new[] { standardMain, standardSecondary };
        var standardModes = virtualModes.Where(mode => mode.Type != 3).ToArray();
        var other = standardMtt;
        other.Target.Id = 257;
        foreach (bool loseSecondary in new[] { false, true })
        {
            var current = original;
            var calls = new List<uint>();
            Ccd.ReadConfig query = (uint flags, out Ccd.Mode[] modes) => {
                modes = standardModes;
                if (flags == 1) return new[] { other, standardMtt };
                if (flags == 2) return current;
                throw new Exception("Fallback must query standard CCD.");
            };
            Func<uint, Ccd.DisplayPath[], uint, Ccd.Mode[], uint, int> setConfig = (count, paths, modeCount, modes, flags) => {
                calls.Add(flags);
                if (flags == 0x8460)
                    return paths[0].Flags == 9 && modes.Any(mode => mode.Type == 3) ? 87 : 1;
                if (flags == 0xa0)
                {
                    current = paths;
                    return 0;
                }
                if ((flags != 0x460 && flags != 0x4a0) || count != 3 || modeCount != 4 ||
                    !paths.Take(2).SequenceEqual(original) || !modes.SequenceEqual(standardModes) ||
                    paths[2].Target.Id != 256 || paths[2].Source.Id != 4 || paths[2].Flags != 1 ||
                    paths[2].Source.Mode != uint.MaxValue || paths[2].Target.Mode != uint.MaxValue)
                    return 87;
                if (flags == 0x4a0)
                    current = loseSecondary ? new[] { paths[0], paths[2] } : paths;
                return 0;
            };
            string display = null;
            try
            {
                display = Ccd.EnableVirtualCore(new[] { main, secondary }, virtualModes, mtt, query, setConfig,
                    source => source.Id == 4 ? "DISPLAY4" : null, () => {});
                if (loseSecondary) throw new Exception("Missing physical secondary was accepted.");
            }
            catch (InvalidOperationException)
            {
                if (!loseSecondary) throw;
            }
            Check(loseSecondary ? calls.SequenceEqual(new uint[] { 0x8460, 0x460, 0x4a0, 0xa0 }) &&
                current.SequenceEqual(original) : calls.SequenceEqual(new uint[] { 0x8460, 0x460, 0x4a0 }) &&
                display == "DISPLAY4" && current.Take(2).SequenceEqual(original),
                loseSecondary ? "standard CCD fallback restores physical secondary after unexpected path loss" :
                    "Win32 87 falls back to standard CCD and preserves both physical paths and 2560x1600@120 Hz");
        }

        var activeMtt = CcdPath(256, 1, 5, 6);
        var disableModes = virtualModes.Concat(new[] {
            new Ccd.Mode { Type = 1, Adapter = 1, Id = 256, X = -1280, Width = 1280, Height = 720 },
            new Ccd.Mode { Type = 2, Adapter = 1, Id = 256 }
        }).ToArray();
        Func<Ccd.Target, Ccd.TargetName> name = target => new Ccd.TargetName {
            FriendlyName = target.Id == 256 ? "VDD by MTT" : "Physical monitor"
        };
        var beforeDisable = new Ccd.DesktopLayout(new[] { main, secondary, activeMtt }, disableModes,
            source => "DISPLAY" + source.Id, name, target => null);
        var afterDisable = new Ccd.DesktopLayout(original, standardModes, source => "DISPLAY" + source.Id,
            name, target => null);
        var disableKey = beforeDisable.Targets.Single(target => target.Mtt).Key;
        bool standardDisableApplied = false;
        bool disabled = beforeDisable.RemoveTargetsCore(new HashSet<string> { disableKey }, () => true,
            (count, paths, modeCount, modes, flags) => {
                if ((flags & 0x8000) != 0) return 87;
                if ((flags & 0x200) != 0 || count != 2 || !paths.SequenceEqual(original) ||
                    modes.Any(mode => mode.Type == 3) || modes[2].Width != 1920 || modes[2].X != 2560)
                    return 87;
                standardDisableApplied = (flags & 0x80) != 0;
                return 0;
            }, () => afterDisable, () => {}, persist: false);
        Check(disabled && standardDisableApplied, "temporary disable unpacks CCD indexes and drops DESKTOP_IMAGE while retaining both physical targets");
    }

    private static void CheckResolutionApply(Point initialPosition, Point expectedPosition,
        uint[] expectedCalls, Func<uint, bool, int> response, int commitCode, bool commitChangesMode,
        bool success, string message)
    {
        var current = new ScreenArrangement.DisplayMode {
            Fields = 0x20, X = initialPosition.X, Y = initialPosition.Y, Width = 800, Height = 600, Frequency = 30
        };
        var candidate = new ScreenArrangement.DisplayMode { Width = 1920, Height = 1080, Frequency = 60 };
        var calls = new List<uint>();
        var diagnostics = new List<string>();
        int invalidations = 0;
        int result = ScreenArrangement.SetResolutionCore(1920, 1080, 60, () => current, new[] { candidate },
            () => new Rectangle(0, 0, 2560, 1440), (mode, flags) =>
            {
                bool positioned = (mode.Fields & 0x20) != 0;
                if (positioned && new Point(mode.X, mode.Y) != expectedPosition)
                    throw new InvalidOperationException("Unexpected resolution placement");
                calls.Add(positioned ? flags | 0x20 : flags);
                int code = response(flags, positioned);
                if (code == 0 && (flags == 1 || flags == 0) && success && !commitChangesMode)
                    current = mode;
                return code;
            }, () =>
            {
                calls.Add(uint.MaxValue);
                if (commitChangesMode) current = candidate;
                return commitCode;
            }, () => invalidations++, diagnostics.Add);
        Check(calls.SequenceEqual(expectedCalls) && (success ? result == 0 : result != 0) &&
            invalidations == (success ? 1 : 0) &&
            (success || diagnostics.Any(entry => entry.EndsWith("_readback=mismatch"))), message);
    }

    private static void CheckResolutionFallbacks()
    {
        var right = new Point(2560, 0);
        Func<uint, bool, int> registry = (flags, positioned) => flags == 1 && !positioned ? -1 : 0;
        CheckResolutionApply(right, right, new uint[] { 0x22, 0x21 }, registry, -1, false, true,
            "CCD wake applies registry mode with current position when an unpositioned registry write would fail");
        CheckResolutionApply(right, right, new uint[] { 0x22, 0x21, 0x10000021, uint.MaxValue },
            (flags, positioned) => flags == 1 ? -1 : 0, 0, true, true,
            "resolution applies through staging and global commit after a failed direct registry write");
        CheckResolutionApply(right, right, new uint[] { 0x22, 0x21, 0x10000021, 0x20 },
            (flags, positioned) => flags == 1 || flags == 0x10000001 ? -1 : 0, -1, false, true,
            "resolution falls back to a positioned dynamic change when registry writes fail");
        CheckResolutionApply(right, right, new uint[] { 0x22, 2, 0 },
            (flags, positioned) => positioned ? -1 : 0, -1, false, true,
            "resolution tests and applies an unpositioned dynamic change after positioned test rejection");
        CheckResolutionApply(new Point(-800, 0), new Point(-1920, 0), new uint[] { 0x22, 0x21 },
            registry, -1, false, true, "resolution growth keeps the left edge adjacent to the primary display");
        CheckResolutionApply(new Point(0, -600), new Point(0, -1080), new uint[] { 0x22, 0x21 },
            registry, -1, false, true, "resolution growth keeps the upper display adjacent to the primary display");
        CheckResolutionApply(right, right, new uint[] { 0x22, 0x21, 0x10000021, uint.MaxValue, 0x20, 2, 0 },
            (flags, positioned) => 0, 0, false, false,
            "successful API returns without the requested readback exhaust fallbacks and do not invalidate");
    }

    private static int Main(string[] args)
    {
        CheckResolutionFallbacks();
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
        CheckCcdModeIndexes();
        CheckEnableVirtualStandardFallback();
        CheckApplyPositionsFallback();
        CheckOrphanRemovalPhysicalSafety();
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
