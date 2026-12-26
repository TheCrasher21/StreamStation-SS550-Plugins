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
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32.SafeHandles;

namespace BtBatteryPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public bool IsPhoneAction;
        public string SelectedId = "auto";
        public string SelectedName = "";
        public string LastSig = "";
    }

    internal class BtDeviceInfo
    {
        public string Id;
        public string Name;
        public int Pct; // -1 if unknown
        public bool Charging;
        public bool IsSony;
    }

    internal static class NativePnp
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct DEVPROPKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVINFO_DATA
        {
            public uint cbSize;
            public Guid ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        public struct SP_DEVICE_INTERFACE_DETAIL_DATA
        {
            public int cbSize;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)]
            public string DevicePath;
        }

        public static readonly DEVPROPKEY DEVPKEY_NAME = new DEVPROPKEY
        {
            fmtid = new Guid("B725F130-47EF-101A-A5F1-02608C9EEBAC"),
            pid = 10
        };

        public static readonly DEVPROPKEY DEVPKEY_Device_FriendlyName = new DEVPROPKEY
        {
            fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
            pid = 14
        };

        public static readonly DEVPROPKEY DEVPKEY_Device_BatteryLevel = new DEVPROPKEY
        {
            fmtid = new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"),
            pid = 2
        };

        [DllImport("setupapi.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SetupDiGetClassDevs(IntPtr classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll")]
        public static extern bool SetupDiEnumDeviceInfo(IntPtr devInfoSet, uint memberIndex, ref SP_DEVINFO_DATA devInfoData);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto)]
        public static extern bool SetupDiGetDeviceInstanceId(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData, StringBuilder instanceId, int size, out int reqSize);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto)]
        public static extern bool SetupDiGetDeviceProperty(IntPtr devInfoSet, ref SP_DEVINFO_DATA devInfoData, ref DEVPROPKEY propertyKey, out uint propertyType, byte[] propertyBuffer, int propertyBufferSize, out int requiredSize, uint flags);

        [DllImport("setupapi.dll")]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, uint idx, ref SP_DEVICE_INTERFACE_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA d, ref SP_DEVICE_INTERFACE_DETAIL_DATA det, int sz, out int req, IntPtr inf);

        [DllImport("setupapi.dll")]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr devInfoSet);

        [DllImport("hid.dll")]
        public static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("hid.dll", SetLastError = true)]
        public static extern bool HidD_GetFeature(SafeFileHandle h, byte[] buf, int len);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string fn, uint acc, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    }

    internal static class Program
    {
        private const string ActionPhone = "com.streamcraft.btbattery.phone";

        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;
        private static volatile bool _forceRefresh;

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
                string action = msg.ContainsKey("action") ? msg["action"] as string : null;
                if (string.IsNullOrEmpty(context)) return;

                bool isPhone = string.Equals(action, ActionPhone, StringComparison.OrdinalIgnoreCase);

                if (evt == "willAppear")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id, IsPhoneAction = isPhone });
                    state.IsPhoneAction = isPhone;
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
                    state.LastSig = "";
                    _forceRefresh = true;
                }
                else if (evt == "propertyInspectorDidAppear" || evt == "sendToPlugin")
                {
                    await SendDeviceListToPiAsync(context).ConfigureAwait(false);
                }
            }
            catch
            {
            }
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

                if (settings.ContainsKey("deviceId"))
                    state.SelectedId = (settings["deviceId"] as string ?? "auto").Trim();
                if (settings.ContainsKey("deviceName"))
                    state.SelectedName = (settings["deviceName"] as string ?? "").Trim();
            }
            catch { }
        }

        private static async Task SendDeviceListToPiAsync(string context)
        {
            var devices = ScanAllDevices();
            var list = new List<Dictionary<string, object>>();
            foreach (var d in devices)
            {
                list.Add(new Dictionary<string, object>
                {
                    { "id", d.Id },
                    { "name", d.Name },
                    { "pct", d.Pct }
                });
            }

            await SendJsonAsync(new Dictionary<string, object>
            {
                { "action", "com.streamcraft.btbattery.device" },
                { "event", "sendToPropertyInspector" },
                { "context", context },
                {
                    "payload", new Dictionary<string, object>
                    {
                        { "devices", list }
                    }
                }
            }).ConfigureAwait(false);
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            DateTime lastScan = DateTime.MinValue;
            List<BtDeviceInfo> cached = new List<BtDeviceInfo>();

            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty && (_forceRefresh || (DateTime.UtcNow - lastScan).TotalSeconds >= 6))
                {
                    _forceRefresh = false;
                    lastScan = DateTime.UtcNow;
                    cached = ScanAllDevices();

                    foreach (var kv in Contexts)
                    {
                        if (kv.Value.IsPhoneAction)
                            await UpdatePhoneContextAsync(kv.Value).ConfigureAwait(false);
                        else
                            await UpdateContextAsync(kv.Value, cached).ConfigureAwait(false);
                    }
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, List<BtDeviceInfo> devices)
        {
            BtDeviceInfo target = null;
            if (string.IsNullOrEmpty(ctx.SelectedId) || ctx.SelectedId == "auto")
            {
                if (devices.Count > 0) target = devices[0];
            }
            else
            {
                foreach (var d in devices)
                {
                    if (string.Equals(d.Id, ctx.SelectedId, StringComparison.OrdinalIgnoreCase))
                    {
                        target = d;
                        break;
                    }
                }
            }

            string name = target != null ? target.Name : (!string.IsNullOrEmpty(ctx.SelectedName) ? ctx.SelectedName : "Sin dispositivo");
            int pct = target != null ? target.Pct : -1;
            bool charging = target != null && target.Charging;
            bool isSony = target != null && target.IsSony;
            bool connected = target != null;

            string sig = string.Format("{0}|{1}|{2}|{3}|{4}", connected, name, pct, charging, isSony);
            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            string b64 = RenderPngBase64(connected, name, pct, charging, isSony, false);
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

        private static async Task UpdatePhoneContextAsync(ContextState ctx)
        {
            var phone = ReadPhoneLinkBattery();
            string sig = string.Format("PHONE|{0}|{1}|{2}|{3}", phone.Id, phone.Name, phone.Pct, phone.Charging);
            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            bool connected = phone.Pct >= 0;
            string b64 = RenderPngBase64(connected, phone.Name, phone.Pct, phone.Charging, false, true);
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

        private static BtDeviceInfo ReadPhoneLinkBattery()
        {
            var info = new BtDeviceInfo { Id = "phone_link", Name = "Sin conexión", Pct = -1, Charging = false };
            try
            {
                string path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Packages\Microsoft.YourPhone_8wekyb3d8bbwe\LocalState\StartMenu\StartMenuCompanion.json");

                if (!File.Exists(path)) return info;
                string raw = File.ReadAllText(path, Encoding.UTF8);

                // Extract device name from "speak":"<name> - ..." or TextBlock
                var mSpeak = Regex.Match(raw, "\"speak\"\\s*:\\s*\"([^\"]+)\"");
                if (mSpeak.Success)
                {
                    string speak = Regex.Unescape(mSpeak.Groups[1].Value);
                    int dash = speak.IndexOf(" - ", StringComparison.Ordinal);
                    info.Name = dash > 0 ? speak.Substring(0, dash).Trim() : speak.Trim();
                }

                // Extract battery % from tooltip/altText/TextBlock (e.g. "48 % de batería restante" or "48 %")
                var mPct = Regex.Match(raw, "\"tooltip\"\\s*:\\s*\"(\\d{1,3})\\s*%[^\"]*\"");
                if (!mPct.Success)
                    mPct = Regex.Match(raw, "\"text\"\\s*:\\s*\"(\\d{1,3})\\s*%\"");
                if (mPct.Success)
                {
                    int pct;
                    if (int.TryParse(mPct.Groups[1].Value, out pct) && pct >= 0 && pct <= 100)
                        info.Pct = pct;
                }

                if (raw.IndexOf("cargando", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    raw.IndexOf("charging", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    info.Charging = true;
                }
            }
            catch { }
            return info;
        }

        private static List<BtDeviceInfo> ScanAllDevices()
        {
            var result = new List<BtDeviceInfo>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Sony DualSense / DualShock 4 controllers via HID
            foreach (var sony in ScanSonyControllers())
            {
                if (seenIds.Add(sony.Id))
                    result.Add(sony);
            }

            // 2. Windows PnP Bluetooth devices exposing DEVPKEY_Device_BatteryLevel
            foreach (var bt in ScanWindowsPnpBatteries())
            {
                if (seenIds.Add(bt.Id))
                    result.Add(bt);
            }

            return result;
        }

        private static List<BtDeviceInfo> ScanSonyControllers()
        {
            var list = new List<BtDeviceInfo>();
            Guid hidGuid;
            NativePnp.HidD_GetHidGuid(out hidGuid);
            // DIGCF_PRESENT | DIGCF_DEVICEINTERFACE (0x12)
            IntPtr set = NativePnp.SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, 0x12);
            if (set == IntPtr.Zero || set.ToInt64() == -1) return list;

            try
            {
                var ifData = new NativePnp.SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf(typeof(NativePnp.SP_DEVICE_INTERFACE_DATA))
                };

                for (uint i = 0; NativePnp.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
                {
                    var det = new NativePnp.SP_DEVICE_INTERFACE_DETAIL_DATA { cbSize = IntPtr.Size == 8 ? 8 : 6 };
                    int req;
                    if (!NativePnp.SetupDiGetDeviceInterfaceDetail(set, ref ifData, ref det, 1024, out req, IntPtr.Zero))
                        continue;

                    string path = det.DevicePath;
                    string lower = path.ToLowerInvariant();
                    if (!lower.Contains("054c")) continue;

                    bool isDualSense = lower.Contains("0ce6") || lower.Contains("0df2");
                    bool isDs4 = lower.Contains("05c4") || lower.Contains("09cc");
                    if (!isDualSense && !isDs4) continue;

                    string modelName = lower.Contains("0df2") ? "DualSense Edge"
                        : (isDualSense ? "DualSense PS5" : "DualShock 4");

                    int pct = -1;
                    bool charging = false;
                    if (TryReadSonyPadBattery(path, isDualSense, out pct, out charging))
                    {
                        string id = isDualSense ? "sony_dualsense" : "sony_ds4";
                        list.Add(new BtDeviceInfo
                        {
                            Id = id,
                            Name = modelName,
                            Pct = pct,
                            Charging = charging,
                            IsSony = true
                        });
                        break;
                    }
                }
            }
            catch { }
            finally
            {
                NativePnp.SetupDiDestroyDeviceInfoList(set);
            }

            return list;
        }

        private static bool TryReadSonyPadBattery(string path, bool isDualSense, out int pct, out bool charging)
        {
            pct = -1;
            charging = false;

            try
            {
                using (var h = NativePnp.CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
                {
                    if (h.IsInvalid) return false;

                    // Request feature report 0x05 (DualSense) or 0x02 (DS4) so Bluetooth switches to extended report mode
                    byte[] feat = new byte[64];
                    feat[0] = isDualSense ? (byte)0x05 : (byte)0x02;
                    NativePnp.HidD_GetFeature(h, feat, feat.Length);

                    using (var fs = new FileStream(h, FileAccess.Read, 128, true))
                    {
                        for (int tries = 0; tries < 3; tries++)
                        {
                            byte[] buf = new byte[128];
                            var ar = fs.BeginRead(buf, 0, buf.Length, null, null);
                            if (!ar.AsyncWaitHandle.WaitOne(350)) return false;

                            int n = fs.EndRead(ar);
                            if (n <= 0) continue;

                            byte rid = buf[0];
                            if (isDualSense)
                            {
                                // BT extended report is 0x31 (len 78, battery at byte 54); USB is 0x01 (len 64, battery at byte 53)
                                if (rid == 0x31 && n > 54)
                                {
                                    int raw = buf[54];
                                    int level = raw & 0x0F;
                                    int state = (raw >> 4) & 0x0F;
                                    pct = Math.Min(100, level * 10 + 5);
                                    if (level >= 10 || state == 2) pct = 100;
                                    charging = (state == 1);
                                    return true;
                                }
                                if (rid == 0x01 && n == 64)
                                {
                                    int raw = buf[53];
                                    int level = raw & 0x0F;
                                    int state = (raw >> 4) & 0x0F;
                                    pct = Math.Min(100, level * 10 + 5);
                                    if (level >= 10 || state == 2) pct = 100;
                                    charging = (state == 1);
                                    return true;
                                }
                            }
                            else
                            {
                                // DualShock 4: USB rid=0x01 byte 30 | BT rid=0x11 byte 32
                                int idx = (rid == 0x11 && n > 32) ? 32 : (rid == 0x01 && n <= 64 && n > 30 ? 30 : -1);
                                if (idx >= 0)
                                {
                                    int raw = buf[idx];
                                    int level = raw & 0x0F;
                                    charging = (raw & 0x10) != 0;
                                    pct = charging ? Math.Min(100, level * 10) : Math.Min(100, level * 10 + 5);
                                    if (level >= 10) pct = 100;
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return false;
        }

        private static List<BtDeviceInfo> ScanWindowsPnpBatteries()
        {
            var list = new List<BtDeviceInfo>();
            // DIGCF_ALLCLASSES | DIGCF_PRESENT (0x06)
            IntPtr set = NativePnp.SetupDiGetClassDevs(IntPtr.Zero, null, IntPtr.Zero, 0x06);
            if (set == IntPtr.Zero || set.ToInt64() == -1) return list;

            try
            {
                var devData = new NativePnp.SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf(typeof(NativePnp.SP_DEVINFO_DATA)) };
                var sbId = new StringBuilder(512);
                byte[] buf = new byte[512];

                for (uint i = 0; NativePnp.SetupDiEnumDeviceInfo(set, i, ref devData); i++)
                {
                    uint propType;
                    int reqSize;
                    var batKey = NativePnp.DEVPKEY_Device_BatteryLevel;
                    if (!NativePnp.SetupDiGetDeviceProperty(set, ref devData, ref batKey, out propType, buf, buf.Length, out reqSize, 0))
                        continue;

                    if (reqSize < 1) continue;
                    int pct = buf[0];
                    if (pct > 100) continue;

                    sbId.Clear();
                    int idReq;
                    NativePnp.SetupDiGetDeviceInstanceId(set, ref devData, sbId, sbId.Capacity, out idReq);
                    string instId = sbId.ToString();

                    // Filter to Bluetooth / BTHLE / HID devices
                    string upper = instId.ToUpperInvariant();
                    if (!upper.StartsWith("BTH") && !upper.Contains("BTHLE"))
                        continue;

                    string name = GetStringProp(set, ref devData, NativePnp.DEVPKEY_Device_FriendlyName);
                    if (string.IsNullOrEmpty(name))
                        name = GetStringProp(set, ref devData, NativePnp.DEVPKEY_NAME);
                    if (string.IsNullOrEmpty(name))
                        name = "Bluetooth";

                    list.Add(new BtDeviceInfo
                    {
                        Id = instId,
                        Name = name,
                        Pct = pct,
                        Charging = false,
                        IsSony = false
                    });
                }
            }
            catch { }
            finally
            {
                NativePnp.SetupDiDestroyDeviceInfoList(set);
            }

            return list;
        }

        private static string GetStringProp(IntPtr set, ref NativePnp.SP_DEVINFO_DATA devData, NativePnp.DEVPROPKEY key)
        {
            byte[] buf = new byte[512];
            uint propType;
            int reqSize;
            if (NativePnp.SetupDiGetDeviceProperty(set, ref devData, ref key, out propType, buf, buf.Length, out reqSize, 0) && reqSize >= 2)
            {
                string s = Encoding.Unicode.GetString(buf, 0, reqSize);
                int idx = s.IndexOf('\0');
                return (idx >= 0 ? s.Substring(0, idx) : s).Trim();
            }
            return null;
        }

        private static string RenderPngBase64(bool connected, string name, int pct, bool charging, bool isSony, bool isPhone)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color headerColor = !connected
                    ? Color.FromArgb(120, 130, 148)
                    : (isPhone ? Color.FromArgb(52, 211, 153) : (isSony ? Color.FromArgb(56, 189, 248) : Color.FromArgb(96, 165, 250)));

                Color barColor;
                if (!connected || pct < 0)
                    barColor = Color.FromArgb(120, 130, 148);
                else if (pct >= 50)
                    barColor = Color.FromArgb(74, 222, 128);
                else if (pct >= 20)
                    barColor = Color.FromArgb(250, 204, 21);
                else
                    barColor = Color.FromArgb(248, 113, 113);

                string badge = isPhone ? "TELÉFONO" : (isSony ? "PLAYSTATION" : "BLUETOOTH");
                string pctStr = (connected && pct >= 0) ? (pct + "%" + (charging ? " ⚡" : "")) : "--";

                using (var hdrBrush = new SolidBrush(headerColor))
                using (var barBrush = new SolidBrush(barColor))
                using (var dimBrush = new SolidBrush(Color.FromArgb(200, 210, 225)))
                using (var trackBrush = new SolidBrush(Color.FromArgb(42, 48, 60)))
                using (var badgeFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var valFont = new Font("Segoe UI", 24f, FontStyle.Bold))
                using (var nameFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    g.FillRectangle(hdrBrush, 16, 10, 112, 4);
                    g.DrawString(badge, badgeFont, hdrBrush, new RectangleF(4, 16, 136, 22), sf);
                    g.DrawString(pctStr, valFont, barBrush, new RectangleF(4, 42, 136, 44), sf);
                    g.DrawString(name, nameFont, dimBrush, new RectangleF(6, 88, 132, 26), sf);

                    int barX = 16, barY = 120, barW = 112, barH = 8;
                    g.FillRectangle(trackBrush, barX, barY, barW, barH);
                    if (connected && pct > 0)
                    {
                        int fillW = (int)Math.Round(barW * Math.Min(100, pct) / 100.0);
                        g.FillRectangle(barBrush, barX, barY, fillW, barH);
                    }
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
