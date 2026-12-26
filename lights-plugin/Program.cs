using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace LightsPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public string LightName = "Luz Pieza";
        public string UrlOn = "";
        public string UrlOff = "";
        public bool IsOn;
        public string StatusMsg = "";
        public string LastSig = "";
    }

    internal static class Program
    {
        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        private static ClientWebSocket _ws;

        public static void Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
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

                await ReceiveLoopAsync().ConfigureAwait(false);
            }
        }

        private static async Task ReceiveLoopAsync()
        {
            var buffer = new byte[65536];
            var ms = new MemoryStream();

            while (_ws.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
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
                    await RenderAndSendAsync(state).ConfigureAwait(false);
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
                    await RenderAndSendAsync(state).ConfigureAwait(false);
                }
                else if (evt == "keyDown")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    await TriggerLightAsync(state).ConfigureAwait(false);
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

                if (settings.ContainsKey("lightName"))
                {
                    string n = (settings["lightName"] as string ?? "").Trim();
                    state.LightName = string.IsNullOrEmpty(n) ? "Luces" : n;
                }
                if (settings.ContainsKey("urlOn"))
                    state.UrlOn = (settings["urlOn"] as string ?? "").Trim();
                if (settings.ContainsKey("urlOff"))
                    state.UrlOff = (settings["urlOff"] as string ?? "").Trim();
            }
            catch { }
        }

        private static async Task TriggerLightAsync(ContextState state)
        {
            bool nextOn = !state.IsOn;
            string url = nextOn ? state.UrlOn : (!string.IsNullOrEmpty(state.UrlOff) ? state.UrlOff : state.UrlOn);

            if (string.IsNullOrEmpty(url))
            {
                state.StatusMsg = "Falta URL";
                await RenderAndSendAsync(state).ConfigureAwait(false);
                return;
            }

            try
            {
                var resp = await Http.GetAsync(url).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    state.IsOn = nextOn;
                    state.StatusMsg = "";
                }
                else
                {
                    state.StatusMsg = "Error " + (int)resp.StatusCode;
                }
            }
            catch
            {
                state.StatusMsg = "Sin conexión";
            }

            state.LastSig = "";
            await RenderAndSendAsync(state).ConfigureAwait(false);
        }

        private static async Task RenderAndSendAsync(ContextState ctx)
        {
            string sig = string.Format("{0}|{1}|{2}|{3}", ctx.LightName, ctx.IsOn, ctx.StatusMsg, !string.IsNullOrEmpty(ctx.UrlOn));
            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            string b64 = RenderPngBase64(ctx);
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

        private static string RenderPngBase64(ContextState ctx)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                Color bg = ctx.IsOn ? Color.FromArgb(46, 38, 14) : Color.FromArgb(16, 18, 24);
                g.Clear(bg);

                bool configured = !string.IsNullOrEmpty(ctx.UrlOn);
                Color accent = !configured
                    ? Color.FromArgb(130, 140, 158)
                    : (ctx.IsOn ? Color.FromArgb(250, 204, 21) : Color.FromArgb(100, 116, 139));

                string stateText = !configured
                    ? "SIN URL"
                    : (!string.IsNullOrEmpty(ctx.StatusMsg) ? ctx.StatusMsg : (ctx.IsOn ? "ENCENDIDA" : "APAGADA"));

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(185, 195, 210)))
                using (var bulbFont = new Font("Segoe UI Emoji", 24f, FontStyle.Regular))
                using (var nameFont = new Font("Segoe UI", 12.5f, FontStyle.Bold))
                using (var stFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString("💡", bulbFont, accBrush, new RectangleF(0, 18, 144, 46), sf);
                    g.DrawString(ctx.LightName, nameFont, whiteBrush, new RectangleF(6, 68, 132, 34), sf);
                    g.DrawString(stateText, stFont, accBrush, new RectangleF(6, 104, 132, 26), sf);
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
