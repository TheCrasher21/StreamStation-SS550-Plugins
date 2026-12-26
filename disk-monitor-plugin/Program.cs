using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace DiskMonitorPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public int Mode; // 0 = % libre, 1 = % usado, 2 = GB libres
        public List<string> SelectedDisks = new List<string>();
        public string LastSig = "";
    }

    internal struct DiskEntry
    {
        public string Letter;
        public string Label;
        public int FreePct;
        public int UsedPct;
        public long FreeGb;
    }

    internal static class Program
    {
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
            string port = null, pluginUuid = null, registerEvent = null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                string key = args[i].TrimStart('-').ToLowerInvariant();
                if (key == "port") port = args[i + 1];
                else if (key == "pluginuuid") pluginUuid = args[i + 1];
                else if (key == "registerevent") registerEvent = args[i + 1];
            }
            if (string.IsNullOrEmpty(port) || string.IsNullOrEmpty(pluginUuid) || string.IsNullOrEmpty(registerEvent)) return;

            using (_ws = new ClientWebSocket())
            {
                await _ws.ConnectAsync(new Uri("ws://127.0.0.1:" + port), CancellationToken.None).ConfigureAwait(false);
                await SendJsonAsync(new Dictionary<string, object> { { "event", registerEvent }, { "uuid", pluginUuid } }).ConfigureAwait(false);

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
                    if (result.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                await HandleMessageAsync(Encoding.UTF8.GetString(ms.ToArray())).ConfigureAwait(false);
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

                if (evt == "willAppear" || evt == "didReceiveSettings")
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
                else if (evt == "keyDown")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.Mode = (state.Mode + 1) % 3;
                    state.LastSig = "";
                    _forceRefresh = true;
                }
                else if (evt == "propertyInspectorDidAppear" || evt == "sendToPlugin")
                {
                    await SendDiskListToPiAsync(context).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private static void ApplySettings(ContextState state, Dictionary<string, object> msg)
        {
            try
            {
                var payload = msg.ContainsKey("payload") ? msg["payload"] as Dictionary<string, object> : null;
                var settings = payload != null && payload.ContainsKey("settings") ? payload["settings"] as Dictionary<string, object> : null;
                if (settings == null || !settings.ContainsKey("selectedDisks")) return;

                string raw = settings["selectedDisks"] as string ?? "";
                var list = new List<string>();
                foreach (string part in raw.Split(','))
                {
                    string t = part.Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(t) && !list.Contains(t)) list.Add(t);
                    if (list.Count >= 3) break;
                }
                state.SelectedDisks = list;
            }
            catch { }
        }

        private static async Task SendDiskListToPiAsync(string context)
        {
            var all = ReadFixedDisks();
            var list = new List<Dictionary<string, object>>();
            foreach (var d in all)
            {
                list.Add(new Dictionary<string, object>
                {
                    { "letter", d.Letter },
                    { "label", d.Label },
                    { "freePct", d.FreePct }
                });
            }

            await SendJsonAsync(new Dictionary<string, object>
            {
                { "action", "com.streamcraft.diskmonitor.all" },
                { "event", "sendToPropertyInspector" },
                { "context", context },
                { "payload", new Dictionary<string, object> { { "disks", list } } }
            }).ConfigureAwait(false);
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            DateTime lastCheck = DateTime.MinValue;
            List<DiskEntry> allDisks = new List<DiskEntry>();

            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty && (_forceRefresh || (DateTime.UtcNow - lastCheck).TotalSeconds >= 10))
                {
                    _forceRefresh = false;
                    lastCheck = DateTime.UtcNow;
                    allDisks = ReadFixedDisks();

                    foreach (var kv in Contexts)
                    {
                        await UpdateContextAsync(kv.Value, allDisks).ConfigureAwait(false);
                    }
                }
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        private static List<DiskEntry> ReadFixedDisks()
        {
            var list = new List<DiskEntry>();
            try
            {
                foreach (var d in DriveInfo.GetDrives())
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0)
                        continue;

                    double freeRatio = (double)d.AvailableFreeSpace / d.TotalSize;
                    int freePct = (int)Math.Round(freeRatio * 100.0);
                    int usedPct = Math.Max(0, Math.Min(100, 100 - freePct));
                    long freeGb = d.AvailableFreeSpace / (1024L * 1024L * 1024L);

                    string lbl = "";
                    try { lbl = d.VolumeLabel ?? ""; } catch { }

                    list.Add(new DiskEntry
                    {
                        Letter = d.Name.Substring(0, 2).ToUpperInvariant(),
                        Label = lbl,
                        FreePct = freePct,
                        UsedPct = usedPct,
                        FreeGb = freeGb
                    });
                }
            }
            catch { }
            return list;
        }

        private static List<DiskEntry> FilterForContext(ContextState ctx, List<DiskEntry> all)
        {
            if (ctx.SelectedDisks != null && ctx.SelectedDisks.Count > 0)
            {
                var filtered = new List<DiskEntry>();
                foreach (string sel in ctx.SelectedDisks)
                {
                    foreach (var d in all)
                    {
                        if (string.Equals(d.Letter, sel, StringComparison.OrdinalIgnoreCase))
                        {
                            filtered.Add(d);
                            break;
                        }
                    }
                    if (filtered.Count >= 3) break;
                }
                return filtered;
            }

            return all.Count > 3 ? all.GetRange(0, 3) : all;
        }

        private static async Task UpdateContextAsync(ContextState ctx, List<DiskEntry> allDisks)
        {
            var disks = FilterForContext(ctx, allDisks);
            var sb = new StringBuilder();
            sb.Append(ctx.Mode);
            foreach (var d in disks)
                sb.Append('|').Append(d.Letter).Append(':').Append(d.FreePct).Append(':').Append(d.FreeGb);

            string sig = sb.ToString();
            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            string b64 = RenderPngBase64(ctx.Mode, disks);
            await SendJsonAsync(new Dictionary<string, object>
            {
                { "event", "setImage" },
                { "context", ctx.ContextId },
                { "payload", new Dictionary<string, object> { { "image", "data:image/png;base64," + b64 }, { "target", 0 } } }
            }).ConfigureAwait(false);
        }

        private static string RenderPngBase64(int mode, List<DiskEntry> disks)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                int count = Math.Min(3, disks.Count);
                if (count == 0)
                {
                    using (var f = new Font("Segoe UI", 12f, FontStyle.Bold))
                    using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                        g.DrawString("Sin discos", f, Brushes.Gray, new RectangleF(0, 0, 144, 144), sf);
                }
                else
                {
                    int rowH = count == 1 ? 100 : (count == 2 ? 64 : 44);
                    int startY = count == 1 ? 22 : (count == 2 ? 12 : 6);
                    float fontSize = count == 1 ? 20f : (count == 2 ? 16f : 13.5f);

                    using (var letterFont = new Font("Segoe UI", fontSize, FontStyle.Bold))
                    using (var valFont = new Font("Segoe UI", fontSize, FontStyle.Bold))
                    using (var whiteBrush = new SolidBrush(Color.White))
                    using (var trackBrush = new SolidBrush(Color.FromArgb(42, 48, 60)))
                    using (var sfLeft = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center })
                    using (var sfRight = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center })
                    {
                        for (int i = 0; i < count; i++)
                        {
                            var d = disks[i];
                            int y = startY + i * rowH;

                            Color barColor = d.UsedPct >= 90
                                ? Color.FromArgb(248, 113, 113)
                                : (d.UsedPct >= 75 ? Color.FromArgb(250, 204, 21) : Color.FromArgb(74, 222, 128));

                            string valueText = mode == 1 ? (d.UsedPct + "%") : (mode == 2 ? (d.FreeGb + "G") : (d.FreePct + "%"));

                            using (var barBrush = new SolidBrush(barColor))
                            {
                                int textH = count == 1 ? 46 : (count == 2 ? 36 : 28);
                                g.DrawString(d.Letter, letterFont, whiteBrush, new RectangleF(12, y, 48, textH), sfLeft);
                                g.DrawString(valueText, valFont, barBrush, new RectangleF(52, y, 80, textH), sfRight);

                                int barX = 12, barW = 120, barH = count == 1 ? 10 : 6;
                                int barY = y + textH + 4;
                                g.FillRectangle(trackBrush, barX, barY, barW, barH);
                                int fillW = (int)Math.Round(barW * (d.UsedPct / 100.0));
                                if (fillW > 0) g.FillRectangle(barBrush, barX, barY, fillW, barH);
                            }
                        }
                    }
                }

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static async Task SendJsonAsync(object payload)
        {
            if (_ws == null || _ws.State != WebSocketState.Open) return;
            byte[] bytes = Encoding.UTF8.GetBytes(Json.Serialize(payload));
            await SendLock.WaitAsync().ConfigureAwait(false);
            try { if (_ws.State == WebSocketState.Open) await _ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false); }
            finally { SendLock.Release(); }
        }
    }
}
