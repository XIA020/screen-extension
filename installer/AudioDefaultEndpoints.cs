using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

public static class AudioDefaultEndpoints
{
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }
    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyClient { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint state, out IDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IDevice device);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr instance);
        void OpenPropertyStore(uint access, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicy
    {
        void GetMixFormat();
        void GetDeviceFormat();
        void ResetDeviceFormat();
        void SetDeviceFormat();
        void GetProcessingPeriod();
        void SetProcessingPeriod();
        void GetShareMode();
        void SetShareMode();
        void GetPropertyValue();
        void SetPropertyValue();
        void SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDeviceCollection
    {
        void GetCount(out uint count);
        void Item(uint index, out IDevice device);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropertyValue value);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropertyValue value);

    public sealed class Endpoint
    {
        public string Id { get; private set; }
        public int Flow { get; private set; }
        public string Adapter { get; private set; }
        public string Description { get; private set; }
        public string InstanceId { get; private set; }
        public string ContainerId { get; private set; }
        public string FriendlyName { get; private set; }

        public Endpoint(string id, int flow, string adapter, string description)
            : this(id, flow, adapter, description, null, null, null)
        {
        }

        public Endpoint(string id, int flow, string adapter, string description,
            string instanceId, string containerId, string friendlyName)
        {
            Id = id;
            Flow = flow;
            Adapter = adapter;
            Description = description;
            InstanceId = instanceId;
            ContainerId = containerId;
            FriendlyName = friendlyName;
        }
    }

    public sealed class VirtualMicPair
    {
        public string PairId { get; private set; }
        public string Kind { get; private set; }
        public string DisplayLabel { get; private set; }
        public string RenderEndpointId { get; private set; }
        public string CaptureEndpointId { get; private set; }
        public string DeviceKey { get; private set; }
        public bool DefaultRenderConflict { get; private set; }
        public bool FollowConflict { get; private set; }
        public bool Usable { get { return !DefaultRenderConflict && !FollowConflict; } }

        public VirtualMicPair(string pairId, string kind, string displayLabel,
            string renderEndpointId, string captureEndpointId, string deviceKey,
            bool defaultRenderConflict, bool followConflict)
        {
            PairId = pairId;
            Kind = kind;
            DisplayLabel = displayLabel;
            RenderEndpointId = renderEndpointId;
            CaptureEndpointId = captureEndpointId;
            DeviceKey = deviceKey;
            DefaultRenderConflict = defaultRenderConflict;
            FollowConflict = followConflict;
        }
    }

    public sealed class VirtualMicEvaluation
    {
        public VirtualMicPair[] Pairs { get; private set; }
        public VirtualMicPair Selected { get; private set; }
        public bool DefaultRenderConflict { get; private set; }
        public bool FollowConflict { get; private set; }
        public string ErrorCode { get; private set; }

        public VirtualMicEvaluation(VirtualMicPair[] pairs, VirtualMicPair selected,
            bool defaultRenderConflict, bool followConflict, string errorCode)
        {
            Pairs = pairs ?? new VirtualMicPair[0];
            Selected = selected;
            DefaultRenderConflict = defaultRenderConflict;
            FollowConflict = followConflict;
            ErrorCode = errorCode;
        }
    }

    private static string ReadString(IPropertyStore store, string format, uint id)
    {
        var key = new PropertyKey { Format = new Guid(format), Id = id };
        PropertyValue value;
        store.GetValue(ref key, out value);
        try
        {
            if (value.Type == 31 && value.Pointer != IntPtr.Zero) return Marshal.PtrToStringUni(value.Pointer);
            if (value.Type == 72 && value.Pointer != IntPtr.Zero)
                return ((Guid)Marshal.PtrToStructure(value.Pointer, typeof(Guid))).ToString("B");
            return null;
        }
        finally { PropVariantClear(ref value); }
    }

    public static Endpoint[] ActiveEndpoints()
    {
        var endpoints = new List<Endpoint>();
        var devices = (IDeviceEnumerator)new DeviceEnumerator();
        try
        {
            for (int flow = 0; flow < 2; flow++)
            {
                IDeviceCollection collection;
                devices.EnumAudioEndpoints(flow, 1, out collection);
                try
                {
                    uint count;
                    collection.GetCount(out count);
                    for (uint index = 0; index < count; index++)
                    {
                        IDevice device;
                        collection.Item(index, out device);
                        try
                        {
                            IPropertyStore store;
                            device.OpenPropertyStore(0, out store);
                            try
                            {
                                string id;
                                device.GetId(out id);
                                // Adapter friendly name and immutable endpoint description.
                                string adapter = ReadString(store, "026e516e-b814-414b-83cd-856d6fef4822", 2);
                                string description = ReadString(store, "a45c254e-df1c-4efd-8020-67d146a850e0", 2);
                                string instanceId = ReadString(store, "78c34fc8-104a-4aca-9ea4-524d52996e57", 256);
                                string containerId = ReadString(store, "8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c", 2);
                                string friendlyName = ReadString(store, "a45c254e-df1c-4efd-8020-67d146a850e0", 14);
                                endpoints.Add(new Endpoint(id, flow, adapter, description, instanceId, containerId, friendlyName));
                            }
                            finally { Marshal.ReleaseComObject(store); }
                        }
                        finally { Marshal.ReleaseComObject(device); }
                    }
                }
                finally { Marshal.ReleaseComObject(collection); }
            }
            return endpoints.ToArray();
        }
        finally { Marshal.ReleaseComObject(devices); }
    }

    public static bool IsCable(Endpoint endpoint)
    {
        // Pack45 INF DeviceName matches the adapter property. The renameable
        // endpoint display name can be arbitrary and is not attribution evidence.
        return endpoint != null && string.Equals(endpoint.Adapter, "VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSteamSpeakers(Endpoint endpoint)
    {
        return endpoint != null && string.Equals(endpoint.Adapter, "Steam Streaming Speakers", StringComparison.OrdinalIgnoreCase);
    }

    public static string VirtualMicKind(Endpoint endpoint)
    {
        if (endpoint == null || string.IsNullOrWhiteSpace(endpoint.Adapter)) return null;
        if (IsCable(endpoint) || IsSteamSpeakers(endpoint)) return null;
        string adapter = endpoint.Adapter.Trim();
        if (string.Equals(adapter, "Steam Streaming Microphone", StringComparison.OrdinalIgnoreCase))
            return "steam-streaming-microphone";
        if (string.Equals(adapter, "VB-Audio Cable A", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(adapter, "VB-Audio Virtual Cable A", StringComparison.OrdinalIgnoreCase))
            return "vb-cable-a";
        if (string.Equals(adapter, "VB-Audio Cable B", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(adapter, "VB-Audio Virtual Cable B", StringComparison.OrdinalIgnoreCase))
            return "vb-cable-b";
        if (string.Equals(adapter, "VB-Audio Cable C", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(adapter, "VB-Audio Virtual Cable C", StringComparison.OrdinalIgnoreCase))
            return "vb-cable-c";
        if (string.Equals(adapter, "VB-Audio Cable D", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(adapter, "VB-Audio Virtual Cable D", StringComparison.OrdinalIgnoreCase))
            return "vb-cable-d";
        return null;
    }

    public static string VirtualMicDisplayLabel(string kind)
    {
        switch (kind)
        {
            case "steam-streaming-microphone": return "Steam Streaming Microphone";
            case "vb-cable-a": return "VB-Audio Cable A";
            case "vb-cable-b": return "VB-Audio Cable B";
            case "vb-cable-c": return "VB-Audio Cable C";
            case "vb-cable-d": return "VB-Audio Cable D";
            default: return "独立虚拟麦克风";
        }
    }

    public static string DeviceIdentityKey(Endpoint endpoint)
    {
        if (endpoint == null) return null;
        string adapter = (endpoint.Adapter ?? "").Trim().ToLowerInvariant();
        string container = (endpoint.ContainerId ?? "").Trim().ToLowerInvariant();
        if (container.Length != 0) return adapter + "|" + container;
        if (adapter.Length != 0) return adapter;
        return (endpoint.Id ?? "").Trim().ToLowerInvariant();
    }

    private struct VirtualMicCandidate
    {
        public readonly Endpoint Endpoint;
        public readonly string Kind;

        public VirtualMicCandidate(Endpoint endpoint)
        {
            Endpoint = endpoint;
            Kind = VirtualMicKind(endpoint);
        }
    }

    public static VirtualMicEvaluation EvaluateVirtualMicPairs(
        IEnumerable<Endpoint> endpoints,
        string[] defaultEndpoints,
        IEnumerable<string> reservedRenderEndpointIds,
        IEnumerable<string> reservedDeviceKeys,
        string preferredPairId = null)
    {
        var all = endpoints == null ? new Endpoint[0] : endpoints.Where(item => item != null && !string.IsNullOrWhiteSpace(item.Id)).ToArray();
        var defaultRender = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (defaultEndpoints != null)
        {
            for (int i = 0; i < Math.Min(3, defaultEndpoints.Length); i++)
                if (!string.IsNullOrWhiteSpace(defaultEndpoints[i])) defaultRender.Add(defaultEndpoints[i]);
        }
        var reservedIds = new HashSet<string>(
            (reservedRenderEndpointIds ?? new string[0]).Where(id => !string.IsNullOrWhiteSpace(id)),
            StringComparer.OrdinalIgnoreCase);
        var reservedKeys = new HashSet<string>(
            (reservedDeviceKeys ?? new string[0]).Where(key => !string.IsNullOrWhiteSpace(key)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var endpoint in all)
        {
            if (reservedIds.Contains(endpoint.Id))
            {
                string key = DeviceIdentityKey(endpoint);
                if (!string.IsNullOrWhiteSpace(key)) reservedKeys.Add(key);
            }
        }

        var pairs = new List<VirtualMicPair>();
        var grouped = all
            .Select(endpoint => new VirtualMicCandidate(endpoint))
            .Where(item => item.Kind != null)
            .GroupBy(item => item.Kind + "|" + (item.Endpoint.ContainerId ?? "").Trim().ToLowerInvariant(), StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var renders = group.Where(item => item.Endpoint.Flow == 0).Select(item => item.Endpoint).ToArray();
            var captures = group.Where(item => item.Endpoint.Flow == 1).Select(item => item.Endpoint).ToArray();
            // Reject incomplete or ambiguous render/capture mapping.
            if (renders.Length != 1 || captures.Length != 1) continue;
            var render = renders[0];
            var capture = captures[0];
            string kind = group.First().Kind;
            string deviceKey = DeviceIdentityKey(render);
            bool defaultConflict = defaultRender.Contains(render.Id);
            bool followConflict = reservedIds.Contains(render.Id) ||
                (!string.IsNullOrWhiteSpace(deviceKey) && reservedKeys.Contains(deviceKey));
            string pairId = kind + ":" + ((render.ContainerId ?? "").Trim().Length > 0
                ? render.ContainerId.Trim().ToLowerInvariant()
                : render.Id.Trim().ToLowerInvariant());
            pairs.Add(new VirtualMicPair(
                pairId,
                kind,
                VirtualMicDisplayLabel(kind),
                render.Id,
                capture.Id,
                deviceKey,
                defaultConflict,
                followConflict));
        }

        var ordered = pairs
            .OrderBy(item => VirtualMicKindRank(item.Kind))
            .ThenBy(item => item.PairId, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ordered.Length == 0)
            return new VirtualMicEvaluation(ordered, null, false, false, "driver_missing");

        VirtualMicPair preferred = null;
        if (!string.IsNullOrWhiteSpace(preferredPairId))
        {
            preferred = ordered.FirstOrDefault(item =>
                string.Equals(item.PairId, preferredPairId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(item.RenderEndpointId, preferredPairId, StringComparison.OrdinalIgnoreCase));
        }

        if (preferred != null)
        {
            if (preferred.Usable)
                return new VirtualMicEvaluation(ordered, preferred, false, false, null);
            return new VirtualMicEvaluation(ordered, preferred, preferred.DefaultRenderConflict, preferred.FollowConflict, "route_conflict");
        }

        var firstUsable = ordered.FirstOrDefault(item => item.Usable);
        if (firstUsable != null)
            return new VirtualMicEvaluation(ordered, firstUsable, false, false, null);

        bool anyDefaultConflict = ordered.Any(item => item.DefaultRenderConflict);
        bool anyFollowConflict = ordered.Any(item => item.FollowConflict);
        return new VirtualMicEvaluation(ordered, ordered[0], anyDefaultConflict, anyFollowConflict, "route_conflict");
    }

    private static int VirtualMicKindRank(string kind)
    {
        switch (kind)
        {
            case "steam-streaming-microphone": return 0;
            case "vb-cable-a": return 1;
            case "vb-cable-b": return 2;
            case "vb-cable-c": return 3;
            case "vb-cable-d": return 4;
            default: return 9;
        }
    }

    public static IEnumerable<Endpoint> RoutingCandidates(IEnumerable<Endpoint> endpoints)
    {
        return endpoints.Where(endpoint => endpoint.Flow == 0 &&
                (IsCable(endpoint) || string.Equals(endpoint.Adapter, "Steam Streaming Speakers", StringComparison.OrdinalIgnoreCase)))
            .OrderBy(endpoint => IsCable(endpoint) ? CableRenderRank(endpoint.Description) : 3)
            .ThenBy(endpoint => endpoint.Id, StringComparer.OrdinalIgnoreCase);
    }

    private static int CableRenderRank(string description)
    {
        if (string.Equals(description, "CABLE Input", StringComparison.OrdinalIgnoreCase)) return 0;
        if (string.Equals(description, "CABLE In 16 Ch", StringComparison.OrdinalIgnoreCase)) return 1;
        return 2;
    }

    public static string[] Read()
    {
        var result = new string[6];
        var devices = (IDeviceEnumerator)new DeviceEnumerator();
        try
        {
            for (int index = 0; index < result.Length; index++)
            {
                IDevice device;
                int hr = devices.GetDefaultAudioEndpoint(index / 3, index % 3, out device);
                if (hr == unchecked((int)0x80070490)) continue;
                Marshal.ThrowExceptionForHR(hr);
                try { device.GetId(out result[index]); }
                finally { Marshal.ReleaseComObject(device); }
            }
            return result;
        }
        finally { Marshal.ReleaseComObject(devices); }
    }

    // Keep MMDevice activation and interfaces in this class. Declaring the
    // same coclass twice can return an RCW of the other managed type.
    internal static bool IsActiveNonDefaultRender(string endpoint)
    {
        var devices = (IDeviceEnumerator)new DeviceEnumerator();
        IDevice device = null;
        try
        {
            devices.GetDevice(endpoint, out device);
            uint status;
            device.GetState(out status);
            if (status != 1) return false;
            for (int role = 0; role < 3; role++)
            {
                IDevice current;
                Marshal.ThrowExceptionForHR(devices.GetDefaultAudioEndpoint(0, role, out current));
                try
                {
                    string id;
                    current.GetId(out id);
                    if (string.Equals(id, endpoint, StringComparison.OrdinalIgnoreCase)) return false;
                }
                finally { Marshal.ReleaseComObject(current); }
            }
            return true;
        }
        finally
        {
            if (device != null) Marshal.ReleaseComObject(device);
            Marshal.ReleaseComObject(devices);
        }
    }

    public static void RestoreCableDefaults(string[] expected, Endpoint[] cableEndpoints)
    {
        var policy = (IPolicy)new PolicyClient();
        try
        {
            Exception lastFailure = null;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var current = Read();
                bool equal = true;
                for (int index = 0; index < current.Length; index++)
                {
                    if (string.Equals(current[index], expected[index], StringComparison.OrdinalIgnoreCase)) continue;
                    if (!Array.Exists(cableEndpoints, endpoint =>
                        endpoint.Flow == index / 3 && string.Equals(endpoint.Id, current[index], StringComparison.OrdinalIgnoreCase))) continue;
                    equal = false;
                    if (expected[index] == null) continue;
                    try { policy.SetDefaultEndpoint(expected[index], index % 3); }
                    catch (COMException error) { lastFailure = error; }
                }
                if (equal) return;
                Thread.Sleep(250);
            }
            throw new InvalidOperationException("Cannot verify restoration of defaults changed to VB-CABLE", lastFailure);
        }
        finally { Marshal.ReleaseComObject(policy); }
    }
}

