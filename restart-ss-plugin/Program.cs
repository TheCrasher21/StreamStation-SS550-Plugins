using System;
using System.Collections.Generic;
using System.Diagnostics;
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

namespace RestartSsPlugin
{
    internal static class Program
    {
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
                WebSocketReceiveResult res;
                do
                {
                    res = await _ws.ReceiveAsync(new ArraySegment<byte>(buffer), CancellationToken.None).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buffer, 0, res.Count);
                } while (!res.EndOfMessage);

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

                if (evt == "willAppear")
                {
                    await SendJsonAsync(new Dictionary<string, object>
                    {
                        { "event", "setImage" },
                        { "context", context },
                        { "payload", new Dictionary<string, object> { { "image", "data:image/png;base64," + RenderPngBase64() }, { "target", 0 } } }
                    }).ConfigureAwait(false);
                }
                else if (evt == "keyDown")
                {
                    string exePath = @"C:\Program Files (x86)\Stream Station\Stream Station.exe";
                    string cmd = string.Format("/c timeout /t 1 /nobreak >nul & taskkill /F /IM \"Stream Station.exe\" >nul 2>&1 & timeout /t 1 /nobreak >nul & start \"\" \"{0}\"", exePath);
                    Process.Start(new ProcessStartInfo("cmd.exe", cmd)
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    });
                }
            }
            catch { }
        }

        private static string RenderPngBase64()
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color accent = Color.FromArgb(251, 146, 60);
                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(185, 195, 210)))
                using (var iconFont = new Font("Segoe UI", 24f, FontStyle.Bold))
                using (var titleFont = new Font("Segoe UI", 12f, FontStyle.Bold))
                using (var subFont = new Font("Segoe UI", 9.5f, FontStyle.Regular))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString("↻", iconFont, accBrush, new RectangleF(0, 18, 144, 42), sf);
                    g.DrawString("REINICIAR\nSTREAM ST.", titleFont, whiteBrush, new RectangleF(4, 62, 136, 44), sf);
                    g.DrawString("1 toque", subFont, dimBrush, new RectangleF(4, 108, 136, 22), sf);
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
