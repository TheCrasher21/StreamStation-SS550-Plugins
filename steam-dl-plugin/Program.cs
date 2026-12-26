using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace SteamDlPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public string LastSig = "";
    }

    internal struct DlInfo
    {
        public bool Active;
        public string GameName;
        public int Pct;
        public double DoneGb;
        public double TotalGb;
        public double SpeedMbps;
    }

    internal static class Program
    {
        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;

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
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

                HandleMessage(Encoding.UTF8.GetString(ms.ToArray()));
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
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "keyDown")
                {
                    try { Process.Start(new ProcessStartInfo("steam://open/downloads") { UseShellExecute = true }); } catch { }
                }
            }
            catch { }
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty)
                {
                    var dl = ReadActiveDownload();
                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        string sig = string.Format("{0}|{1}|{2}|{3:0.0}|{4:0}", dl.Active, dl.GameName, dl.Pct, dl.DoneGb, dl.SpeedMbps);
                        if (sig == ctx.LastSig) continue;
                        ctx.LastSig = sig;

                        string b64 = RenderPngBase64(dl);
                        await SendJsonAsync(new Dictionary<string, object>
                        {
                            { "event", "setImage" },
                            { "context", ctx.ContextId },
                            { "payload", new Dictionary<string, object> { { "image", "data:image/png;base64," + b64 }, { "target", 0 } } }
                        }).ConfigureAwait(false);
                    }
                }
                await Task.Delay(2500, ct).ConfigureAwait(false);
            }
        }

        private static DlInfo ReadActiveDownload()
        {
            var res = new DlInfo();
            try
            {
                string steamPath = null;
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (key != null) steamPath = key.GetValue("SteamPath") as string;
                }
                if (string.IsNullOrEmpty(steamPath)) steamPath = @"C:\Program Files (x86)\Steam";
                steamPath = steamPath.Replace('/', '\\');

                var libs = new List<string> { steamPath };
                string vdf = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                {
                    string txt = File.ReadAllText(vdf, Encoding.UTF8);
                    foreach (Match m in Regex.Matches(txt, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string p = m.Groups[1].Value.Replace("\\\\", "\\");
                        if (!libs.Contains(p)) libs.Add(p);
                    }
                }

                foreach (string lib in libs)
                {
                    string appsDir = Path.Combine(lib, "steamapps");
                    if (!Directory.Exists(appsDir)) continue;

                    foreach (string acf in Directory.GetFiles(appsDir, "appmanifest_*.acf"))
                    {
                        try
                        {
                            string content = File.ReadAllText(acf, Encoding.UTF8);
                            int flags = ParseIntField(content, "StateFlags");
                            // StateFlags == 4 means fully installed & idle
                            if (flags == 4 || flags == 0) continue;

                            long toDl = ParseLongField(content, "BytesToDownload");
                            long dl = ParseLongField(content, "BytesDownloaded");
                            if (toDl <= 0 && (flags & 1024) == 0 && (flags & 2) == 0 && (flags & 16) == 0)
                                continue;

                            string name = ParseStrField(content, "name");
                            if (string.IsNullOrEmpty(name)) name = Path.GetFileNameWithoutExtension(acf);

                            long estBytes = dl;
                            long logEstBytes;
                            double speed = ReadSteamContentLogProgress(steamPath, appIdFromAcf(acf), out logEstBytes);
                            if (estBytes <= 0 && logEstBytes > 0)
                                estBytes = Math.Min(toDl, logEstBytes);

                            int pct = toDl > 0 ? (int)Math.Min(100, Math.Round((estBytes * 100.0) / toDl)) : 0;
                            res.Active = true;
                            res.GameName = name;
                            res.Pct = pct;
                            res.DoneGb = estBytes / (1024.0 * 1024.0 * 1024.0);
                            res.TotalGb = toDl / (1024.0 * 1024.0 * 1024.0);
                            res.SpeedMbps = speed;
                            return res;
                        }
                        catch { }
                    }
                }
            }
            catch { }
            return res;
        }

        private static string appIdFromAcf(string acfPath)
        {
            var m = Regex.Match(Path.GetFileNameWithoutExtension(acfPath), @"appmanifest_(\d+)");
            return m.Success ? m.Groups[1].Value : "";
        }

        private static double ReadSteamContentLogProgress(string steamPath, string appId, out long estBytes)
        {
            estBytes = 0;
            try
            {
                string logPath = Path.Combine(steamPath, "logs", "content_log.txt");
                if (!File.Exists(logPath)) return 0;
                if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(logPath)).TotalMinutes > 5) return 0;

                using (var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long len = fs.Length;
                    long start = Math.Max(0, len - 32768);
                    fs.Seek(start, SeekOrigin.Begin);
                    byte[] buf = new byte[len - start];
                    int read = fs.Read(buf, 0, buf.Length);
                    string tail = Encoding.UTF8.GetString(buf, 0, read);

                    // Find the most recent "Downloading ... chunks for depot" start line to bound this session
                    int sessionStart = 0;
                    var mStarts = Regex.Matches(tail, @"Downloading \d+ chunks for depot");
                    if (mStarts.Count > 0)
                        sessionStart = mStarts[mStarts.Count - 1].Index;

                    string sessionTail = tail.Substring(sessionStart);
                    var matches = Regex.Matches(sessionTail, @"\[(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})\]\s*Current download rate:\s*([\d.]+)\s*Mbps");
                    if (matches.Count > 0)
                    {
                        double lastSpd = 0;
                        DateTime prevTs = DateTime.MinValue;
                        double totalBytes = 0;
                        for (int i = 0; i < matches.Count; i++)
                        {
                            DateTime ts;
                            double spd;
                            if (DateTime.TryParse(matches[i].Groups[1].Value, out ts) &&
                                double.TryParse(matches[i].Groups[2].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out spd))
                            {
                                double dt = (prevTs == DateTime.MinValue) ? 12.0 : Math.Min(90.0, Math.Max(1.0, (ts - prevTs).TotalSeconds));
                                totalBytes += (spd * 1000000.0 / 8.0) * dt;
                                prevTs = ts;
                                lastSpd = spd;
                            }
                        }
                        if (prevTs != DateTime.MinValue && lastSpd > 0)
                        {
                            double sinceLast = Math.Min(65.0, Math.Max(0.0, (DateTime.Now - prevTs).TotalSeconds));
                            totalBytes += (lastSpd * 1000000.0 / 8.0) * sinceLast;
                        }
                        estBytes = (long)totalBytes;
                        return lastSpd;
                    }
                }
            }
            catch { }
            return 0;
        }

        private static string ParseStrField(string txt, string field)
        {
            var m = Regex.Match(txt, "\"" + field + "\"\\s+\"([^\"]+)\"");
            return m.Success ? m.Groups[1].Value : "";
        }

        private static int ParseIntField(string txt, string field)
        {
            int v;
            return int.TryParse(ParseStrField(txt, field), out v) ? v : 0;
        }

        private static long ParseLongField(string txt, string field)
        {
            long v;
            return long.TryParse(ParseStrField(txt, field), out v) ? v : 0;
        }

        private static string RenderPngBase64(DlInfo dl)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color accent = dl.Active ? Color.FromArgb(56, 189, 248) : Color.FromArgb(120, 130, 148);
                string top;
                string bot;
                if (!dl.Active)
                {
                    top = "STEAM DL";
                    bot = "Al día";
                }
                else if (dl.DoneGb > 0.01)
                {
                    top = "STEAM ↓ " + dl.Pct + "%";
                    bot = string.Format("{0:0.0} / {1:0.0} GB", dl.DoneGb, dl.TotalGb);
                }
                else if (dl.SpeedMbps > 0.1)
                {
                    top = string.Format("↓ {0:0} Mbps", dl.SpeedMbps);
                    bot = string.Format("Total: {0:0.0} GB", dl.TotalGb);
                }
                else
                {
                    top = "STEAM ↓";
                    bot = string.Format("Prep. {0:0.0} GB", dl.TotalGb);
                }
                string mid = dl.Active ? dl.GameName : "Sin descargas";

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(185, 195, 210)))
                using (var trackBrush = new SolidBrush(Color.FromArgb(42, 48, 60)))
                using (var topFont = new Font("Segoe UI", 11.5f, FontStyle.Bold))
                using (var midFont = new Font("Segoe UI", dl.Active ? 13f : 12.5f, FontStyle.Bold))
                using (var botFont = new Font("Segoe UI", 10f, FontStyle.Regular))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString(top, topFont, accBrush, new RectangleF(4, 16, 136, 24), sf);
                    g.DrawString(mid, midFont, whiteBrush, new RectangleF(8, 42, 128, 48), sf);
                    g.DrawString(bot, botFont, dimBrush, new RectangleF(4, 92, 136, 22), sf);

                    int barX = 16, barY = 120, barW = 112, barH = 8;
                    g.FillRectangle(trackBrush, barX, barY, barW, barH);
                    if (dl.Active && dl.Pct > 0)
                    {
                        int fillW = (int)Math.Round(barW * Math.Min(100, dl.Pct) / 100.0);
                        g.FillRectangle(accBrush, barX, barY, fillW, barH);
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
