using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AudioSwitchPlugin
{
    internal class AudioDev
    {
        public string Id;
        public string Name;
    }

    internal class ContextState
    {
        public string ContextId;
        public string DevA = "";
        public string DevB = "";
        public string LastSig = "";
    }

    internal static class CoreAudio
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROPVARIANT
        {
            public ushort vt;
            public ushort r1;
            public ushort r2;
            public ushort r3;
            public IntPtr p;
            public IntPtr p2;
        }

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        private class MMDeviceEnumeratorCom { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection ppDevices);
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);
            int RegisterEndpointNotificationCallback(IntPtr pClient);
            int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDeviceCollection
        {
            int GetCount(out uint pcDevices);
            int Item(uint nDevice, out IMMDevice ppDevice);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IMMDevice
        {
            int Activate(ref Guid iid, int dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
            int OpenPropertyStore(int stgmAccess, out IPropertyStore ppProperties);
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
            int GetState(out int pdwState);
        }

        [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPropertyStore
        {
            int GetCount(out uint cProps);
            int GetAt(uint iProp, out PROPERTYKEY pkey);
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);
            int SetValue(ref PROPERTYKEY key, ref PROPVARIANT pv);
            int Commit();
        }

        [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
        private class PolicyConfigClient { }

        [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IPolicyConfig
        {
            int GetMixFormat(string a, IntPtr b);
            int GetDeviceFormat(string a, int b, IntPtr c);
            int ResetDeviceFormat(string a);
            int SetDeviceFormat(string a, IntPtr b, IntPtr c);
            int GetProcessingPeriod(string a, int b, IntPtr c, IntPtr d);
            int SetProcessingPeriod(string a, IntPtr b);
            int GetShareMode(string a, IntPtr b);
            int SetShareMode(string a, IntPtr b);
            int GetPropertyValue(string a, int b, IntPtr c, IntPtr d);
            int SetPropertyValue(string a, int b, IntPtr c, IntPtr d);
            int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
            int SetEndpointVisibility(string a, int b);
        }

        private static readonly PROPERTYKEY PKEY_Device_FriendlyName = new PROPERTYKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        public static List<AudioDev> GetPlaybackDevices(out string defaultId)
        {
            defaultId = "";
            var list = new List<AudioDev>();
            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorCom();
                IMMDevice defDev;
                if (enumerator.GetDefaultAudioEndpoint(0, 0, out defDev) == 0 && defDev != null)
                {
                    defDev.GetId(out defaultId);
                    Marshal.ReleaseComObject(defDev);
                }

                IMMDeviceCollection col;
                if (enumerator.EnumAudioEndpoints(0, 1, out col) == 0 && col != null) // eRender=0, DEVICE_STATE_ACTIVE=1
                {
                    uint count;
                    col.GetCount(out count);
                    for (uint i = 0; i < count; i++)
                    {
                        IMMDevice dev;
                        if (col.Item(i, out dev) == 0 && dev != null)
                        {
                            string id;
                            dev.GetId(out id);
                            string name = GetFriendlyName(dev) ?? id;
                            list.Add(new AudioDev { Id = id, Name = name });
                            Marshal.ReleaseComObject(dev);
                        }
                    }
                    Marshal.ReleaseComObject(col);
                }
                Marshal.ReleaseComObject(enumerator);
            }
            catch { }
            return list;
        }

        private static string GetFriendlyName(IMMDevice dev)
        {
            try
            {
                IPropertyStore store;
                if (dev.OpenPropertyStore(0, out store) == 0 && store != null)
                {
                    var key = PKEY_Device_FriendlyName;
                    PROPVARIANT pv;
                    if (store.GetValue(ref key, out pv) == 0 && pv.vt == 31 && pv.p != IntPtr.Zero) // VT_LPWSTR = 31
                    {
                        string s = Marshal.PtrToStringUni(pv.p);
                        Marshal.ReleaseComObject(store);
                        return s;
                    }
                    Marshal.ReleaseComObject(store);
                }
            }
            catch { }
            return null;
        }

        public static void SetDefaultDevice(string deviceId)
        {
            if (string.IsNullOrEmpty(deviceId)) return;
            try
            {
                var policy = (IPolicyConfig)new PolicyConfigClient();
                policy.SetDefaultEndpoint(deviceId, 0); // eConsole
                policy.SetDefaultEndpoint(deviceId, 1); // eMultimedia
                policy.SetDefaultEndpoint(deviceId, 2); // eCommunications
                Marshal.ReleaseComObject(policy);
            }
            catch { }
        }
    }

    internal static class Program
    {
        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;
        private static volatile bool _forceRefresh;

        [STAThread]
        public static void Main(string[] args)
        {
            RunAsync(args).GetAwaiter().GetResult();
        }

        private static async Task RunAsync(string[] args)
        {
            string port = null;
            string pluginUuid = null;
            string registerEvent = null;

            for (int i = 0; i < args.Length - 1; i++)
            {
                string key = args[i].TrimStart('-').ToLowerInvariant();
                if (key == "port") port = args[i + 1];
                else if (key == "pluginuuid") pluginUuid = args[i + 1];
                else if (key == "registerevent") registerEvent = args[i + 1];
            }

            if (string.IsNullOrEmpty(port) || string.IsNullOrEmpty(pluginUuid) || string.IsNullOrEmpty(registerEvent))
                return;

            using (_ws = new ClientWebSocket())
            {
                var uri = new Uri("ws://127.0.0.1:" + port);
                await _ws.ConnectAsync(uri, CancellationToken.None).ConfigureAwait(false);

                await SendJsonAsync(new Dictionary<string, object>
                {
                    { "event", registerEvent },
                    { "uuid", pluginUuid }
                }).ConfigureAwait(false);

                var cts = new CancellationTokenSource();
                var loopTask = UpdateLoopAsync(cts.Token);
                await ReceiveLoopAsync(cts.Token).ConfigureAwait(false);
                cts.Cancel();
                try { await loopTask.ConfigureAwait(false); } catch { }
            }
        }

        private static async Task ReceiveLoopAsync(CancellationToken ct)
        {
            var buffer = new byte[65536];
            var ms = new MemoryStream();

            while (_ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                        return;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                string raw = Encoding.UTF8.GetString(ms.ToArray());
                await HandleMessageAsync(raw).ConfigureAwait(false);
            }
        }

        private static async Task HandleMessageAsync(string raw)
        {
            try
            {
                var msg = Json.Deserialize<Dictionary<string, object>>(raw);
                if (msg == null || !msg.ContainsKey("event")) return;

                string evt = msg["event"] as string;
                string context = msg.ContainsKey("context") ? msg["context"] as string : null;
                if (string.IsNullOrEmpty(context)) return;

                if (evt == "willAppear")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    ApplySettings(state, msg);
                    state.LastSig = "";
                    _forceRefresh = true;
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "didReceiveSettings")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    ApplySettings(state, msg);
                    state.LastSig = "";
                    _forceRefresh = true;
                }
                else if (evt == "keyDown")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    ToggleAudio(state);
                    state.LastSig = "";
                    _forceRefresh = true;
                }
                else if (evt == "propertyInspectorDidAppear" || evt == "sendToPlugin")
                {
                    await SendDevicesToPiAsync(context).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private static void ApplySettings(ContextState state, Dictionary<string, object> msg)
        {
            try
            {
                if (!msg.ContainsKey("payload")) return;
                var payload = msg["payload"] as Dictionary<string, object>;
                if (payload == null || !payload.ContainsKey("settings")) return;
                var settings = payload["settings"] as Dictionary<string, object>;
                if (settings == null) return;

                if (settings.ContainsKey("devA")) state.DevA = settings["devA"] as string ?? "";
                if (settings.ContainsKey("devB")) state.DevB = settings["devB"] as string ?? "";
            }
            catch { }
        }

        private static void ResolveTargets(ContextState state, List<AudioDev> devs, out AudioDev a, out AudioDev b)
        {
            a = null;
            b = null;
            foreach (var d in devs)
            {
                if (!string.IsNullOrEmpty(state.DevA) && string.Equals(d.Id, state.DevA, StringComparison.OrdinalIgnoreCase)) a = d;
                if (!string.IsNullOrEmpty(state.DevB) && string.Equals(d.Id, state.DevB, StringComparison.OrdinalIgnoreCase)) b = d;
            }
            if (a == null) a = devs.Find(d => d.Name.IndexOf("Voicemeeter Input", StringComparison.OrdinalIgnoreCase) >= 0);
            if (b == null) b = devs.Find(d => d.Name.IndexOf("LG SP2W", StringComparison.OrdinalIgnoreCase) >= 0);
            if (a == null && devs.Count > 0) a = devs[0];
            if (b == null && devs.Count > 1) b = devs[1];
        }

        private static void ToggleAudio(ContextState state)
        {
            string defId;
            var devs = CoreAudio.GetPlaybackDevices(out defId);
            AudioDev a, b;
            ResolveTargets(state, devs, out a, out b);
            if (a == null || b == null) return;

            string nextId = string.Equals(defId, a.Id, StringComparison.OrdinalIgnoreCase) ? b.Id : a.Id;
            CoreAudio.SetDefaultDevice(nextId);
        }

        private static async Task SendDevicesToPiAsync(string context)
        {
            string defId;
            var devs = CoreAudio.GetPlaybackDevices(out defId);
            var list = new List<Dictionary<string, object>>();
            foreach (var d in devs)
            {
                list.Add(new Dictionary<string, object> { { "id", d.Id }, { "name", d.Name } });
            }

            await SendJsonAsync(new Dictionary<string, object>
            {
                { "action", "com.streamcraft.audioswitch.toggle" },
                { "event", "sendToPropertyInspector" },
                { "context", context },
                { "payload", new Dictionary<string, object> { { "devices", list } } }
            }).ConfigureAwait(false);
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            DateTime last = DateTime.MinValue;
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty && (_forceRefresh || (DateTime.UtcNow - last).TotalSeconds >= 2))
                {
                    _forceRefresh = false;
                    last = DateTime.UtcNow;

                    string defId;
                    var devs = CoreAudio.GetPlaybackDevices(out defId);
                    var active = devs.Find(d => string.Equals(d.Id, defId, StringComparison.OrdinalIgnoreCase));
                    string activeName = active != null ? active.Name : "Sin audio";

                    foreach (var kv in Contexts)
                    {
                        await UpdateContextAsync(kv.Value, activeName).ConfigureAwait(false);
                    }
                }
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, string activeName)
        {
            if (activeName == ctx.LastSig) return;
            ctx.LastSig = activeName;

            string b64 = RenderPngBase64(activeName);
            await SendJsonAsync(new Dictionary<string, object>
            {
                { "event", "setImage" },
                { "context", ctx.ContextId },
                {
                    "payload", new Dictionary<string, object>
                    {
                        { "image", "data:image/png;base64," + b64 },
                        { "target", 0 }
                    }
                }
            }).ConfigureAwait(false);
        }

        private static string RenderPngBase64(string activeName)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                string lower = activeName.ToLowerInvariant();
                bool isVm = lower.Contains("voicemeeter");
                bool isLg = lower.Contains("lg");

                Color accent = isVm
                    ? Color.FromArgb(56, 189, 248)  // Cyan/Blue for Voicemeeter
                    : (isLg ? Color.FromArgb(251, 146, 60) : Color.FromArgb(74, 222, 128)); // Orange for LG

                string shortName = isVm ? "VOICEMEETER" : (isLg ? "PARLANTES LG" : activeName);

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(170, 180, 195)))
                using (var topFont = new Font("Segoe UI", 11f, FontStyle.Bold))
                using (var mainFont = new Font("Segoe UI", 15f, FontStyle.Bold))
                using (var botFont = new Font("Segoe UI", 9.5f, FontStyle.Regular))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString("AUDIO ACTIVO", topFont, accBrush, new RectangleF(4, 18, 136, 22), sf);
                    g.DrawString(shortName, mainFont, whiteBrush, new RectangleF(8, 46, 128, 56), sf);
                    g.DrawString("⇄ Pulsa para cambiar", botFont, dimBrush, new RectangleF(4, 108, 136, 24), sf);
                }

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static async Task SendJsonAsync(object payload)
        {
            if (_ws == null || _ws.State != WebSocketState.Open) return;
            string json = Json.Serialize(payload);
            byte[] bytes = Encoding.UTF8.GetBytes(json);

            await SendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_ws.State == WebSocketState.Open)
                {
                    await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            finally
            {
                SendLock.Release();
            }
        }
    }
}
