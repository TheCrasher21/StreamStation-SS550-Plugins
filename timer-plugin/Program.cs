using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Media;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace TimerPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public int ConfiguredSeconds = 25 * 60;
        public int RemainingSeconds = 25 * 60;
        public bool Running;
        public bool Finished;
        public DateTime LastTick = DateTime.UtcNow;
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
                    ApplySettings(state, msg);
                    state.LastSig = "";
                }
                else if (evt == "didReceiveSettings")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    ApplySettings(state, msg);
                    state.Running = false;
                    state.Finished = false;
                    state.RemainingSeconds = state.ConfiguredSeconds;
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
                    if (state.Finished)
                    {
                        state.Finished = false;
                        state.Running = false;
                        state.RemainingSeconds = state.ConfiguredSeconds;
                    }
                    else
                    {
                        state.Running = !state.Running;
                        state.LastTick = DateTime.UtcNow;
                    }
                    state.LastSig = "";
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
                if (settings != null && settings.ContainsKey("minutes"))
                {
                    int m = Convert.ToInt32(settings["minutes"]);
                    if (m >= 1 && m <= 180)
                    {
                        state.ConfiguredSeconds = m * 60;
                        if (!state.Running && !state.Finished)
                            state.RemainingSeconds = state.ConfiguredSeconds;
                    }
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
                    DateTime now = DateTime.UtcNow;
                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        if (ctx.Running && !ctx.Finished)
                        {
                            double elapsed = (now - ctx.LastTick).TotalSeconds;
                            if (elapsed >= 1.0)
                            {
                                int dec = (int)Math.Floor(elapsed);
                                ctx.LastTick = ctx.LastTick.AddSeconds(dec);
                                ctx.RemainingSeconds = Math.Max(0, ctx.RemainingSeconds - dec);
                                if (ctx.RemainingSeconds == 0)
                                {
                                    ctx.Running = false;
                                    ctx.Finished = true;
                                    try { SystemSounds.Exclamation.Play(); } catch { }
                                }
                            }
                        }

                        bool blink = ctx.Finished && ((now.Millisecond / 500) % 2 == 0);
                        string sig = string.Format("{0}|{1}|{2}|{3}", ctx.RemainingSeconds, ctx.Running, ctx.Finished, blink);
                        if (sig == ctx.LastSig) continue;
                        ctx.LastSig = sig;

                        string b64 = RenderPngBase64(ctx, blink);
                        await SendJsonAsync(new Dictionary<string, object>
                        {
                            { "event", "setImage" },
                            { "context", ctx.ContextId },
                            { "payload", new Dictionary<string, object> { { "image", "data:image/png;base64," + b64 }, { "target", 0 } } }
                        }).ConfigureAwait(false);
                    }
                }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }

        private static string RenderPngBase64(ContextState ctx, bool blink)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                Color bg = ctx.Finished && blink ? Color.FromArgb(127, 29, 29) : Color.FromArgb(16, 18, 24);
                g.Clear(bg);

                Color accent = ctx.Finished
                    ? Color.FromArgb(248, 113, 113)
                    : (ctx.Running ? Color.FromArgb(74, 222, 128) : Color.FromArgb(250, 204, 21));

                int mins = ctx.RemainingSeconds / 60;
                int secs = ctx.RemainingSeconds % 60;
                string timeStr = ctx.Finished ? "¡TIEMPO!" : string.Format("{0:00}:{1:00}", mins, secs);
                string topStr = ctx.Finished ? "FINALIZADO" : (ctx.Running ? "CORRIENDO" : "TIMER");
                string botStr = ctx.Finished ? "Pulsa p/ reiniciar" : (ctx.Running ? "Pulsa p/ pausar" : "Pulsa p/ iniciar");

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(185, 195, 210)))
                using (var topFont = new Font("Segoe UI", 11.5f, FontStyle.Bold))
                using (var valFont = new Font("Segoe UI", ctx.Finished ? 20f : 26f, FontStyle.Bold))
                using (var botFont = new Font("Segoe UI", 9.5f, FontStyle.Regular))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString(topStr, topFont, accBrush, new RectangleF(4, 18, 136, 24), sf);
                    g.DrawString(timeStr, valFont, whiteBrush, new RectangleF(2, 44, 140, 54), sf);
                    g.DrawString(botStr, botFont, dimBrush, new RectangleF(4, 106, 136, 24), sf);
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
