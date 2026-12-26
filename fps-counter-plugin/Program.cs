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

namespace FpsCounterPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public int Mode; // 0 = FPS + App, 1 = FPS + Frametime, 2 = FPS + Min/Max
        public int MinFps = int.MaxValue;
        public int MaxFps = 0;
        public string LastPidName = "";
        public string LastSignature = "";
    }

    internal struct RtssSample
    {
        public bool RtssRunning;
        public bool HasActiveApp;
        public int Fps;
        public double FrametimeMs;
        public string AppName;
    }

    internal static class NativeMethods
    {
        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    }

    internal static class Program
    {
        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;
        private static string[] _customIgnored = new string[0];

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
            {
                // Allow quick CLI test mode if run manually without Stream Station args
                if (args.Length > 0 && args[0] == "--test")
                {
                    var sample = ReadRtss();
                    Console.WriteLine("RTSS Running: {0}, Active: {1}, FPS: {2}, FT: {3:0.0}ms, App: {4}",
                        sample.RtssRunning, sample.HasActiveApp, sample.Fps, sample.FrametimeMs, sample.AppName);
                }
                return;
            }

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
                    state.LastSignature = "";
                    ExtractIgnoredFromPayload(msg);
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "didReceiveSettings")
                {
                    ExtractIgnoredFromPayload(msg);
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.LastSignature = "";
                }
                else if (evt == "keyDown")
                {
                    var sample = ReadRtss();
                    if (!sample.RtssRunning)
                    {
                        TryLaunchRtss();
                    }

                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.Mode = (state.Mode + 1) % 3;
                    state.LastSignature = "";
                }
            }
            catch
            {
            }
        }

        private static void ExtractIgnoredFromPayload(Dictionary<string, object> msg)
        {
            try
            {
                if (!msg.ContainsKey("payload")) return;
                var payload = msg["payload"] as Dictionary<string, object>;
                if (payload == null || !payload.ContainsKey("settings")) return;
                var settings = payload["settings"] as Dictionary<string, object>;
                if (settings == null || !settings.ContainsKey("ignoredApps")) return;

                string raw = settings["ignoredApps"] as string ?? "";
                var list = new List<string>();
                foreach (string part in raw.Split(','))
                {
                    string t = part.Trim().ToLowerInvariant();
                    if (!string.IsNullOrEmpty(t)) list.Add(t);
                }
                _customIgnored = list.ToArray();
            }
            catch { }
        }

        private static bool IsIgnoredApp(string appName)
        {
            if (string.IsNullOrEmpty(appName)) return true;
            string l = appName.ToLowerInvariant();

            if (l.Contains("smartconnect") || l.Contains("readyfor") ||
                l.Contains("stream station") || l.Contains("streamdock") ||
                l.Contains("inzonehub") || l.Contains("lghub") ||
                l.Contains("wallpaper") || l.Contains("discord") ||
                l.Contains("obs64"))
                return true;

            foreach (string item in _customIgnored)
            {
                if (l.Contains(item)) return true;
            }
            return false;
        }

        private static void TryLaunchRtss()
        {
            try
            {
                string rtssPath = @"C:\Program Files (x86)\RivaTuner Statistics Server\RTSS.exe";
                if (File.Exists(rtssPath))
                {
                    Process.Start(new ProcessStartInfo(rtssPath) { UseShellExecute = true });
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
                    var sample = ReadRtss();
                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        await UpdateContextAsync(ctx, sample).ConfigureAwait(false);
                    }
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, RtssSample sample)
        {
            if (sample.HasActiveApp)
            {
                if (!string.Equals(ctx.LastPidName, sample.AppName, StringComparison.OrdinalIgnoreCase))
                {
                    ctx.MinFps = sample.Fps;
                    ctx.MaxFps = sample.Fps;
                    ctx.LastPidName = sample.AppName;
                }
                else
                {
                    if (sample.Fps > 0 && sample.Fps < ctx.MinFps) ctx.MinFps = sample.Fps;
                    if (sample.Fps > ctx.MaxFps) ctx.MaxFps = sample.Fps;
                }
            }

            string sig = string.Format("{0}|{1}|{2}|{3}|{4:0.0}|{5}|{6}",
                ctx.Mode, sample.RtssRunning, sample.HasActiveApp, sample.Fps,
                sample.FrametimeMs, ctx.MinFps, ctx.MaxFps);

            if (sig == ctx.LastSignature) return;
            ctx.LastSignature = sig;

            string base64 = RenderButtonPngBase64(ctx, sample);
            await SendJsonAsync(new Dictionary<string, object>
            {
                { "event", "setImage" },
                { "context", ctx.ContextId },
                {
                    "payload", new Dictionary<string, object>
                    {
                        { "image", "data:image/png;base64," + base64 },
                        { "target", 0 }
                    }
                }
            }).ConfigureAwait(false);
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

        private static RtssSample ReadRtss()
        {
            var result = new RtssSample();
            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read))
                {
                    result.RtssRunning = true;

                    uint sig, ver, entrySize, arrOffset, arrCount;
                    using (var hdr = mmf.CreateViewAccessor(0, 32, MemoryMappedFileAccess.Read))
                    {
                        sig = hdr.ReadUInt32(0);
                        ver = hdr.ReadUInt32(4);
                        entrySize = hdr.ReadUInt32(8);
                        arrOffset = hdr.ReadUInt32(12);
                        arrCount = hdr.ReadUInt32(16);
                    }

                    if (sig != 0x52545353 || ver < 0x00020000 || entrySize < 284 || arrCount == 0)
                        return result;

                    uint fgPid = 0;
                    IntPtr fgHwnd = NativeMethods.GetForegroundWindow();
                    if (fgHwnd != IntPtr.Zero)
                    {
                        NativeMethods.GetWindowThreadProcessId(fgHwnd, out fgPid);
                    }

                    uint nowTick = unchecked((uint)Environment.TickCount);
                    RtssSample? bestFallback = null;
                    byte[] nameBytes = new byte[260];

                    using (var view = mmf.CreateViewAccessor(arrOffset, (long)entrySize * arrCount, MemoryMappedFileAccess.Read))
                    {
                        for (uint i = 0; i < arrCount; i++)
                        {
                            long baseOff = (long)i * entrySize;
                            uint pid = view.ReadUInt32(baseOff + 0);
                            if (pid == 0) continue;

                            uint time0 = view.ReadUInt32(baseOff + 268);
                            uint time1 = view.ReadUInt32(baseOff + 272);
                            uint frames = view.ReadUInt32(baseOff + 276);
                            uint frameTimeUs = view.ReadUInt32(baseOff + 280);

                            // Ignore stale entries (> 2.5 seconds since last frame)
                            if (unchecked(nowTick - time1) > 2500) continue;

                            double fps = 0;
                            if (time1 > time0 && frames > 0)
                                fps = (1000.0 * frames) / (time1 - time0);
                            else if (frameTimeUs > 0)
                                fps = 1000000.0 / frameTimeUs;

                            if (fps <= 0 || fps > 9999) continue;

                            view.ReadArray(baseOff + 4, nameBytes, 0, 260);
                            int zeroIdx = Array.IndexOf(nameBytes, (byte)0);
                            string rawName = Encoding.Default.GetString(nameBytes, 0, zeroIdx >= 0 ? zeroIdx : 260);
                            string appName = Path.GetFileNameWithoutExtension(rawName);
                            if (IsIgnoredApp(appName)) continue;

                            double ftMs = frameTimeUs > 0 ? frameTimeUs / 1000.0 : (1000.0 / fps);

                            var candidate = new RtssSample
                            {
                                RtssRunning = true,
                                HasActiveApp = true,
                                Fps = (int)Math.Round(fps),
                                FrametimeMs = ftMs,
                                AppName = string.IsNullOrEmpty(appName) ? "App" : appName
                            };

                            if (pid == fgPid)
                                return candidate;

                            if (!bestFallback.HasValue)
                                bestFallback = candidate;
                        }
                    }

                    if (bestFallback.HasValue)
                        return bestFallback.Value;
                }
            }
            catch
            {
            }

            return result;
        }

        private static string RenderButtonPngBase64(ContextState ctx, RtssSample sample)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                // Dark background
                g.Clear(Color.FromArgb(18, 20, 26));

                Color accent;
                if (!sample.RtssRunning)
                    accent = Color.FromArgb(239, 83, 80); // Red: RTSS off
                else if (!sample.HasActiveApp)
                    accent = Color.FromArgb(130, 140, 158); // Gray: idle
                else if (sample.Fps >= 60)
                    accent = Color.FromArgb(74, 222, 128); // Green
                else if (sample.Fps >= 30)
                    accent = Color.FromArgb(250, 204, 21); // Yellow
                else
                    accent = Color.FromArgb(248, 113, 113); // Red

                // Subtle top accent bar
                using (var barBrush = new SolidBrush(accent))
                {
                    g.FillRectangle(barBrush, 16, 10, 112, 4);
                }

                string mainText = sample.HasActiveApp ? sample.Fps.ToString() : "--";
                string subTop = "FPS";
                string subBottom;

                if (!sample.RtssRunning)
                {
                    subTop = "RTSS OFF";
                    subBottom = "Pulsa para abrir";
                }
                else if (!sample.HasActiveApp)
                {
                    subBottom = "Sin juego activo";
                }
                else if (ctx.Mode == 1)
                {
                    subBottom = string.Format("{0:0.0} ms", sample.FrametimeMs);
                }
                else if (ctx.Mode == 2)
                {
                    int minShow = ctx.MinFps == int.MaxValue ? sample.Fps : ctx.MinFps;
                    subBottom = string.Format("L:{0} H:{1}", minShow, ctx.MaxFps);
                }
                else
                {
                    string name = sample.AppName;
                    if (name.Length > 14) name = name.Substring(0, 13) + "…";
                    subBottom = name;
                }

                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                using (var topFont = new Font("Segoe UI", 12f, FontStyle.Bold))
                using (var mainFont = new Font("Segoe UI", mainText.Length >= 4 ? 32f : 40f, FontStyle.Bold))
                using (var botFont = new Font("Segoe UI", 10.5f, FontStyle.Regular))
                using (var accentBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(180, 190, 205)))
                {
                    g.DrawString(subTop, topFont, accentBrush, new RectangleF(0, 18, 144, 22), sf);
                    g.DrawString(mainText, mainFont, sample.HasActiveApp ? accentBrush : whiteBrush, new RectangleF(0, 42, 144, 64), sf);
                    g.DrawString(subBottom, botFont, dimBrush, new RectangleF(4, 108, 136, 26), sf);
                }

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }
    }
}
