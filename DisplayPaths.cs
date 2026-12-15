using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;

namespace TabletDisplay
{
    public static class DisplayPaths
    {
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct Source
        {
            public long Adapter;
            public uint Id, Mode, Status;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct Target
        {
            public long Adapter;
            public uint Id, Mode, Technology, Rotation, Scaling;
            public uint RefreshNumerator, RefreshDenominator, Scanline, Available, Status;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct DisplayPath
        {
            public Source Source;
            public Target Target;
            public uint Flags;
        }

        [StructLayout(LayoutKind.Explicit, Pack = 4, Size = 64)]
        internal struct Mode
        {
            [FieldOffset(0)] public uint Type;
            [FieldOffset(4)] public uint Id;
            [FieldOffset(8)] public long Adapter;
            // DISPLAYCONFIG_SOURCE_MODE overlays the union starting at offset 16.
            [FieldOffset(16)] public int Width;
            [FieldOffset(32)] public uint VSyncNumerator;
            [FieldOffset(36)] public uint VSyncDenominator;
            [FieldOffset(40)] public int TargetWidth;
            [FieldOffset(44)] public int TargetHeight;
            [FieldOffset(20)] public int Height;
            [FieldOffset(28)] public int X;
            [FieldOffset(32)] public int Y;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        internal struct Header
        {
            public uint Type, Size;
            public long Adapter;
            public uint Id;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        internal struct TargetName
        {
            public Header Header;
            public uint Flags, Technology;
            public ushort Manufacturer, Product;
            public uint Connector;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        private struct SourceName
        {
            public Header Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DisplayName;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
        private struct AdapterName
        {
            public Header Header;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
        }

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int GetAdapterName(ref AdapterName name);

        public static string AdapterPciModel(long adapter)
        {
            var value = new AdapterName { Header = new Header {
                Type = 4, Size = (uint)Marshal.SizeOf(typeof(AdapterName)), Adapter = adapter
            }};
            if (GetAdapterName(ref value) != 0 || value.DevicePath == null) return null;
            var match = System.Text.RegularExpressions.Regex.Match(value.DevicePath,
                @"VEN_([0-9a-f]{4})&DEV_([0-9a-f]{4})(?:&|#|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success ? (match.Groups[1].Value + ":" + match.Groups[2].Value).ToUpperInvariant() : null;
        }

        [DllImport("user32.dll")]
        private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);

        [DllImport("user32.dll")]
        private static extern int QueryDisplayConfig(uint flags, ref uint pathCount, [Out] DisplayPath[] paths,
            ref uint modeCount, [Out] Mode[] modes, IntPtr topology);

        [DllImport("user32.dll")]
        private static extern int SetDisplayConfig(uint pathCount, DisplayPath[] paths, uint modeCount, Mode[] modes, uint flags);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int GetTargetName(ref TargetName name);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int GetSourceName(ref SourceName name);

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct ColorInfo
        {
            public Header Header;
            public uint Flags, Encoding, BitsPerChannel;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct ColorInfo2
        {
            public ColorInfo Color;
            public uint Mode;
        }

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int GetColorInfo2(ref ColorInfo2 info);

        [DllImport("user32.dll", EntryPoint = "DisplayConfigGetDeviceInfo")]
        private static extern int GetColorInfo(ref ColorInfo info);

        private static bool? ReadHdr(Target target)
        {
            var color = new ColorInfo { Header = new Header {
                Type = 15, Size = (uint)Marshal.SizeOf(typeof(ColorInfo2)), Adapter = target.Adapter, Id = target.Id
            }};
            var current = new ColorInfo2 { Color = color };
            if (GetColorInfo2(ref current) == 0) return current.Mode == 2;
            color.Header.Type = 9;
            color.Header.Size = (uint)Marshal.SizeOf(typeof(ColorInfo));
            if (GetColorInfo(ref color) != 0) return null;
            // The legacy API cannot distinguish WCG from HDR when advanced color is enabled.
            return (color.Flags & 2) == 0 ? (bool?)false : null;
        }

        private const uint VirtualPath = 8, QueryVirtual = 16, SetVirtual = 0x8000;
        private static readonly object snapshotGate = new object();
        private static readonly TopologyCache topologyCache = new TopologyCache();
        private static readonly int[] availableCounts = new int[2];
        private static readonly long[] availableGenerations = { -1, -1 };
        private static readonly long[] availableTimes = new long[2];

        public static void Invalidate()
        {
            lock (snapshotGate) topologyCache.Invalidate();
        }

        internal sealed class TopologyCache
        {
            private DesktopLayout snapshot;
            private long lastRead;
            internal long Generation { get; private set; }

            internal void Invalidate()
            {
                snapshot = null;
                Generation++;
            }

            internal DesktopLayout Read(long now, long lifetime, bool refresh, Func<DesktopLayout> query)
            {
                if (!refresh && snapshot != null && now - lastRead < lifetime) return snapshot;
                var current = query();
                if (snapshot == null || snapshot.Revision != current.Revision) Generation++;
                current.Generation = Generation;
                lastRead = now;
                return snapshot = current;
            }
        }

        internal static uint SourceIndex(DisplayPath path, Mode[] modes)
        {
            return ResolveModeIndex(path.Flags, path.Source.Mode, modes, SourceMode);
        }

        internal static uint TargetIndex(DisplayPath path, Mode[] modes)
        {
            return ResolveModeIndex(path.Flags, path.Target.Mode, modes, TargetMode);
        }

        private static uint ResolveModeIndex(uint flags, uint rawMode, Mode[] modes, uint expectedType)
        {
            if ((flags & VirtualPath) == 0)
            {
                if (rawMode < modes.Length && modes[rawMode].Type == expectedType) return rawMode;
                // Some drivers pack virtual indexes without setting VirtualPath.
                if (rawMode == InvalidMode || !(rawMode >= 0x10000 ||
                    (rawMode & 0xffff) == InvalidVirtualIndex ||
                    (rawMode < modes.Length && modes[rawMode].Type == DesktopImageMode)))
                    return InvalidMode;
            }

            uint index = rawMode >> 16;
            return index != InvalidVirtualIndex && index < modes.Length && modes[index].Type == expectedType
                ? index : InvalidMode;
        }

        private static string TargetKey(Target target)
        {
            return target.Adapter.ToString("X16") + ":" + target.Id;
        }

        public sealed class DesktopTarget
        {
            public long AdapterLuid;
            public uint TargetId;
            public string Key, SourceName, CloneGroup;
            internal string DevicePath;
            public bool Mtt, OtherVirtual, PrimarySource;
            public int Width, Height;
            public double? RefreshHz;
            public bool? HdrEnabled;
        }

        private const int InsufficientBuffer = 122;
        private const uint Active = 1, AllPaths = 1, ActivePaths = 2, InvalidMode = uint.MaxValue;
        private const uint Supplied = 0x20, Validate = 0x40, Apply = 0x80, AllowChanges = 0x400;
        private const uint SaveToDatabase = 0x200, SourceMode = 1;
        private const uint TargetMode = 2, DesktopImageMode = 3, InvalidVirtualIndex = 0xffff;

        public sealed class DesktopSource
        {
            public string Name;
            public string Identity;
            public long AdapterLuid;
            public int X, Y, Width, Height;
            public bool Primary { get { return X == 0 && Y == 0; } }
        }

        public sealed class DesktopLayout
        {
            private readonly DisplayPath[] paths;
            private readonly Mode[] modes;
            private readonly Dictionary<string, List<uint>> sourceModes =
                new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);

            public DesktopSource[] Sources { get; private set; }
            public DesktopTarget[] Targets { get; private set; }
            public long Generation { get; internal set; }

            internal DesktopTarget FindTarget(string target)
            {
                if (string.IsNullOrEmpty(target)) return null;
                return Targets.SingleOrDefault(candidate => string.Equals(candidate.Key, target, StringComparison.OrdinalIgnoreCase)) ??
                    Unique(Targets.Where(candidate => string.Equals(candidate.DevicePath, target, StringComparison.OrdinalIgnoreCase)));
            }
            public string Revision { get; private set; }

            internal DesktopLayout(DesktopSource[] sources, DesktopTarget[] targets, string revision)
            {
                Sources = sources;
                Targets = targets;
                Revision = revision;
            }

            internal DesktopLayout()
            {
                paths = Read(ActivePaths, out modes);
                BuildLayout(DisplayName, ReadTargetName, ReadHdr);
            }

            internal DesktopLayout(DisplayPath[] paths, Mode[] modes, Func<Source, string> displayName,
                Func<Target, TargetName> readTargetName, Func<Target, bool?> readHdr)
            {
                this.paths = paths;
                this.modes = modes;
                BuildLayout(displayName, readTargetName, readHdr);
            }

            private void BuildLayout(Func<Source, string> displayName, Func<Target, TargetName> readTargetName,
                Func<Target, bool?> readHdr)
            {
                var sources = new List<DesktopSource>();
                var targets = new List<DesktopTarget>();
                foreach (var group in paths.GroupBy(path => Tuple.Create(path.Source.Adapter, path.Source.Id)))
                {
                    var first = group.First();
                    uint index = SourceIndex(first, modes);
                    bool hasSourceMode = index != InvalidMode;
                    var mode = hasSourceMode ? modes[index] : new Mode();
                    string name = displayName(first.Source);
                    if (hasSourceMode && !string.IsNullOrEmpty(name) && mode.Width > 0 && mode.Height > 0)
                    {
                        List<uint> indexes;
                        if (!sourceModes.TryGetValue(name, out indexes))
                            sourceModes.Add(name, indexes = new List<uint>());
                        indexes.Add(index);
                        string identity = string.Join(",", group.Select(path => TargetKey(path.Target))
                            .OrderBy(value => value, StringComparer.Ordinal));
                        sources.Add(new DesktopSource {
                            Name = name, Identity = mode.Adapter + ":" + mode.Id + ":" + identity,
                            AdapterLuid = mode.Adapter, X = mode.X, Y = mode.Y, Width = mode.Width, Height = mode.Height
                        });
                    }
                    foreach (var path in group)
                    {
                        var info = readTargetName(path.Target);
                        uint targetIndex = TargetIndex(path, modes);
                        bool hasMode = targetIndex != InvalidMode;
                        var targetMode = hasMode ? modes[targetIndex] : new Mode();
                        uint numerator = targetMode.VSyncDenominator == 0 ? path.Target.RefreshNumerator : targetMode.VSyncNumerator;
                        uint denominator = targetMode.VSyncDenominator == 0 ? path.Target.RefreshDenominator : targetMode.VSyncDenominator;
                        string clone = hasSourceMode ? "position:" + mode.X + ":" + mode.Y :
                            "source:" + first.Source.Adapter + ":" + first.Source.Id;
                        if ((path.Flags & VirtualPath) != 0)
                        {
                            uint cloneId = path.Source.Mode & 0xffff;
                            // Full source modes represent virtual clones by a shared desktop position.
                            clone = cloneId != InvalidVirtualIndex && (path.Source.Mode >> 16) == InvalidVirtualIndex
                                ? "group:" + cloneId : clone;
                        }
                        targets.Add(new DesktopTarget {
                            AdapterLuid = path.Target.Adapter, TargetId = path.Target.Id, Key = TargetKey(path.Target),
                            SourceName = name, CloneGroup = clone, DevicePath = info.DevicePath,
                            Mtt = string.Equals(info.FriendlyName, "VDD by MTT", StringComparison.OrdinalIgnoreCase),
                            OtherVirtual = IsOtherVirtual(info.DevicePath), PrimarySource = hasSourceMode && mode.X == 0 && mode.Y == 0,
                            Width = hasMode ? targetMode.TargetWidth : mode.Width,
                            Height = hasMode ? targetMode.TargetHeight : mode.Height,
                            RefreshHz = denominator == 0 ? (double?)null : (double)numerator / denominator,
                            HdrEnabled = readHdr(path.Target)
                        });
                    }
                }
                NormalizeCloneGroups(targets);
                Targets = targets.OrderBy(target => target.Key, StringComparer.Ordinal).ToArray();
                Sources = sources.GroupBy(source => Tuple.Create(source.X, source.Y)).Select(group => {
                    var source = group.First();
                    if (group.Count() > 1)
                    {
                        var aliases = group.Skip(1).Where(alias => alias.Name != source.Name).ToArray();
                        sourceModes[source.Name].AddRange(aliases.SelectMany(alias => sourceModes[alias.Name]));
                        source.Identity = string.Join("+", group.Select(alias => alias.Identity).OrderBy(key => key, StringComparer.Ordinal));
                    }
                    return source;
                }).OrderByDescending(source => source.Primary)
                    .ThenBy(source => source.Name, StringComparer.OrdinalIgnoreCase).ToArray();
                Revision = string.Join("|", Sources.Select(source => string.Join("/", new object[] {
                    source.Name, source.Identity, source.X, source.Y, source.Width, source.Height
                })).Concat(Targets.Select(target => string.Join("/", new object[] {
                    target.Key, target.SourceName, target.CloneGroup, target.Width, target.Height, target.RefreshHz, target.HdrEnabled
                }))));
            }

            internal bool RemoveTargets(HashSet<string> keys, Func<bool> canApply, bool persist = true)
            {
                return RemoveTargetsCore(keys, canApply, SetDisplayConfig, () => new DesktopLayout(), Invalidate, persist);
            }

            internal bool RemoveTargetsCore(
                HashSet<string> keys,
                Func<bool> canApply,
                Func<uint, DisplayPath[], uint, Mode[], uint, int> setConfig,
                Func<DesktopLayout> readAfter,
                Action invalidate, bool persist = true)
            {
                if (keys == null || keys.Count == 0) return false;
                var physicalTargets = Targets.Where(target => !target.Mtt && !target.OtherVirtual).ToArray();
                if (physicalTargets.Length == 0 || !physicalTargets.Any(target => target.PrimarySource))
                    throw new InvalidOperationException("未检测到受保护的实体主屏，已中止清理残留虚拟副屏。");
                var physicalKeys = new HashSet<string>(physicalTargets.Select(target => target.Key), StringComparer.Ordinal);
                if (keys.Any(key => physicalKeys.Contains(key)))
                    throw new InvalidOperationException("待清理目标包含实体显示器，已拒绝操作。");

                var retained = paths.Where(path => !keys.Contains(TargetKey(path.Target))).ToArray();
                if (!ContainsAllActiveTargets(retained, physicalKeys))
                    throw new InvalidOperationException("保留的显示路径缺少实体显示器，已中止清理残留虚拟副屏。");

                var candidates = BuildRemovalCandidates(retained, modes);
                int lastError = 87;
                foreach (var candidate in candidates)
                {
                    if (!ContainsAllActiveTargets(candidate.Paths, physicalKeys)) continue;
                    var validatePaths = (DisplayPath[])candidate.Paths.Clone();
                    var validateModes = candidate.Modes.Length == 0 ? null : (Mode[])candidate.Modes.Clone();
                    int validateResult = setConfig((uint)validatePaths.Length, validatePaths,
                        (uint)candidate.Modes.Length, validateModes, candidate.BaseFlags | Validate);
                    if (validateResult != 0)
                    {
                        lastError = validateResult;
                        continue;
                    }
                    if (canApply != null && !canApply()) return false;
                    if (!ContainsAllActiveTargets(candidate.Paths, physicalKeys))
                        throw new InvalidOperationException("应用前检测到实体显示器缺失，已中止清理残留虚拟副屏。");

                    var applyPaths = (DisplayPath[])candidate.Paths.Clone();
                    var applyModes = candidate.Modes.Length == 0 ? null : (Mode[])candidate.Modes.Clone();
                    int applyResult = setConfig((uint)applyPaths.Length, applyPaths,
                        (uint)candidate.Modes.Length, applyModes, candidate.BaseFlags | Apply | (persist ? SaveToDatabase : 0));
                    if (applyResult != 0 && candidate.IsFallback && persist)
                    {
                        applyPaths = (DisplayPath[])candidate.Paths.Clone();
                        applyModes = candidate.Modes.Length == 0 ? null : (Mode[])candidate.Modes.Clone();
                        applyResult = setConfig((uint)applyPaths.Length, applyPaths,
                            (uint)candidate.Modes.Length, applyModes, candidate.BaseFlags | Apply);
                    }
                    if (applyResult != 0)
                    {
                        lastError = applyResult;
                        continue;
                    }
                    if (invalidate != null) invalidate();
                    if (candidate.IsFallback && readAfter != null)
                    {
                        var after = readAfter();
                        if (after == null || !physicalKeys.All(key => after.Targets.Any(target =>
                            string.Equals(target.Key, key, StringComparison.Ordinal))))
                        {
                            var restorePaths = (DisplayPath[])paths.Clone();
                            var restoreModes = (Mode[])modes.Clone();
                            setConfig((uint)restorePaths.Length, restorePaths,
                                (uint)restoreModes.Length, restoreModes, Supplied | SetVirtual | AllowChanges | Apply);
                            if (invalidate != null) invalidate();
                            throw new InvalidOperationException("清理残留虚拟副屏后检测到实体显示器缺失，已中止并尝试恢复原显示拓扑。");
                        }
                    }
                    return true;
                }
                throw new Win32Exception(lastError);
            }

            private sealed class RemovalCandidate
            {
                public DisplayPath[] Paths;
                public Mode[] Modes;
                public uint BaseFlags;
                public bool IsFallback;
            }

            private static bool ContainsAllActiveTargets(DisplayPath[] candidatePaths, HashSet<string> requiredKeys)
            {
                if (candidatePaths == null || requiredKeys == null || requiredKeys.Count == 0) return false;
                foreach (string key in requiredKeys)
                {
                    if (!candidatePaths.Any(path => (path.Flags & Active) != 0 &&
                        string.Equals(TargetKey(path.Target), key, StringComparison.Ordinal)))
                        return false;
                }
                return true;
            }

            private static bool IsPackedModeValue(uint rawMode, Mode[] modes, uint expectedType)
            {
                if (rawMode == InvalidMode) return false;
                if (rawMode < modes.Length && modes[rawMode].Type == expectedType) return false;
                if (!(rawMode >= 0x10000 || (rawMode & 0xffff) == InvalidVirtualIndex ||
                    (rawMode < modes.Length && modes[rawMode].Type == DesktopImageMode)))
                    return false;
                uint index = rawMode >> 16;
                return index != InvalidVirtualIndex && index < modes.Length && modes[index].Type == expectedType;
            }

            private static bool IsPackedWithoutVirtualFlag(DisplayPath path, Mode[] modes)
            {
                if ((path.Flags & VirtualPath) != 0) return false;
                return IsPackedModeValue(path.Source.Mode, modes, SourceMode) ||
                       IsPackedModeValue(path.Target.Mode, modes, TargetMode);
            }

            private static List<RemovalCandidate> BuildRemovalCandidates(DisplayPath[] retained, Mode[] modes)
            {
                var list = new List<RemovalCandidate>
                {
                    // 1. 优先精确保留模式（不启用 AllowChanges），完全保留所有实体屏模式与坐标。
                    new RemovalCandidate {
                        Paths = (DisplayPath[])retained.Clone(),
                        Modes = (Mode[])modes.Clone(),
                        BaseFlags = Supplied | SetVirtual,
                        IsFallback = false
                    }
                };

                bool anyPackedNormalized = false;
                var virtualNormalized = (DisplayPath[])retained.Clone();
                for (int i = 0; i < virtualNormalized.Length; i++)
                {
                    if (IsPackedWithoutVirtualFlag(virtualNormalized[i], modes))
                    {
                        virtualNormalized[i].Flags |= VirtualPath;
                        anyPackedNormalized = true;
                    }
                }
                if (anyPackedNormalized)
                {
                    // 2. 补齐非标准驱动缺失的 VirtualPath 标志，仍不启用 AllowChanges。
                    list.Add(new RemovalCandidate {
                        Paths = virtualNormalized,
                        Modes = (Mode[])modes.Clone(),
                        BaseFlags = Supplied | SetVirtual,
                        IsFallback = true
                    });
                }

                bool canUnpackAll = retained.Length > 0;
                var unpacked = (DisplayPath[])retained.Clone();
                var standardModes = new List<Mode>();
                var standardIndexes = new uint[modes.Length];
                for (int i = 0; i < modes.Length; i++)
                {
                    if (modes[i].Type == DesktopImageMode) continue;
                    standardIndexes[i] = (uint)standardModes.Count;
                    standardModes.Add(modes[i]);
                }
                for (int i = 0; i < unpacked.Length; i++)
                {
                    uint sIdx = SourceIndex(unpacked[i], modes);
                    uint tIdx = TargetIndex(unpacked[i], modes);
                    if (sIdx == InvalidMode || tIdx == InvalidMode)
                    {
                        canUnpackAll = false;
                        break;
                    }
                    unpacked[i].Flags &= ~VirtualPath;
                    unpacked[i].Source.Mode = standardIndexes[sIdx];
                    unpacked[i].Target.Mode = standardIndexes[tIdx];
                }
                if (canUnpackAll)
                {
                    // 3. 解包为标准非虚拟索引且仍不启用 AllowChanges。
                    list.Add(new RemovalCandidate {
                        Paths = unpacked,
                        Modes = standardModes.ToArray(),
                        BaseFlags = Supplied,
                        IsFallback = true
                    });
                }

                // 4. 受保护回退：保留完整 modes 表但允许 CCD 微调标志/模式（带实体屏零破坏校验）。
                list.Add(new RemovalCandidate {
                    Paths = anyPackedNormalized ? (DisplayPath[])virtualNormalized.Clone() : (DisplayPath[])retained.Clone(),
                    Modes = (Mode[])modes.Clone(),
                    BaseFlags = Supplied | SetVirtual | AllowChanges,
                    IsFallback = true
                });

                if (canUnpackAll)
                {
                    list.Add(new RemovalCandidate {
                        Paths = (DisplayPath[])unpacked.Clone(),
                        Modes = standardModes.ToArray(),
                        BaseFlags = Supplied | AllowChanges,
                        IsFallback = true
                    });
                }

                // 5. 最终受保护兜底：仅保留全部实体与未移除路径并由 CCD 重新解析模式（仍保持全部实体屏 Active）。
                var resetModes = (DisplayPath[])retained.Clone();
                for (int i = 0; i < resetModes.Length; i++)
                {
                    resetModes[i].Flags |= Active;
                    resetModes[i].Source.Mode = InvalidMode;
                    resetModes[i].Target.Mode = InvalidMode;
                }
                list.Add(new RemovalCandidate {
                    Paths = resetModes,
                    Modes = new Mode[0],
                    BaseFlags = Supplied | SetVirtual | AllowChanges,
                    IsFallback = true
                });

                return list;
            }

            public int ApplyPositions(IDictionary<string, Tuple<int, int>> positions)
            {
                if (positions.Count == 0) return 0;
                if (ReadDesktopLayout(true).Generation != Generation) return InsufficientBuffer;
                return ApplyPositionsCore(positions, SetDisplayConfig, Invalidate);
            }

            internal int ApplyPositionsCore(
                IDictionary<string, Tuple<int, int>> positions,
                Func<uint, DisplayPath[], uint, Mode[], uint, int> setConfig,
                Action invalidate)
            {
                if (positions == null || positions.Count == 0) return 0;
                var updated = (Mode[])modes.Clone();
                foreach (var position in positions)
                {
                    foreach (uint index in sourceModes[position.Key])
                    {
                        updated[index].X = position.Value.Item1;
                        updated[index].Y = position.Value.Item2;
                    }
                }
                var candidates = BuildPositionCandidates(paths, updated);
                int lastError = 87;
                foreach (var candidate in candidates)
                {
                    var validatePaths = (DisplayPath[])candidate.Paths.Clone();
                    var validateModes = (Mode[])candidate.Modes.Clone();
                    int validateResult = setConfig((uint)validatePaths.Length, validatePaths,
                        (uint)validateModes.Length, validateModes, candidate.BaseFlags | Validate);
                    if (validateResult != 0)
                    {
                        lastError = validateResult;
                        continue;
                    }
                    var applyPaths = (DisplayPath[])candidate.Paths.Clone();
                    var applyModes = (Mode[])candidate.Modes.Clone();
                    int applyResult = setConfig((uint)applyPaths.Length, applyPaths,
                        (uint)applyModes.Length, applyModes, candidate.BaseFlags | Apply | SaveToDatabase);
                    if (applyResult != 0)
                    {
                        lastError = applyResult;
                        continue;
                    }
                    if (invalidate != null) invalidate();
                    return 0;
                }
                if (invalidate != null) invalidate();
                return lastError;
            }

            private static List<RemovalCandidate> BuildPositionCandidates(DisplayPath[] currentPaths, Mode[] updatedModes)
            {
                var list = new List<RemovalCandidate>
                {
                    new RemovalCandidate {
                        Paths = (DisplayPath[])currentPaths.Clone(),
                        Modes = (Mode[])updatedModes.Clone(),
                        BaseFlags = Supplied | SetVirtual,
                        IsFallback = false
                    }
                };

                bool anyPackedNormalized = false;
                var virtualNormalized = (DisplayPath[])currentPaths.Clone();
                for (int i = 0; i < virtualNormalized.Length; i++)
                {
                    if (IsPackedWithoutVirtualFlag(virtualNormalized[i], updatedModes))
                    {
                        virtualNormalized[i].Flags |= VirtualPath;
                        anyPackedNormalized = true;
                    }
                }
                if (anyPackedNormalized)
                {
                    list.Add(new RemovalCandidate {
                        Paths = virtualNormalized,
                        Modes = (Mode[])updatedModes.Clone(),
                        BaseFlags = Supplied | SetVirtual,
                        IsFallback = true
                    });
                }

                bool canUnpackAll = currentPaths.Length > 0;
                var unpacked = (DisplayPath[])currentPaths.Clone();
                var standardModes = new List<Mode>();
                var standardIndexes = new uint[updatedModes.Length];
                for (int i = 0; i < updatedModes.Length; i++)
                {
                    if (updatedModes[i].Type == DesktopImageMode) continue;
                    standardIndexes[i] = (uint)standardModes.Count;
                    standardModes.Add(updatedModes[i]);
                }
                for (int i = 0; i < unpacked.Length; i++)
                {
                    uint sIdx = SourceIndex(unpacked[i], updatedModes);
                    uint tIdx = TargetIndex(unpacked[i], updatedModes);
                    if (sIdx == InvalidMode || tIdx == InvalidMode)
                    {
                        canUnpackAll = false;
                        break;
                    }
                    unpacked[i].Flags &= ~VirtualPath;
                    unpacked[i].Source.Mode = standardIndexes[sIdx];
                    unpacked[i].Target.Mode = standardIndexes[tIdx];
                }
                if (canUnpackAll)
                {
                    list.Add(new RemovalCandidate {
                        Paths = unpacked,
                        Modes = standardModes.ToArray(),
                        BaseFlags = Supplied,
                        IsFallback = true
                    });
                }
                return list;
            }
        }

        public static DesktopLayout ReadDesktopLayout()
        {
            return ReadDesktopLayout(false);
        }

        internal static DesktopLayout ReadDesktopLayout(bool refresh)
        {
            lock (snapshotGate)
                return topologyCache.Read(System.Diagnostics.Stopwatch.GetTimestamp(),
                    System.Diagnostics.Stopwatch.Frequency, refresh, () => new DesktopLayout());
        }

        private static void Check(int result)
        {
            if (result != 0) throw new Win32Exception(result);
        }

        internal delegate DisplayPath[] ReadConfig(uint flags, out Mode[] modes);

        private static DisplayPath[] Read(uint flags, out Mode[] modes)
        {
            return Query(flags | QueryVirtual, out modes);
        }

        private static DisplayPath[] Query(uint flags, out Mode[] modes)
        {
            for (int retry = 0; retry < 4; retry++)
            {
                uint pathCount, modeCount;
                Check(GetDisplayConfigBufferSizes(flags, out pathCount, out modeCount));
                var paths = new DisplayPath[pathCount];
                modes = new Mode[modeCount];
                int result = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
                if (result == InsufficientBuffer) continue;
                Check(result);
                Array.Resize(ref paths, (int)pathCount);
                Array.Resize(ref modes, (int)modeCount);
                return paths;
            }
            throw new Win32Exception(InsufficientBuffer);
        }

        private static string DisplayName(Source source)
        {
            var value = new SourceName { Header = new Header {
                Type = 1, Size = (uint)Marshal.SizeOf(typeof(SourceName)), Adapter = source.Adapter, Id = source.Id
            }};
            return GetSourceName(ref value) == 0 ? value.DisplayName : null;
        }

        private static TargetName ReadTargetName(Target target)
        {
            var value = new TargetName { Header = new Header {
                Type = 2, Size = (uint)Marshal.SizeOf(typeof(TargetName)), Adapter = target.Adapter, Id = target.Id
            }};
            return GetTargetName(ref value) == 0 ? value : new TargetName();
        }

        internal static void NormalizeCloneGroups(IEnumerable<DesktopTarget> targets)
        {
            foreach (var group in targets.GroupBy(target => target.CloneGroup).Where(group => group.Count() == 1))
                group.First().CloneGroup = null;
        }

        internal static T[] WithoutTarget<T>(IEnumerable<T> paths, Func<T, string> key, string removed)
        {
            return paths.Where(path => key(path) != removed).ToArray();
        }

        private static T Unique<T>(IEnumerable<T> values) where T : class
        {
            var matches = values.Take(2).ToArray();
            return matches.Length == 1 ? matches[0] : null;
        }

        public static string VirtualTarget(string display, bool mtt)
        {
            var layout = ReadDesktopLayout();
            var target = Unique(layout.Targets.Where(candidate =>
                (mtt ? candidate.Mtt : candidate.OtherVirtual) &&
                string.Equals(candidate.SourceName, display, StringComparison.OrdinalIgnoreCase)));
            if (target == null) return null;
            // Retain the existing persisted identifier across adapter re-enumeration.
            // Resolve it to the CCD key each time it is used with a topology snapshot.
            return !string.IsNullOrEmpty(target.DevicePath) &&
                layout.Targets.Count(candidate => string.Equals(candidate.DevicePath,
                    target.DevicePath, StringComparison.OrdinalIgnoreCase)) == 1 ? target.DevicePath : target.Key;
        }

        public static string ActiveVirtualDisplay(string target)
        {
            var resolved = ReadDesktopLayout().FindTarget(target);
            return resolved == null ? null : resolved.SourceName;
        }

        public static string MttTargetDevicePath(string target)
        {
            if (string.IsNullOrEmpty(target)) return null;
            Mode[] unused;
            var options = Read(AllPaths, out unused).Where(path => MatchesTarget(path.Target, target) &&
                MatchesVirtualTarget(path.Target, true)).GroupBy(path => TargetKey(path.Target)).Take(2).ToArray();
            return options.Length == 1 ? ReadTargetName(options[0].First().Target).DevicePath : null;
        }

        public static string CanonicalTarget(string target)
        {
            var resolved = ReadDesktopLayout().FindTarget(target);
            return resolved == null ? target : resolved.Key;
        }

        private static bool IsOtherVirtual(string path)
        {
            return path != null && path.IndexOf(@"DISPLAY#PSCCDD", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool MatchesVirtualTarget(Target target, bool mtt)
        {
            var name = ReadTargetName(target);
            return mtt ? string.Equals(name.FriendlyName, "VDD by MTT", StringComparison.OrdinalIgnoreCase) :
                IsOtherVirtual(name.DevicePath);
        }

        private static bool MatchesTarget(Target target, string key)
        {
            return string.Equals(TargetKey(target), key, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ReadTargetName(target).DevicePath, key, StringComparison.OrdinalIgnoreCase);
        }

        public static string EnableUnusedMtt()
        {
            return EnableVirtual(true, null, null);
        }

        public static string EnableVirtual(bool mtt, string requiredTarget, string excludedTarget)
        {
            Mode[] modes, unused;
            var active = Read(ActivePaths, out modes);
            var layout = ReadDesktopLayout(true);
            var options = Read(AllPaths, out unused);
            if (!string.IsNullOrEmpty(requiredTarget) && options.Where(path => MatchesTarget(path.Target, requiredTarget))
                .Select(path => TargetKey(path.Target)).Distinct().Take(2).Count() != 1) return null;
            foreach (var option in options)
            {
                if (option.Target.Available == 0 || !MatchesVirtualTarget(option.Target, mtt)) continue;
                if ((!string.IsNullOrEmpty(requiredTarget) && !MatchesTarget(option.Target, requiredTarget)) ||
                    (!string.IsNullOrEmpty(excludedTarget) && MatchesTarget(option.Target, excludedTarget))) continue;
                var connected = active.FirstOrDefault(path => SameTarget(path.Target, option.Target));
                var retained = active;
                if ((connected.Flags & Active) != 0)
                {
                    if (!layout.Targets.Any(target => target.Key == TargetKey(connected.Target) && target.CloneGroup != null))
                    {
                        if (!string.IsNullOrEmpty(requiredTarget)) return DisplayName(connected.Source);
                        continue;
                    }
                    retained = active.Where(path => !SameTarget(path.Target, option.Target)).ToArray();
                }
                if (retained.Any(path => path.Source.Adapter == option.Source.Adapter && path.Source.Id == option.Source.Id))
                    continue;

                return EnableVirtualCore(retained, modes, option, Query, SetDisplayConfig, DisplayName, Invalidate);
            }
            return null;
        }

        internal static string EnableVirtualCore(DisplayPath[] retained, Mode[] modes, DisplayPath option,
            ReadConfig query, Func<uint, DisplayPath[], uint, Mode[], uint, int> setConfig,
            Func<Source, string> displayName, Action invalidate)
        {
            var paths = WithEnabledTarget(retained, option);
            const uint virtualFlags = Supplied | SetVirtual | AllowChanges;
            int error = setConfig((uint)paths.Length, paths, (uint)modes.Length, modes, virtualFlags | Validate);
            Mode[] unused;
            if (error == 0)
            {
                Check(setConfig((uint)paths.Length, paths, (uint)modes.Length, modes, virtualFlags | Apply));
                invalidate();
                return FindEnabledDisplay(query(ActivePaths | QueryVirtual, out unused), option.Target, displayName);
            }

            Mode[] originalModes;
            var original = query(ActivePaths, out originalModes);
            var standardRetained = original.Where(path => !SameTarget(path.Target, option.Target)).ToArray();
            // Every previously active target other than the one being enabled must survive.
            // Preserve any additional paths observed by the fresh, standard query as well.
            if (!ContainsActiveTargets(standardRetained, retained))
                throw new InvalidOperationException("显示拓扑已变化，已中止启用虚拟副屏。");

            var standardOptions = query(AllPaths, out unused).Where(path =>
                path.Target.Available != 0 && SameTarget(path.Target, option.Target) &&
                !standardRetained.Any(keep => keep.Source.Adapter == path.Source.Adapter && keep.Source.Id == path.Source.Id))
                .ToArray();
            if (standardOptions.Length == 0) throw new Win32Exception(error);
            paths = WithEnabledTarget(standardRetained, standardOptions[0]);
            const uint standardFlags = Supplied | AllowChanges;
            Check(setConfig((uint)paths.Length, paths, (uint)originalModes.Length, originalModes, standardFlags | Validate));

            Mode[] latestModes;
            var latest = query(ActivePaths, out latestModes);
            if (!latest.SequenceEqual(original) || !latestModes.SequenceEqual(originalModes))
                throw new InvalidOperationException("校验后显示拓扑已变化，已中止启用虚拟副屏。");

            try
            {
                Check(setConfig((uint)paths.Length, paths, (uint)originalModes.Length, originalModes, standardFlags | Apply));
                invalidate();
                var current = query(ActivePaths, out unused);
                string display = FindEnabledDisplay(current, option.Target, displayName);
                if (!ContainsActiveTargets(current, standardRetained) || string.IsNullOrEmpty(display))
                    throw new InvalidOperationException("应用后未检测到全部保留的显示器或目标虚拟副屏。");
                return display;
            }
            catch (Exception errorAfterApply)
            {
                try
                {
                    int restore = setConfig((uint)original.Length, original, (uint)originalModes.Length, originalModes, Supplied | Apply);
                    if (restore != 0)
                        Check(setConfig((uint)original.Length, original, (uint)originalModes.Length, originalModes, standardFlags | Apply));
                    if (!ContainsActiveTargets(query(ActivePaths, out unused), original))
                        throw new InvalidOperationException("恢复后仍有显示器缺失。");
                }
                catch (Exception restoreError)
                {
                    throw new InvalidOperationException("启用虚拟副屏失败，且未能恢复原显示拓扑。",
                        new AggregateException(errorAfterApply, restoreError));
                }
                finally { invalidate(); }
                throw;
            }
        }

        private static DisplayPath[] WithEnabledTarget(DisplayPath[] retained, DisplayPath option)
        {
            option.Flags |= Active;
            option.Source.Mode = option.Target.Mode = InvalidMode;
            return retained.Concat(new[] { option }).ToArray();
        }

        private static bool ContainsActiveTargets(DisplayPath[] current, DisplayPath[] required)
        {
            return required.All(keep => current.Any(path =>
                (path.Flags & Active) != 0 && SameTarget(path.Target, keep.Target)));
        }

        private static string FindEnabledDisplay(DisplayPath[] paths, Target target, Func<Source, string> displayName)
        {
            foreach (var path in paths)
                if ((path.Flags & Active) != 0 && SameTarget(path.Target, target)) return displayName(path.Source);
            return null;
        }

        public static bool HasClonedVirtualOutput(bool mtt, string requiredTarget, string excludedTarget)
        {
            var layout = ReadDesktopLayout();
            var required = layout.FindTarget(requiredTarget);
            var excluded = layout.FindTarget(excludedTarget);
            return layout.Targets.Any(target => target.CloneGroup != null &&
                (mtt ? target.Mtt : target.OtherVirtual) &&
                (string.IsNullOrEmpty(requiredTarget) || target == required) && target != excluded);
        }

        internal static HashSet<string> AvailableTargets(IEnumerable<string> targets)
        {
            Mode[] modes;
            var options = Read(AllPaths, out modes).Where(path => path.Target.Available != 0)
                .GroupBy(path => TargetKey(path.Target)).Select(group => group.First()).ToArray();
            return new HashSet<string>(targets.Where(target => !string.IsNullOrEmpty(target) &&
                options.Count(path => MatchesTarget(path.Target, target)) == 1), StringComparer.OrdinalIgnoreCase);
        }

        public static void InvalidateAvailableCache()
        {
            lock (snapshotGate)
            {
                availableTimes[0] = 0;
                availableTimes[1] = 0;
                availableGenerations[0] = -1;
                availableGenerations[1] = -1;
            }
        }

        public static int AvailableMttCount()
        {
            return AvailableVirtualCount(true);
        }

        public static int AvailableVirtualCount(bool mtt)
        {
            lock (snapshotGate)
            {
                int index = mtt ? 1 : 0;
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                if (availableGenerations[index] == topologyCache.Generation &&
                    now - availableTimes[index] < 3 * System.Diagnostics.Stopwatch.Frequency)
                    return availableCounts[index];
                Mode[] modes;
                availableCounts[index] = Read(AllPaths, out modes).Where(path => path.Target.Available != 0)
                    .GroupBy(path => TargetKey(path.Target)).Count(group => MatchesVirtualTarget(group.First().Target, mtt));
                availableTimes[index] = now;
                availableGenerations[index] = topologyCache.Generation;
                return availableCounts[index];
            }
        }

        internal static DesktopTarget[] FindOrphanedTargets(DesktopLayout layout, bool occupied, string retainedTarget)
        {
            if (occupied) return new DesktopTarget[0];
            var retained = layout.FindTarget(retainedTarget);
            return layout.Targets.Where(target => (target.Mtt || target.OtherVirtual) &&
                target != retained && !target.PrimarySource).ToArray();
        }

        internal static DesktopTarget[] RemovableOrphanedTargets(DesktopLayout layout, bool occupied, string retainedTarget)
        {
            // Require a known independent primary desktop and a distinct source for every removal.
            if (!layout.Sources.Any(source => source.Primary &&
                layout.Targets.Any(target => target.PrimarySource && !target.Mtt && !target.OtherVirtual &&
                    !string.IsNullOrEmpty(target.DevicePath) && target.SourceName == source.Name)))
                return new DesktopTarget[0];
            return FindOrphanedTargets(layout, occupied, retainedTarget)
                .Where(target => target.CloneGroup == null && !string.IsNullOrEmpty(target.Key) &&
                    layout.Sources.Any(source => !source.Primary && source.Name == target.SourceName) &&
                    layout.Targets.Count(other => other.SourceName == target.SourceName) == 1 &&
                    layout.Targets.Count(other => other.Key == target.Key) == 1).ToArray();
        }

        public static int RemoveOrphanedTargets(string retainedTarget, Func<bool> isProtected,
            Func<DesktopLayout, DesktopTarget[], Action> prepareWindowRecovery, string expectedRevision)
        {
            Func<bool> protectedCheck = isProtected ?? (() => false);
            var layout = new DesktopLayout();
            if (expectedRevision != null && expectedRevision != layout.Revision) return 0;
            var targets = RemovableOrphanedTargets(layout, protectedCheck(), retainedTarget);
            if (targets.Length == 0) return 0;
            var recover = prepareWindowRecovery == null ? null : prepareWindowRecovery(layout, targets);
            var current = new DesktopLayout();
            if (protectedCheck() || current.Revision != layout.Revision) return 0;
            var keys = new HashSet<string>(targets.Select(target => target.Key), StringComparer.Ordinal);
            if (!current.RemoveTargets(keys, () => !protectedCheck() && new DesktopLayout().Revision == current.Revision))
                return 0;
            if (recover != null) recover();
            return targets.Length;
        }

        public static bool DisableMtt(string display)
        {
            return DisableVirtual(VirtualTarget(display, true), true);
        }

        public static bool DisableVirtual(string target, bool mtt)
        {
            Mode[] modes;
            var active = Read(ActivePaths, out modes);
            var matches = active.Where(path => !string.IsNullOrEmpty(target) &&
                MatchesTarget(path.Target, target) && MatchesVirtualTarget(path.Target, mtt)).ToArray();
            if (matches.Length != 1 || active.Length < 2) return false;
            return DisableTarget(active, modes, matches[0]);
        }

        private static bool DisableTarget(DisplayPath[] active, Mode[] modes, DisplayPath removed)
        {
            var retained = WithoutTarget(active, path => TargetKey(path.Target), TargetKey(removed.Target));
            if (!CanDisableTarget(retained, modes, removed)) return false;
            var layout = new DesktopLayout(active, modes, DisplayName, ReadTargetName, ReadHdr);
            var keys = new HashSet<string>(StringComparer.Ordinal) { TargetKey(removed.Target) };
            return layout.RemoveTargets(keys, () => new DesktopLayout().Revision == layout.Revision, persist: false);
        }

        internal static bool CanDisableTarget(DisplayPath[] retained, Mode[] modes, DisplayPath removed)
        {
            uint index = SourceIndex(removed, modes);
            if (index == InvalidMode) return false;
            if (modes[index].X != 0 || modes[index].Y != 0) return true;
            return retained.Any(path => {
                uint retainedIndex = SourceIndex(path, modes);
                return retainedIndex != InvalidMode && modes[retainedIndex].X == 0 && modes[retainedIndex].Y == 0;
            });
        }

        private static bool SameTarget(Target first, Target second)
        {
            return first.Adapter == second.Adapter && first.Id == second.Id;
        }
    }
}
