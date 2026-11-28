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
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr parameters, out IntPtr instance);
        void OpenPropertyStore(uint access, out IPropertyStore store);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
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

        public Endpoint(string id, int flow, string adapter, string description)
        {
            Id = id;
            Flow = flow;
            Adapter = adapter;
            Description = description;
        }
    }

    private static string ReadString(IPropertyStore store, string format, uint id)
    {
        var key = new PropertyKey { Format = new Guid(format), Id = id };
        PropertyValue value;
        store.GetValue(ref key, out value);
        try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) : null; }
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
                                endpoints.Add(new Endpoint(id, flow, adapter, description));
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
        return string.Equals(endpoint.Adapter, "VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase);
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

