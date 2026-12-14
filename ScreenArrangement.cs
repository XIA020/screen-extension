using System;
using System.Drawing;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using TabletDisplay;

public static class ScreenArrangement
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct PixelRect { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out PixelRect value, int size);

    internal static string DisplayForPhysicalRect(Rectangle frame, IEnumerable<KeyValuePair<string, Rectangle>> layout)
    {
        string result = null;
        long area = 0;
        foreach (var display in layout)
        {
            var overlap = Rectangle.Intersect(frame, display.Value);
            long candidate = (long)overlap.Width * overlap.Height;
            if (candidate <= area) continue;
            area = candidate;
            result = display.Key;
        }
        return result;
    }

    internal static string PhysicalWindowDisplay(IntPtr window, IEnumerable<KeyValuePair<string, Rectangle>> layout)
    {
        PixelRect frame;
        if (DwmGetWindowAttribute(window, 9, out frame, 16) != 0 ||
            frame.Right <= frame.Left || frame.Bottom <= frame.Top) return Screen.FromHandle(window).DeviceName;
        return DisplayForPhysicalRect(Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom), layout);
    }

    private delegate bool WindowEnumerator(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowEnumerator callback, IntPtr state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after,
        int x, int y, int width, int height, uint flags);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    private static extern int GetWindowCloaked(IntPtr window, int attribute, out int cloaked, int size);

    private static Rectangle VisibleFrame(IntPtr window)
    {
        if (!IsWindowVisible(window) || IsIconic(window)) return Rectangle.Empty;
        int cloaked;
        if (GetWindowCloaked(window, 14, out cloaked, 4) == 0 && cloaked != 0) return Rectangle.Empty;
        PixelRect frame;
        return DwmGetWindowAttribute(window, 9, out frame, 16) == 0
            ? Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom) : Rectangle.Empty;
    }

    internal static bool ShouldRecoverWindow(Rectangle physicalFrame,
        IEnumerable<KeyValuePair<string, Rectangle>> desktop, ISet<string> removedSources)
    {
        if (physicalFrame.IsEmpty || removedSources == null || removedSources.Count == 0) return false;
        string display = DisplayForPhysicalRect(physicalFrame, desktop);
        return !string.IsNullOrEmpty(display) && removedSources.Contains(display);
    }

    internal static Action PrepareWindowRecovery(DisplayPaths.DesktopLayout layout, DisplayPaths.DesktopTarget[] targets)
    {
        var removed = new HashSet<string>(targets.Select(target => target.SourceName), StringComparer.OrdinalIgnoreCase);
        var desktop = layout.Sources.Select(source => new KeyValuePair<string, Rectangle>(source.Name,
            new Rectangle(source.X, source.Y, source.Width, source.Height))).ToArray();
        var windows = new List<IntPtr>();
        EnumWindows((window, ignored) =>
        {
            var physical = VisibleFrame(window);
            if (ShouldRecoverWindow(physical, desktop, removed)) windows.Add(window);
            return true;
        }, IntPtr.Zero);
        return () =>
        {
            // Let Windows move windows first. Rescue only the ones still outside every live monitor.
            if (windows.Count == 0) return;
            System.Threading.Thread.Sleep(350);
            RecoverWindows(windows);
        };
    }

    private static void RecoverWindows(IEnumerable<IntPtr> windows)
    {
        var primary = Screen.PrimaryScreen;
        if (primary == null) return;
        var work = primary.WorkingArea;
        Rectangle[] visible;
        try
        {
            visible = DisplayPaths.ReadDesktopLayout(true).Sources.Select(source =>
                new Rectangle(source.X, source.Y, source.Width, source.Height)).ToArray();
        }
        catch (System.ComponentModel.Win32Exception) { return; }
        if (!visible.Any(bounds => bounds.Contains(0, 0))) return;
        foreach (var window in windows)
        {
            var frame = VisibleFrame(window);
            if (frame.IsEmpty || visible.Any(bounds => bounds.IntersectsWith(frame))) continue;
            // Moving a maximized window may be ignored. Prefer the OS placement for those windows.
            if (IsZoomed(window)) continue;
            const uint noSize = 1, noZOrder = 4, noActivate = 0x10, asyncWindowPos = 0x4000;
            SetWindowPos(window, IntPtr.Zero, work.Left + 16, work.Top + 16, 0, 0,
                noSize | noZOrder | noActivate | asyncWindowPos);
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 220, CharSet = CharSet.Unicode)]
    internal struct DisplayMode
    {
        [FieldOffset(68)] public ushort Size;
        [FieldOffset(72)] public uint Fields;
        [FieldOffset(76)] public int X;
        [FieldOffset(80)] public int Y;
        [FieldOffset(168)] public int BitsPerPixel;
        [FieldOffset(172)] public int Width;
        [FieldOffset(176)] public int Height;
        [FieldOffset(184)] public int Frequency;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettings(string device, int mode, ref DisplayMode settings);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string device, ref DisplayMode settings,
        IntPtr window, uint flags, IntPtr parameters);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "ChangeDisplaySettingsExW")]
    private static extern int CommitDisplaySettings(string device, IntPtr settings,
        IntPtr window, uint flags, IntPtr parameters);

    private static IEnumerable<DisplayMode> AvailableModes(string display)
    {
        for (int index = 0; ; index++)
        {
            var mode = new DisplayMode { Size = 220 };
            if (!EnumDisplaySettings(display, index, ref mode)) yield break;
            if (mode.Width > 0 && mode.Height > 0 && mode.BitsPerPixel >= 32) yield return mode;
        }
    }

    public sealed class Resolution
    {
        public Size Size;
        public int[] Rates;
    }

    public static Resolution[] Resolutions(string display)
    {
        return AvailableModes(display).GroupBy(mode => new Size(mode.Width, mode.Height))
            .OrderByDescending(group => (long)group.Key.Width * group.Key.Height).ThenByDescending(group => group.Key.Width)
            .Select(group => new Resolution {
                Size = group.Key,
                Rates = group.Select(mode => mode.Frequency).Where(rate => rate > 1).Distinct().OrderBy(rate => rate).ToArray()
            }).ToArray();
    }

    public static int SetResolution(string display, int width, int height, int? refreshRate)
    {
        string ignored;
        return SetResolution(display, width, height, refreshRate, out ignored);
    }

    internal static int SetResolution(string display, int width, int height, int? refreshRate, out string diagnostic)
    {
        var attempts = new List<string>();
        int result = SetResolutionCore(width, height, refreshRate, () => ReadCurrentMode(display),
            AvailableModes(display), () =>
            {
                var primary = Screen.PrimaryScreen;
                return primary == null ? Rectangle.Empty : Read(primary.DeviceName);
            },
            (mode, flags) => ChangeDisplaySettingsEx(display, ref mode, IntPtr.Zero, flags, IntPtr.Zero),
            () => CommitDisplaySettings(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero),
            DisplayPaths.Invalidate, attempts.Add);
        diagnostic = string.Join(",", attempts);
        return result;
    }

    private static DisplayMode? ReadCurrentMode(string display)
    {
        var mode = new DisplayMode { Size = 220 };
        return EnumDisplaySettings(display, -1, ref mode) ? (DisplayMode?)mode : null;
    }

    internal static int SetResolutionCore(int width, int height, int? refreshRate,
        Func<DisplayMode?> readCurrent, IEnumerable<DisplayMode> modes, Func<Rectangle> readPrimary,
        Func<DisplayMode, uint, int> change, Func<int> commit, Action invalidate, Action<string> record)
    {
        const int badMode = -2, failed = -1;
        const uint updateRegistry = 1, test = 2, noReset = 0x10000000, position = 0x20;
        const uint modeFields = 0x00040000 | 0x00080000 | 0x00100000 | 0x00400000;
        Func<DisplayMode?, bool> matches = mode => mode.HasValue &&
            mode.Value.Width == width && mode.Value.Height == height &&
            (!refreshRate.HasValue || mode.Value.Frequency == refreshRate.Value);
        var initial = readCurrent();
        if (!initial.HasValue)
        {
            record("current=unavailable");
            return badMode;
        }
        if (matches(initial)) return 0;

        var current = initial.Value;
        bool hasPosition = (current.Fields & position) != 0 || current.X != 0 || current.Y != 0;
        var target = new Rectangle(current.X, current.Y, width, height);
        if (hasPosition)
        {
            var primary = readPrimary();
            if (primary.Width > 0 && primary.Height > 0 && target.IntersectsWith(primary))
            {
                if ((long)current.X + current.Width <= primary.Left) target.X = primary.Left - width;
                else if ((long)current.Y + current.Height <= primary.Top) target.Y = primary.Top - height;
            }
        }

        int result = badMode;
        Func<string, int, bool> verify = (stage, code) =>
        {
            record(stage + "=" + code);
            if (code == 0 && matches(readCurrent()))
            {
                invalidate();
                return true;
            }
            if (code == 0) record(stage + "_readback=mismatch");
            result = code == 0 ? failed : code;
            return false;
        };
        long preferredFrequency = current.Frequency >= 60 ? current.Frequency : 60;
        foreach (var candidate in modes.Where(mode => matches(mode))
            .OrderBy(mode => Math.Abs((long)mode.Frequency - preferredFrequency)))
        {
            var plain = candidate;
            plain.Fields &= modeFields;
            if (hasPosition)
            {
                var positioned = plain;
                positioned.Fields |= position;
                positioned.X = target.X;
                positioned.Y = target.Y;
                int testCode = change(positioned, test);
                record("test_position=" + testCode);
                if (testCode == 0)
                {
                    if (verify("registry", change(positioned, updateRegistry))) return 0;
                    int staged = change(positioned, updateRegistry | noReset);
                    record("stage=" + staged);
                    if (staged == 0 && verify("commit", commit())) return 0;
                    if (verify("dynamic_position", change(positioned, 0))) return 0;
                }
                else result = testCode;
            }
            int plainTest = change(plain, test);
            record("test_dynamic=" + plainTest);
            if (plainTest == 0)
            {
                if (verify("dynamic", change(plain, 0))) return 0;
            }
            else result = plainTest;
        }
        return result;
    }

    public static Rectangle Read(string device)
    {
        int ignored;
        return Read(device, out ignored);
    }

    public static Rectangle Read(string device, out int refreshRate)
    {
        refreshRate = 0;
        if (device == null) return Rectangle.Empty;
        var mode = new DisplayMode { Size = 220 };
        if (!EnumDisplaySettings(device, -1, ref mode)) return Rectangle.Empty;
        refreshRate = mode.Frequency > 1 ? mode.Frequency : 0;
        return new Rectangle(mode.X, mode.Y, mode.Width, mode.Height);
    }

    public static HashSet<string> MovableDisplays()
    {
        var devices = MonitorProbe.ExtendedVirtualDisplays("MttVDD");
        if (!File.Exists(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "managed.json")))
            devices = devices.Concat(MonitorProbe.ExtendedVirtualDisplays("Parsec"));
        return new HashSet<string>(devices, StringComparer.OrdinalIgnoreCase);
    }

    public static string FindExtendedDisplay()
    {
        string settings = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "managed.json");
        return MonitorProbe.FindExtendedVirtualDisplay(System.IO.File.Exists(settings) ? "MttVDD" : "Parsec");
    }

    public static bool Adjacent(Rectangle main, Rectangle extended)
    {
        return ((main.Left == extended.Right || main.Right == extended.Left) &&
                Math.Min(main.Bottom, extended.Bottom) > Math.Max(main.Top, extended.Top))
            || ((main.Top == extended.Bottom || main.Bottom == extended.Top) &&
                Math.Min(main.Right, extended.Right) > Math.Max(main.Left, extended.Left));
    }

    public static bool ValidLayout(Rectangle[] rectangles, int primary)
    {
        if (primary < 0) return false;
        var joined = new HashSet<int> { primary };
        for (int i = 0; i < rectangles.Length; i++)
            for (int j = i + 1; j < rectangles.Length; j++)
                if (rectangles[i].IntersectsWith(rectangles[j])) return false;
        for (int previous = 0; previous < joined.Count; )
        {
            previous = joined.Count;
            for (int index = 0; index < rectangles.Length; index++)
                if (!joined.Contains(index) && joined.Any(other => Adjacent(rectangles[other], rectangles[index])))
                    joined.Add(index);
        }
        return joined.Count == rectangles.Length;
    }

    public static bool PreservePositions(DisplayPaths.DesktopLayout previous, string added)
    {
        var current = DisplayPaths.ReadDesktopLayout(true);
        var rectangles = current.Sources.Select(source => {
            var old = previous.Sources.FirstOrDefault(item => item.Identity == source.Identity);
            return new Rectangle(old == null ? source.X : old.X, old == null ? source.Y : old.Y,
                source.Width, source.Height);
        }).ToArray();
        int primary = Array.FindIndex(current.Sources, source => source.Primary);
        if (primary < 0) return false;
        if (!ValidLayout(rectangles, primary))
        {
            int index = Array.FindIndex(current.Sources, source => !source.Primary && source.Name == added);
            if (index < 0) return false;
            var occupied = rectangles.Where((rectangle, i) => i != index).ToList();
            if (!ValidLayout(occupied.ToArray(), occupied.IndexOf(rectangles[primary]))) return false;
            var relocated = ParkIdleDisplay(rectangles[index], occupied);
            if (relocated.IsEmpty) return false;
            rectangles[index] = relocated;
        }
        var positions = new Dictionary<string, Tuple<int, int>>();
        for (int index = 0; index < current.Sources.Length; index++)
        {
            var source = current.Sources[index];
            var rectangle = rectangles[index];
            if (!source.Primary && (source.X != rectangle.X || source.Y != rectangle.Y))
                positions[source.Name] = Tuple.Create(rectangle.X, rectangle.Y);
        }
        return current.ApplyPositions(positions) == 0;
    }

    public static Rectangle ParkIdleDisplay(Rectangle idle, IList<Rectangle> occupied)
    {
        Rectangle best = Rectangle.Empty;
        double distance = double.PositiveInfinity;
        foreach (Rectangle anchor in occupied)
        {
            // Keeping an entire edge aligned is sufficient because each row is
            // also tried at the exterior edges of the existing desktop.
            foreach (Point point in new[] {
                new Point(anchor.Left - idle.Width, anchor.Top),
                new Point(anchor.Right, anchor.Top),
                new Point(anchor.Left, anchor.Top - idle.Height),
                new Point(anchor.Left, anchor.Bottom)
            })
            {
                var candidate = new Rectangle(point, idle.Size);
                if (Math.Abs((long)point.X) > 30000 || Math.Abs((long)point.Y) > 30000 ||
                    occupied.Any(other => other.IntersectsWith(candidate))) continue;
                double dx = (double)point.X - idle.X, dy = (double)point.Y - idle.Y;
                double score = dx * dx + dy * dy;
                if (score >= distance) continue;
                best = candidate;
                distance = score;
            }
        }
        return best;
    }
}

