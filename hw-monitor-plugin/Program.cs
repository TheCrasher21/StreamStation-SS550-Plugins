using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace HwMonitorPlugin
{
    internal enum MonitorKind
    {
        Cpu,
        Gpu,
        Ram
    }

    internal class ContextState
    {
        public string ContextId;
        public MonitorKind Kind;
        public int Mode;
        public string LastSig = "";
    }

    internal struct HwMetrics
    {
        public int CpuUsage; // -1 if unavailable
        public int CpuTemp;  // -1 if unavailable
        public int GpuUsage; // -1 if unavailable
        public int GpuTemp;  // -1 if unavailable
        public int RamUsage;
        public double RamUsedGb;
        public double RamTotalGb;
        public double RamFreeGb;
    }

    internal static class NativeMem
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        public struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);
    }

    internal static class Program
    {
        private const string ActionCpu = "com.streamcraft.hwmonitor.cpu";
        private const string ActionGpu = "com.streamcraft.hwmonitor.gpu";
        private const string ActionRam = "com.streamcraft.hwmonitor.ram";

        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;
        private static PerformanceCounter _cpuCounter;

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

            try
            {
                _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total");
                _cpuCounter.NextValue();
            }
            catch { }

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
                string action = msg.ContainsKey("action") ? msg["action"] as string : null;
                if (string.IsNullOrEmpty(context)) return;

                if (evt == "willAppear")
                {
                    MonitorKind kind = MonitorKind.Cpu;
                    if (string.Equals(action, ActionGpu, StringComparison.OrdinalIgnoreCase))
                        kind = MonitorKind.Gpu;
                    else if (string.Equals(action, ActionRam, StringComparison.OrdinalIgnoreCase))
                        kind = MonitorKind.Ram;

                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id, Kind = kind });
                    state.Kind = kind;
                    state.LastSig = "";
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "keyDown")
                {
                    ContextState state;
                    if (Contexts.TryGetValue(context, out state))
                    {
                        if (state.Kind == MonitorKind.Ram)
                            state.Mode = (state.Mode + 1) % 2;
                        state.LastSig = "";
                    }
                }
            }
            catch
            {
            }
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty)
                {
                    var metrics = ReadMetrics();
                    foreach (var kv in Contexts)
                    {
                        await UpdateContextAsync(kv.Value, metrics).ConfigureAwait(false);
                    }
                }

                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, HwMetrics m)
        {
            string sig;
            string b64;
            if (ctx.Kind == MonitorKind.Ram)
            {
                sig = string.Format("RAM|{0}|{1}|{2:0.0}|{3:0.0}", ctx.Mode, m.RamUsage, m.RamUsedGb, m.RamFreeGb);
                if (sig == ctx.LastSig) return;
                ctx.LastSig = sig;
                b64 = RenderRamPngBase64(ctx.Mode, m);
            }
            else
            {
                int usage = ctx.Kind == MonitorKind.Cpu ? m.CpuUsage : m.GpuUsage;
                int temp = ctx.Kind == MonitorKind.Cpu ? m.CpuTemp : m.GpuTemp;

                sig = string.Format("{0}|{1}|{2}", ctx.Kind, usage, temp);
                if (sig == ctx.LastSig) return;
                ctx.LastSig = sig;
                b64 = RenderPngBase64(ctx.Kind, usage, temp);
            }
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

        private static HwMetrics ReadMetrics()
        {
            var m = new HwMetrics { CpuUsage = -1, CpuTemp = -1, GpuUsage = -1, GpuTemp = -1 };

            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("MAHMSharedMemory", MemoryMappedFileRights.Read))
                {
                    uint sig, hdrSize, numEntries, entrySize;
                    using (var hdr = mmf.CreateViewAccessor(0, 32, MemoryMappedFileAccess.Read))
                    {
                        sig = hdr.ReadUInt32(0);
                        hdrSize = hdr.ReadUInt32(8);
                        numEntries = hdr.ReadUInt32(12);
                        entrySize = hdr.ReadUInt32(16);
                    }

                    if (sig == 0x4D41484D && entrySize >= 1304 && numEntries > 0)
                    {
                        byte[] nameBuf = new byte[260];
                        using (var view = mmf.CreateViewAccessor(hdrSize, (long)numEntries * entrySize, MemoryMappedFileAccess.Read))
                        {
                            for (uint i = 0; i < numEntries; i++)
                            {
                                long off = (long)i * entrySize;
                                view.ReadArray(off, nameBuf, 0, 260);
                                int z = Array.IndexOf(nameBuf, (byte)0);
                                string name = Encoding.Default.GetString(nameBuf, 0, z >= 0 ? z : 260);

                                float val = view.ReadSingle(off + 1300);
                                if (float.IsNaN(val) || float.IsInfinity(val) || val < 0 || val > 200)
                                    continue;

                                if (name.Equals("CPU usage", StringComparison.OrdinalIgnoreCase))
                                    m.CpuUsage = (int)Math.Round(val);
                                else if (name.Equals("CPU temperature", StringComparison.OrdinalIgnoreCase))
                                    m.CpuTemp = (int)Math.Round(val);
                                else if (name.Equals("GPU usage", StringComparison.OrdinalIgnoreCase))
                                    m.GpuUsage = (int)Math.Round(val);
                                else if (name.Equals("GPU temperature", StringComparison.OrdinalIgnoreCase))
                                    m.GpuTemp = (int)Math.Round(val);
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            if (m.CpuUsage < 0 && _cpuCounter != null)
            {
                try { m.CpuUsage = (int)Math.Round(_cpuCounter.NextValue()); } catch { }
            }

            try
            {
                var mem = new NativeMem.MEMORYSTATUSEX
                {
                    dwLength = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(NativeMem.MEMORYSTATUSEX))
                };
                if (NativeMem.GlobalMemoryStatusEx(ref mem) && mem.ullTotalPhys > 0)
                {
                    m.RamTotalGb = mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    m.RamFreeGb = mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                    m.RamUsedGb = m.RamTotalGb - m.RamFreeGb;
                    m.RamUsage = (int)Math.Round((m.RamUsedGb / m.RamTotalGb) * 100.0);
                }
            }
            catch { }

            return m;
        }

        private static string RenderRamPngBase64(int mode, HwMetrics m)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color titleAccent = Color.FromArgb(96, 165, 250); // Blue for RAM
                Color barColor;
                if (m.RamUsage >= 90)
                    barColor = Color.FromArgb(248, 113, 113);
                else if (m.RamUsage >= 75)
                    barColor = Color.FromArgb(250, 204, 21);
                else
                    barColor = Color.FromArgb(74, 222, 128);

                string usageStr = m.RamUsage + "%";
                string subStr = mode == 1
                    ? string.Format("{0:0.0} GB free", m.RamFreeGb)
                    : string.Format("{0:0.0} / {1:0} GB", m.RamUsedGb, m.RamTotalGb);

                using (var titleBrush = new SolidBrush(titleAccent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var subBrush = new SolidBrush(barColor))
                using (var trackBrush = new SolidBrush(Color.FromArgb(42, 48, 60)))
                using (var titleFont = new Font("Segoe UI", 13f, FontStyle.Bold))
                using (var valFont = new Font("Segoe UI", 23f, FontStyle.Bold))
                using (var subFont = new Font("Segoe UI", 13f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(titleBrush, 16, 10, 112, 4);
                    g.DrawString("RAM", titleFont, titleBrush, new RectangleF(0, 16, 144, 24), sf);
                    g.DrawString(usageStr, valFont, whiteBrush, new RectangleF(0, 40, 144, 38), sf);
                    g.DrawString(subStr, subFont, subBrush, new RectangleF(4, 80, 136, 32), sf);

                    int barX = 16, barY = 120, barW = 112, barH = 8;
                    g.FillRectangle(trackBrush, barX, barY, barW, barH);
                    if (m.RamUsage > 0)
                    {
                        int fillW = (int)Math.Round(barW * Math.Min(100, m.RamUsage) / 100.0);
                        g.FillRectangle(subBrush, barX, barY, fillW, barH);
                    }
                }

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static string RenderPngBase64(MonitorKind kind, int usage, int temp)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color baseAccent = kind == MonitorKind.Cpu
                    ? Color.FromArgb(217, 70, 239)  // Magenta/Purple for CPU
                    : Color.FromArgb(34, 211, 238); // Cyan for GPU

                int warnTemp = kind == MonitorKind.Cpu ? 75 : 70;
                int critTemp = kind == MonitorKind.Cpu ? 85 : 83;

                Color tempColor;
                if (temp < 0)
                    tempColor = Color.FromArgb(130, 140, 158);
                else if (temp >= critTemp)
                    tempColor = Color.FromArgb(248, 113, 113); // Hot Red
                else if (temp >= warnTemp)
                    tempColor = Color.FromArgb(250, 204, 21);  // Warm Yellow
                else
                    tempColor = Color.FromArgb(74, 222, 128);  // Cool Green

                string title = kind == MonitorKind.Cpu ? "CPU" : "GPU";
                string usageStr = usage >= 0 ? (usage + "%") : "--%";
                string tempStr = temp >= 0 ? (temp + "°C") : "--°C";

                using (var titleBrush = new SolidBrush(baseAccent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var tempBrush = new SolidBrush(tempColor))
                using (var trackBrush = new SolidBrush(Color.FromArgb(42, 48, 60)))
                using (var titleFont = new Font("Segoe UI", 13f, FontStyle.Bold))
                using (var valFont = new Font("Segoe UI", 23f, FontStyle.Bold))
                using (var subFont = new Font("Segoe UI", 18f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    // Top accent bar + title
                    g.FillRectangle(titleBrush, 16, 10, 112, 4);
                    g.DrawString(title, titleFont, titleBrush, new RectangleF(0, 16, 144, 24), sf);

                    // Usage %
                    g.DrawString(usageStr, valFont, whiteBrush, new RectangleF(0, 40, 144, 38), sf);

                    // Temperature °C
                    g.DrawString(tempStr, subFont, tempBrush, new RectangleF(0, 80, 144, 32), sf);

                    // Bottom usage bar
                    int barX = 16, barY = 120, barW = 112, barH = 8;
                    g.FillRectangle(trackBrush, barX, barY, barW, barH);
                    if (usage > 0)
                    {
                        int fillW = (int)Math.Round(barW * Math.Min(100, usage) / 100.0);
                        g.FillRectangle(titleBrush, barX, barY, fillW, barH);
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
