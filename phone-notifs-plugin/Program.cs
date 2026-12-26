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
using Windows.Foundation;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace PhoneNotifsPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public string LastSig = "";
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
                    try { Process.Start(new ProcessStartInfo("ms-phone:") { UseShellExecute = true }); } catch { }
                }
            }
            catch { }
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            int cycle = 0;
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty)
                {
                    int wsp, ig, tt, other, total;
                    await ReadNotificationsAsync(out wsp, out ig, out tt, out other, out total).ConfigureAwait(false);

                    string spotlightApp = PickSpotlightApp(wsp, ig, tt, cycle);
                    cycle++;

                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        string sig = string.Format("{0}|{1}|{2}|{3}|{4}|{5}", wsp, ig, tt, other, total, spotlightApp);
                        if (sig == ctx.LastSig) continue;
                        ctx.LastSig = sig;

                        string b64 = string.IsNullOrEmpty(spotlightApp)
                            ? RenderPngBase64(wsp, ig, tt, other, total)
                            : RenderSpotlightPngBase64(spotlightApp, wsp, ig, tt, total);
                        await SendJsonAsync(new Dictionary<string, object>
                        {
                            { "event", "setImage" },
                            { "context", ctx.ContextId },
                            { "payload", new Dictionary<string, object> { { "image", "data:image/png;base64," + b64 }, { "target", 0 } } }
                        }).ConfigureAwait(false);
                    }
                }
                await Task.Delay(3000, ct).ConfigureAwait(false);
            }
        }

        private static string PickSpotlightApp(int wsp, int ig, int tt, int cycle)
        {
            var active = new List<string>();
            if (wsp > 0) active.Add("WSP");
            if (ig > 0) active.Add("IG");
            if (tt > 0) active.Add("TT");
            if (active.Count == 0) return "";
            return active[cycle % active.Count];
        }

        private static string RenderSpotlightPngBase64(string app, int wsp, int ig, int tt, int total)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                Color bg;
                Color accent;
                string title;
                int count;

                if (app == "WSP")
                {
                    bg = Color.FromArgb(12, 46, 28);
                    accent = Color.FromArgb(37, 211, 102);
                    title = "WHATSAPP";
                    count = wsp;
                }
                else if (app == "IG")
                {
                    bg = Color.FromArgb(52, 16, 40);
                    accent = Color.FromArgb(236, 72, 153);
                    title = "INSTAGRAM";
                    count = ig;
                }
                else
                {
                    bg = Color.FromArgb(14, 34, 48);
                    accent = Color.FromArgb(56, 189, 248);
                    title = "TIKTOK";
                    count = tt;
                }

                g.Clear(bg);

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(215, 225, 235)))
                using (var topFont = new Font("Segoe UI", 11f, FontStyle.Bold))
                using (var botFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString(title, topFont, accBrush, new RectangleF(4, 16, 136, 22), sf);

                    if (!TryDrawAppPng(g, app, 40, 40, 64))
                    {
                        if (app == "WSP") DrawWhatsAppIcon(g, 72, 70);
                        else if (app == "IG") DrawInstagramIcon(g, 72, 70);
                        else DrawTikTokIcon(g, 72, 70);
                    }

                    g.DrawString(count == 1 ? "1 mensaje" : (count + " mensajes"), botFont, dimBrush, new RectangleF(4, 108, 136, 24), sf);
                }

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static bool TryDrawAppPng(Graphics g, string app, int x, int y, int size)
        {
            try
            {
                string file = app == "WSP" ? "wsp.png" : (app == "IG" ? "ig.png" : "tt.png");
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "images", file);
                if (!File.Exists(path)) return false;
                using (var img = Image.FromFile(path))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, x, y, size, size);
                    return true;
                }
            }
            catch { return false; }
        }

        private static GraphicsPath RoundedRect(Rectangle r, int radius)
        {
            var path = new GraphicsPath();
            int d = radius * 2;
            path.AddArc(r.X, r.Y, d, d, 180, 90);
            path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static void DrawWhatsAppIcon(Graphics g, int cx, int cy)
        {
            int r = 26;
            using (var green = new SolidBrush(Color.FromArgb(37, 211, 102)))
            using (var whitePen = new Pen(Color.White, 3.2f) { StartCap = LineCap.Round, EndCap = LineCap.Round })
            using (var whiteBrush = new SolidBrush(Color.White))
            {
                g.FillEllipse(green, cx - r, cy - r, r * 2, r * 2);
                Point[] tail = { new Point(cx - r + 4, cy + r - 8), new Point(cx - r - 3, cy + r + 2), new Point(cx - r + 14, cy + r - 2) };
                g.FillPolygon(green, tail);

                g.DrawArc(whitePen, cx - 12, cy - 12, 24, 24, 35, 190);
                g.FillEllipse(whiteBrush, cx - 11, cy - 11, 7, 7);
                g.FillEllipse(whiteBrush, cx + 4, cy + 4, 7, 7);
            }
        }

        private static void DrawInstagramIcon(Graphics g, int cx, int cy)
        {
            var rect = new Rectangle(cx - 26, cy - 26, 52, 52);
            using (var path = RoundedRect(rect, 13))
            using (var grad = new LinearGradientBrush(rect, Color.FromArgb(245, 133, 41), Color.FromArgb(129, 52, 175), 45f))
            using (var whitePen = new Pen(Color.White, 3.5f))
            using (var whiteBrush = new SolidBrush(Color.White))
            {
                g.FillPath(grad, path);
                g.DrawEllipse(whitePen, cx - 11, cy - 11, 22, 22);
                g.FillEllipse(whiteBrush, cx + 11, cy - 17, 6, 6);
            }
        }

        private static void DrawTikTokIcon(Graphics g, int cx, int cy)
        {
            var rect = new Rectangle(cx - 26, cy - 26, 52, 52);
            using (var path = RoundedRect(rect, 13))
            using (var dark = new SolidBrush(Color.FromArgb(18, 18, 22)))
            using (var cyan = new SolidBrush(Color.FromArgb(37, 244, 238)))
            using (var pink = new SolidBrush(Color.FromArgb(254, 44, 85)))
            using (var noteFont = new Font("Segoe UI", 28f, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.FillPath(dark, path);
                g.DrawString("♪", noteFont, cyan, new RectangleF(cx - 28, cy - 26, 52, 52), sf);
                g.DrawString("♪", noteFont, pink, new RectangleF(cx - 24, cy - 24, 52, 52), sf);
                g.DrawString("♪", noteFont, Brushes.White, new RectangleF(cx - 26, cy - 25, 52, 52), sf);
            }
        }

        private static Task<T> AwaitOp<T>(IAsyncOperation<T> op)
        {
            var tcs = new TaskCompletionSource<T>();
            op.Completed = (info, status) =>
            {
                if (status == AsyncStatus.Completed) tcs.TrySetResult(info.GetResults());
                else if (status == AsyncStatus.Canceled) tcs.TrySetCanceled();
                else tcs.TrySetException(info.ErrorCode ?? new Exception("WinRT error"));
            };
            return tcs.Task;
        }

        private static async Task<int> ReadWindowsPhoneToastOthersAsync()
        {
            int count = 0;
            try
            {
                var listener = UserNotificationListener.Current;
                var access = await AwaitOp(listener.RequestAccessAsync()).ConfigureAwait(false);
                if (access != UserNotificationListenerAccessStatus.Allowed) return 0;

                var list = await AwaitOp(listener.GetNotificationsAsync(NotificationKinds.Toast)).ConfigureAwait(false);
                if (list == null) return 0;

                foreach (var n in list)
                {
                    try
                    {
                        string appId = n.AppInfo != null ? (n.AppInfo.AppUserModelId ?? "") : "";
                        if (appId.IndexOf("YourPhone", StringComparison.OrdinalIgnoreCase) < 0) continue;

                        string bodyText = "";
                        var visual = n.Notification != null ? n.Notification.Visual : null;
                        var binding = visual != null ? visual.GetBinding(KnownNotificationBindings.ToastGeneric) : null;
                        if (binding != null)
                        {
                            foreach (var te in binding.GetTextElements())
                                bodyText += " " + (te.Text ?? "");
                        }
                        string low = bodyText.ToLowerInvariant();
                        if (low.Contains("whatsapp") || low.Contains("instagram") || low.Contains("tiktok"))
                            continue;
                        count++;
                    }
                    catch { }
                }
            }
            catch { }
            return count;
        }

        private static void ReadNotifications(out int wsp, out int ig, out int tt, out int other, out int total)
        {
            wsp = 0; ig = 0; tt = 0; other = 0; total = 0;
            try
            {
                string path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    @"Packages\Microsoft.YourPhone_8wekyb3d8bbwe\LocalState\StartMenu\StartMenuCompanion.json");

                if (!File.Exists(path)) return;
                string raw = File.ReadAllText(path, Encoding.UTF8);

                int jsonTotal = 0;
                var mCount = Regex.Match(raw, "\"text\"\\s*:\\s*\"\\d+\\s+(?:de|of)\\s+(\\d+)\"");
                if (mCount.Success)
                    int.TryParse(mCount.Groups[1].Value, out jsonTotal);

                int notifCards = 0;
                foreach (Match m in Regex.Matches(raw, "\"text\"\\s*:\\s*\"([^\"]{2,80})\""))
                {
                    string t = Regex.Unescape(m.Groups[1].Value).ToLowerInvariant();
                    if (t.Contains("whatsapp")) wsp++;
                    else if (t.Contains("instagram")) ig++;
                    else if (t.Contains("tiktok")) tt++;
                    else if (t.Contains("notificaci") || t.Contains("notification")) notifCards++;
                }

                int social = wsp + ig + tt;
                int jsonOther = Math.Max(0, Math.Max(jsonTotal - social, notifCards));
                int winOther = ReadWindowsPhoneToastOthersAsync().GetAwaiter().GetResult();

                other = Math.Max(jsonOther, winOther);
                total = social + other;
            }
            catch { }
        }

        private static Task ReadNotificationsAsync(out int wsp, out int ig, out int tt, out int other, out int total)
        {
            ReadNotifications(out wsp, out ig, out tt, out other, out total);
            return Task.FromResult(0);
        }

        private static string RenderPngBase64(int wsp, int ig, int tt, int other, int total)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color headerCol = total > 0 ? Color.FromArgb(250, 204, 21) : Color.FromArgb(74, 222, 128);
                using (var hdrBrush = new SolidBrush(headerCol))
                using (var hdrFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(hdrBrush, 16, 8, 112, 3);
                    g.DrawString("MÓVIL (" + total + ")", hdrFont, hdrBrush, new RectangleF(4, 13, 136, 18), sf);
                }

                // 2x2 grid: WSP (top-left), IG (top-right), TT (bottom-left), OTROS (bottom-right)
                DrawBadge(g, 8, 36, 61, 48, "WSP", wsp, Color.FromArgb(37, 211, 102));
                DrawBadge(g, 75, 36, 61, 48, "IG", ig, Color.FromArgb(236, 72, 153));
                DrawBadge(g, 8, 88, 61, 48, "TT", tt, Color.FromArgb(56, 189, 248));
                DrawBadge(g, 75, 88, 61, 48, "OTROS", other, Color.FromArgb(250, 204, 21));

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static void DrawBadge(Graphics g, int x, int y, int w, int h, string label, int count, Color activeCol)
        {
            bool has = count > 0;
            Color bg = has ? Color.FromArgb(32, 38, 50) : Color.FromArgb(22, 25, 32);
            Color col = has ? activeCol : Color.FromArgb(95, 105, 120);

            using (var bgBrush = new SolidBrush(bg))
            using (var colBrush = new SolidBrush(col))
            using (var lblFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
            using (var cntFont = new Font("Segoe UI", 14f, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.FillRectangle(bgBrush, x, y, w, h);
                g.FillRectangle(colBrush, x, y, w, 3);
                g.DrawString(label, lblFont, colBrush, new RectangleF(x, y + 4, w, 18), sf);
                g.DrawString(has ? count.ToString() : "0", cntFont, has ? Brushes.White : colBrush, new RectangleF(x, y + 20, w, 26), sf);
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
