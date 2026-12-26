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

namespace RecycleBinPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public bool Armed;
        public DateTime ArmedUntil = DateTime.MinValue;
        public string LastSig = "";
    }

    internal static class ShellBin
    {
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct SHQUERYRBINFO
        {
            public int cbSize;
            public long i64Size;
            public long i64NumItems;
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHQueryRecycleBin(string pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

        [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
        public static extern int SHEmptyRecycleBin(IntPtr hwnd, string pszRootPath, uint dwFlags);

        public const uint SHERB_NOCONFIRMATION = 0x00000001;
        public const uint SHERB_NOPROGRESSUI = 0x00000002;
        public const uint SHERB_NOSOUND = 0x00000004;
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
                    long sz, items;
                    QueryBin(out sz, out items);
                    if (items == 0)
                    {
                        state.Armed = false;
                    }
                    else if (state.Armed && DateTime.UtcNow <= state.ArmedUntil)
                    {
                        ShellBin.SHEmptyRecycleBin(IntPtr.Zero, null,
                            ShellBin.SHERB_NOCONFIRMATION | ShellBin.SHERB_NOPROGRESSUI | ShellBin.SHERB_NOSOUND);
                        state.Armed = false;
                    }
                    else
                    {
                        state.Armed = true;
                        state.ArmedUntil = DateTime.UtcNow.AddSeconds(3);
                    }
                    state.LastSig = "";
                    _forceRefresh = true;
                }
            }
            catch { }
        }

        private static void QueryBin(out long sizeBytes, out long items)
        {
            sizeBytes = 0;
            items = 0;
            try
            {
                var info = new ShellBin.SHQUERYRBINFO { cbSize = Marshal.SizeOf(typeof(ShellBin.SHQUERYRBINFO)) };
                if (ShellBin.SHQueryRecycleBin(null, ref info) == 0)
                {
                    sizeBytes = info.i64Size;
                    items = info.i64NumItems;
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
                    long sz, items;
                    QueryBin(out sz, out items);

                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        if (ctx.Armed && DateTime.UtcNow > ctx.ArmedUntil) ctx.Armed = false;

                        string sig = string.Format("{0}|{1}|{2}", ctx.Armed, sz, items);
                        if (sig == ctx.LastSig) continue;
                        ctx.LastSig = sig;

                        string b64 = RenderPngBase64(ctx.Armed, sz, items);
                        await SendJsonAsync(new Dictionary<string, object>
                        {
                            { "event", "setImage" },
                            { "context", ctx.ContextId },
                            { "payload", new Dictionary<string, object> { { "image", "data:image/png;base64," + b64 }, { "target", 0 } } }
                        }).ConfigureAwait(false);
                    }
                }
                await Task.Delay(_forceRefresh ? 150 : 2000, ct).ConfigureAwait(false);
                _forceRefresh = false;
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "Vacía";
            double mb = bytes / (1024.0 * 1024.0);
            if (mb < 1024.0) return string.Format("{0:0} MB", Math.Max(1, mb));
            return string.Format("{0:0.0} GB", mb / 1024.0);
        }

        private static string RenderPngBase64(bool armed, long sz, long items)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(armed ? Color.FromArgb(127, 29, 29) : Color.FromArgb(16, 18, 24));

                Color accent = armed
                    ? Color.FromArgb(254, 202, 202)
                    : (items == 0 ? Color.FromArgb(74, 222, 128) : Color.FromArgb(250, 204, 21));

                string top = armed ? "¿VACIAR?" : "PAPELERA";
                string mid = armed ? "Pulsa otra vez" : FormatSize(sz);
                string bot = items == 0 ? "0 archivos" : (items + " archivo(s)");

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(185, 195, 210)))
                using (var topFont = new Font("Segoe UI", 12f, FontStyle.Bold))
                using (var midFont = new Font("Segoe UI", armed ? 14f : 21f, FontStyle.Bold))
                using (var botFont = new Font("Segoe UI", 10f, FontStyle.Regular))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString(top, topFont, accBrush, new RectangleF(4, 18, 136, 24), sf);
                    g.DrawString(mid, midFont, whiteBrush, new RectangleF(4, 46, 136, 54), sf);
                    g.DrawString(bot, botFont, dimBrush, new RectangleF(4, 106, 136, 24), sf);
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
