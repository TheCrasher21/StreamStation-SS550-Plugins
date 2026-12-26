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
using Microsoft.Win32.SafeHandles;

namespace InzoneBatteryPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public string LastSig = "";
    }

    internal struct BatterySnapshot
    {
        public bool DongleFound;
        public bool Connected;
        public int LeftPct;   // -1 if unavailable
        public int RightPct;  // -1 if unavailable
        public int CasePct;   // -1 if unavailable
        public bool CaseCached;
    }

    internal static class HidNative
    {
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

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [DllImport("hid.dll")]
        public static extern void HidD_GetHidGuid(out Guid hidGuid);

        [DllImport("hid.dll")]
        public static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);

        [DllImport("hid.dll")]
        public static extern bool HidD_FreePreparsedData(IntPtr p);

        [DllImport("hid.dll")]
        public static extern int HidP_GetCaps(IntPtr p, out HIDP_CAPS caps);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid g, string e, IntPtr hw, uint f);

        [DllImport("setupapi.dll")]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, uint idx, ref SP_DEVICE_INTERFACE_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Auto)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref SP_DEVICE_INTERFACE_DATA d, ref SP_DEVICE_INTERFACE_DETAIL_DATA det, int sz, out int req, IntPtr inf);

        [DllImport("setupapi.dll")]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string fn, uint acc, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    }

    internal static class Program
    {
        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;
        private static volatile bool _forcePoll;
        private static int _lastKnownCasePct = -1;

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
                HandleMessage(raw);
            }
        }

        private static void HandleMessage(string raw)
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
                    state.LastSig = "";
                    _forcePoll = true;
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "keyDown")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.LastSig = "";
                    _forcePoll = true;
                }
            }
            catch
            {
            }
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            DateTime lastPoll = DateTime.MinValue;
            BatterySnapshot current = new BatterySnapshot { LeftPct = -1, RightPct = -1, CasePct = -1 };

            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty && (_forcePoll || (DateTime.UtcNow - lastPoll).TotalSeconds >= 10))
                {
                    _forcePoll = false;
                    lastPoll = DateTime.UtcNow;
                    current = QueryInzoneBattery();

                    foreach (var kv in Contexts)
                    {
                        await UpdateContextAsync(kv.Value, current).ConfigureAwait(false);
                    }
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, BatterySnapshot snap)
        {
            string sig = string.Format("{0}|{1}|{2}|{3}|{4}|{5}",
                snap.DongleFound, snap.Connected, snap.LeftPct, snap.RightPct, snap.CasePct, snap.CaseCached);

            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            string b64 = RenderPngBase64(snap);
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

        private static string FindInzoneControlPath()
        {
            Guid hidGuid;
            HidNative.HidD_GetHidGuid(out hidGuid);
            IntPtr set = HidNative.SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, 0x12);
            if (set == IntPtr.Zero || set.ToInt64() == -1) return null;

            try
            {
                var ifData = new HidNative.SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf(typeof(HidNative.SP_DEVICE_INTERFACE_DATA))
                };

                for (uint i = 0; HidNative.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref ifData); i++)
                {
                    var det = new HidNative.SP_DEVICE_INTERFACE_DETAIL_DATA
                    {
                        cbSize = IntPtr.Size == 8 ? 8 : 6
                    };
                    int req;
                    if (HidNative.SetupDiGetDeviceInterfaceDetail(set, ref ifData, ref det, 1024, out req, IntPtr.Zero))
                    {
                        string path = det.DevicePath;
                        if (path.IndexOf("vid_054c", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        using (var h = HidNative.CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero))
                        {
                            IntPtr pp;
                            if (!h.IsInvalid && HidNative.HidD_GetPreparsedData(h, out pp))
                            {
                                HidNative.HIDP_CAPS caps;
                                HidNative.HidP_GetCaps(pp, out caps);
                                HidNative.HidD_FreePreparsedData(pp);

                                if (caps.UsagePage == 0xFF04 &&
                                    caps.InputReportByteLength == 64 &&
                                    caps.OutputReportByteLength == 64)
                                {
                                    return path;
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                HidNative.SetupDiDestroyDeviceInfoList(set);
            }

            return null;
        }

        private static BatterySnapshot QueryInzoneBattery()
        {
            var snap = new BatterySnapshot
            {
                DongleFound = false,
                Connected = false,
                LeftPct = -1,
                RightPct = -1,
                CasePct = _lastKnownCasePct,
                CaseCached = _lastKnownCasePct >= 0
            };

            string path = FindInzoneControlPath();
            if (string.IsNullOrEmpty(path))
                return snap;

            snap.DongleFound = true;

            try
            {
                using (var h = HidNative.CreateFile(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero))
                {
                    if (h.IsInvalid) return snap;

                    using (var fs = new FileStream(h, FileAccess.ReadWrite, 64, true))
                    {
                        byte[] pkt = new byte[64];
                        pkt[0] = 0x02;
                        pkt[1] = 0x0C; // 12 payload bytes
                        pkt[2] = 0x01; pkt[3] = 0x00; pkt[4] = 0xFC; pkt[5] = 0x08;
                        pkt[6] = 0x96; pkt[7] = 0xC3; pkt[8] = 0x41; pkt[9] = 0x04;
                        pkt[10] = 0x01; pkt[11] = 0x01; pkt[12] = 0x00;
                        pkt[13] = 0xA0; // checksum

                        fs.Write(pkt, 0, 64);
                        fs.Flush();

                        for (int tries = 0; tries < 5; tries++)
                        {
                            byte[] inBuf = new byte[64];
                            var ar = fs.BeginRead(inBuf, 0, 64, null, null);
                            if (!ar.AsyncWaitHandle.WaitOne(450))
                                break;

                            int n = fs.EndRead(ar);
                            if (n >= 19 && inBuf[0] == 0x02 && inBuf[1] >= 16 &&
                                inBuf[6] == 0x96 && inBuf[7] == 0xC3 &&
                                inBuf[9] == 0x04 && (inBuf[10] == 0x10 || inBuf[10] == 0x20))
                            {
                                snap.Connected = true;
                                int l = inBuf[14];
                                int r = inBuf[16];
                                int c = inBuf[18];

                                snap.LeftPct = (l <= 100) ? l : -1;
                                snap.RightPct = (r <= 100) ? r : -1;

                                if (c <= 100)
                                {
                                    snap.CasePct = c;
                                    snap.CaseCached = false;
                                    _lastKnownCasePct = c;
                                }
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return snap;
        }

        private static string RenderPngBase64(BatterySnapshot snap)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                // Top-left: L (0, 0, 71, 71)
                DrawCell(g, 0, 0, 71, 71, "L", snap.LeftPct, false, snap.DongleFound);

                // Top-right: R (73, 0, 71, 71)
                DrawCell(g, 73, 0, 71, 71, "R", snap.RightPct, false, snap.DongleFound);

                // Bottom: Case (0, 73, 144, 71)
                string caseLabel = snap.DongleFound
                    ? (snap.CaseCached ? "CAJA *" : "CAJA")
                    : "SIN DONGLE";
                DrawCell(g, 0, 73, 144, 71, caseLabel, snap.CasePct, true, snap.DongleFound);

                // Clean divider lines matching user's diagram (T-split)
                using (var pen = new Pen(Color.FromArgb(65, 75, 92), 2))
                {
                    g.DrawLine(pen, 72, 4, 72, 72);
                    g.DrawLine(pen, 4, 72, 140, 72);
                }

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static void DrawCell(Graphics g, int x, int y, int w, int h, string label, int pct, bool isBottom, bool dongleFound)
        {
            Color accent;
            if (!dongleFound)
                accent = Color.FromArgb(239, 83, 80);
            else if (pct < 0)
                accent = Color.FromArgb(120, 130, 148);
            else if (pct >= 50)
                accent = Color.FromArgb(74, 222, 128);
            else if (pct >= 20)
                accent = Color.FromArgb(250, 204, 21);
            else
                accent = Color.FromArgb(248, 113, 113);

            string valText = pct >= 0 ? (pct + "%") : "--";

            using (var accBrush = new SolidBrush(accent))
            using (var lblFont = new Font("Segoe UI", isBottom ? 10.5f : 11f, FontStyle.Bold))
            using (var valFont = new Font("Segoe UI", isBottom ? 22f : (pct == 100 ? 17.5f : 20f), FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.DrawString(label, lblFont, accBrush, new RectangleF(x, y + 6, w, 20), sf);
                g.DrawString(valText, valFont, accBrush, new RectangleF(x, y + 24, w, h - 28), sf);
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
