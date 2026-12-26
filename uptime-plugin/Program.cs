using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace UptimePlugin
{
    internal class ContextState
    {
        public string ContextId;
        public bool ShowSeconds;
        public string LastSig = "";
    }

    internal static class Program
    {
        [DllImport("kernel32.dll")]
        private static extern ulong GetTickCount64();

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
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.ShowSeconds = !state.ShowSeconds;
                    state.LastSig = "";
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
                    DateTime now = DateTime.Now;
                    TimeSpan up = TimeSpan.FromMilliseconds(GetTickCount64());
                    string upStr = up.Days > 0
                        ? string.Format("UP {0}d {1}h {2}m", up.Days, up.Hours, up.Minutes)
                        : string.Format("UP {0}h {1}m", up.Hours, up.Minutes);
                    string dateStr = now.ToString("ddd dd MMM", new CultureInfo("es-ES")).ToUpperInvariant();

                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        string timeStr = ctx.ShowSeconds ? now.ToString("HH:mm:ss") : now.ToString("HH:mm");
                        string sig = timeStr + "|" + dateStr + "|" + upStr;
                        if (sig == ctx.LastSig) continue;
                        ctx.LastSig = sig;

                        string b64 = RenderPngBase64(timeStr, dateStr, upStr, ctx.ShowSeconds);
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
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }

        private static string RenderPngBase64(string timeStr, string dateStr, string upStr, bool showSec)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color accent = Color.FromArgb(56, 189, 248);
                Color upColor = Color.FromArgb(74, 222, 128);

                using (var accBrush = new SolidBrush(accent))
                using (var upBrush = new SolidBrush(upColor))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dateFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var timeFont = new Font("Segoe UI", showSec ? 21f : 28f, FontStyle.Bold))
                using (var upFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString(dateStr, dateFont, accBrush, new RectangleF(4, 18, 136, 22), sf);
                    g.DrawString(timeStr, timeFont, whiteBrush, new RectangleF(2, 44, 140, 52), sf);
                    g.DrawString(upStr, upFont, upBrush, new RectangleF(4, 104, 136, 26), sf);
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
