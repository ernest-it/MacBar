using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace MacBar
{
    [ComImport, Guid("2A07407E-6497-4A18-9787-32F79BD0D98F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDeviceTopology
    {
        [PreserveSig] int GetConnectorCount(out uint count);
        [PreserveSig] int GetConnector(uint index, out IConnector connector);
    }

    [ComImport, Guid("9C2C4058-23F5-41DE-877A-DF3AF236A09E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IConnector
    {
        [PreserveSig] int GetConnectorType(out int type);
        [PreserveSig] int GetDataFlow(out int flow);
        [PreserveSig] int ConnectTo(IConnector other);
        [PreserveSig] int Disconnect();
        [PreserveSig] int IsConnected([MarshalAs(UnmanagedType.Bool)] out bool connected);
        [PreserveSig] int GetConnectedTo(out IConnector other);
        [PreserveSig] int GetConnectorIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetDeviceIdConnectedTo([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [StructLayout(LayoutKind.Sequential)] struct KSPROPERTY { public Guid Set; public uint Id, Flags; }

    [ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IKsControl
    {
        [PreserveSig] int KsProperty(ref KSPROPERTY prop, int propLength, IntPtr data, int dataLength, out int returned);
    }

    /// <summary>A paired Bluetooth headset or speaker. It has one audio endpoint per profile (stereo, hands-free, mic).</summary>
    public class BluetoothAudioDevice
    {
        public string Key, Name;
        /// <summary>One of its playback endpoints is active.</summary>
        public bool Connected;
        internal readonly List<BluetoothEndpoint> Endpoints = new List<BluetoothEndpoint>();
    }

    class BluetoothEndpoint { public string Id, FilterId, Name; public bool Playback, HandsFree, Active; }

    /// <summary>
    /// Paired Bluetooth audio devices. Windows keeps their endpoints as "unplugged" while they're disconnected,
    /// and the Bluetooth audio driver connects one when asked through KSPROPERTY_ONESHOT_RECONNECT (what the
    /// Connect button in Windows' sound panel does). Calls can block: use them off the UI thread.
    /// </summary>
    public static class BluetoothAudio
    {
        const int Active = 1, Unplugged = 8;
        static readonly Guid BtAudioProps = new Guid("7FA06C40-B8F6-4C7E-8556-E8C33A12E54D");
        static readonly PROPERTYKEY ContainerId = new PROPERTYKEY(new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), 2);
        static readonly PROPERTYKEY AdapterName = new PROPERTYKEY(new Guid("b3f8fa53-0004-438e-9003-51a46e139bfc"), 6);

        public static List<BluetoothAudioDevice> List()
        {
            var found = new Dictionary<string, BluetoothAudioDevice>();
            if (Demo.On) return new List<BluetoothAudioDevice>();
            try
            {
                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                for (int flow = 0; flow < 2; flow++)
                {
                    IMMDeviceCollection col;
                    if (en.EnumAudioEndpoints(flow, Active | Unplugged, out col) != 0 || col == null) continue;
                    uint n; col.GetCount(out n);
                    for (uint i = 0; i < n; i++)
                    {
                        IMMDevice d;
                        if (col.Item(i, out d) != 0 || d == null) continue;
                        try { Add(found, d, flow == 0); }
                        catch { } // one odd driver shouldn't hide the rest
                        finally { Marshal.ReleaseComObject(d); }
                    }
                    Marshal.ReleaseComObject(col);
                }
                Marshal.ReleaseComObject(en);
            }
            catch { }
            foreach (var dev in found.Values)
            {
                dev.Connected = dev.Endpoints.Any(e => e.Playback && e.Active);
                // "PULSE Elite" rather than its "PULSE Elite Hands-Free" profile.
                dev.Name = dev.Endpoints.OrderBy(e => e.HandsFree).ThenBy(e => e.Name.Length).First().Name;
            }
            return found.Values.Where(d => d.Endpoints.Any(e => e.Playback)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        }

        static void Add(Dictionary<string, BluetoothAudioDevice> found, IMMDevice d, bool playback)
        {
            string filter = FilterId(d);
            if (filter == null || filter.IndexOf("\\\\?\\bth", StringComparison.OrdinalIgnoreCase) < 0) return;
            var e = new BluetoothEndpoint { FilterId = filter, Playback = playback, HandsFree = filter.IndexOf("bthhf", StringComparison.OrdinalIgnoreCase) >= 0 };
            int state;
            d.GetId(out e.Id);
            e.Active = d.GetState(out state) == 0 && state == Active;
            string key = null;
            IPropertyStore ps;
            if (d.OpenPropertyStore(0, out ps) == 0 && ps != null)
            {
                e.Name = Native.ReadString(ps, AdapterName);
                key = Native.ReadGuid(ps, ContainerId);
                Marshal.ReleaseComObject(ps);
            }
            if (e.Name == null) e.Name = "Bluetooth audio";
            if (key == null) key = e.Name;
            BluetoothAudioDevice dev;
            if (!found.TryGetValue(key, out dev)) found[key] = dev = new BluetoothAudioDevice { Key = key };
            dev.Endpoints.Add(e);
        }

        /// <summary>Device id of the driver filter behind an endpoint, e.g. "{2}.\\?\bthenum#{0000110b-...".</summary>
        static string FilterId(IMMDevice d)
        {
            Guid iid = typeof(IDeviceTopology).GUID; object o;
            if (d.Activate(ref iid, 23, IntPtr.Zero, out o) != 0 || o == null) return null;
            IConnector c = null;
            try
            {
                string id;
                if (((IDeviceTopology)o).GetConnector(0, out c) != 0 || c == null) return null;
                return c.GetDeviceIdConnectedTo(out id) == 0 ? id : null;
            }
            finally { if (c != null) Marshal.ReleaseComObject(c); Marshal.ReleaseComObject(o); }
        }

        /// <summary>
        /// Connects a paired device and waits for its sound output to come up.
        /// Returns the endpoint to play through, or null if it didn't connect (off, out of range).
        /// </summary>
        public static string Connect(BluetoothAudioDevice dev)
        {
            try
            {
                var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                try
                {
                    foreach (string filter in dev.Endpoints.Select(e => e.FilterId).Distinct())
                        App.Trace("bluetooth connect " + dev.Name + " 0x" + Reconnect(en, filter).ToString("X8"));
                    var outputs = dev.Endpoints.Where(e => e.Playback).OrderBy(e => e.HandsFree).ToList();
                    DateTime start = DateTime.UtcNow, handsFreeAt = DateTime.MaxValue;
                    while ((DateTime.UtcNow - start).TotalSeconds < 15)
                    {
                        var up = outputs.FirstOrDefault(e => IsActive(en, e.Id));
                        if (up != null)
                        {
                            // The call profile often connects first; give the stereo one a few seconds.
                            if (!up.HandsFree || outputs.All(e => e.HandsFree)) return up.Id;
                            if (handsFreeAt == DateTime.MaxValue) handsFreeAt = DateTime.UtcNow;
                            if ((DateTime.UtcNow - handsFreeAt).TotalSeconds > 4) return up.Id;
                        }
                        Thread.Sleep(250);
                    }
                }
                finally { Marshal.ReleaseComObject(en); }
            }
            catch (Exception ex) { App.Trace("bluetooth connect failed: " + ex.Message); }
            return null;
        }

        static bool IsActive(IMMDeviceEnumerator en, string id)
        {
            IMMDevice d; int state;
            if (en.GetDevice(id, out d) != 0 || d == null) return false;
            try { return d.GetState(out state) == 0 && state == Active; }
            finally { Marshal.ReleaseComObject(d); }
        }

        static int Reconnect(IMMDeviceEnumerator en, string filterId)
        {
            IMMDevice d; object o = null;
            int hr = en.GetDevice(filterId, out d);
            if (hr != 0 || d == null) return hr;
            try
            {
                Guid iid = typeof(IKsControl).GUID;
                hr = d.Activate(ref iid, 23, IntPtr.Zero, out o);
                if (hr != 0 || o == null) return hr;
                var p = new KSPROPERTY { Set = BtAudioProps, Id = 0 /* ONESHOT_RECONNECT */, Flags = 1 /* KSPROPERTY_TYPE_GET */ };
                int returned;
                return ((IKsControl)o).KsProperty(ref p, Marshal.SizeOf(p), IntPtr.Zero, 0, out returned);
            }
            finally { if (o != null) Marshal.ReleaseComObject(o); Marshal.ReleaseComObject(d); }
        }
    }
}
