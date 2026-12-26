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
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace AlwaysOnTopPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public string LastSig = "";
    }

    internal static class NativeWin
    {
        public const int GWL_EXSTYLE = -20;
        public const int WS_EX_TOPMOST = 0x00000008;
        public static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        public static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        public const uint SWP_NOMOVE = 0x0002;
        public const uint SWP_NOSIZE = 0x0001;
        public const uint SWP_NOACTIVATE = 0x0010;

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtr")]
        public static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll")]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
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
                    _forceRefresh = true;
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "keyDown")
                {
                    ToggleActiveWindowPin();
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.LastSig = "";
                    _forceRefresh = true;
                }
            }
            catch { }
        }

        private static void ToggleActiveWindowPin()
        {
            try
            {
                IntPtr hwnd = NativeWin.GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return;

                string procName = GetProcName(hwnd);
                if (IsIgnored(procName)) return;

                bool isTop = IsTopMost(hwnd);
                NativeWin.SetWindowPos(
                    hwnd,
                    isTop ? NativeWin.HWND_NOTOPMOST : NativeWin.HWND_TOPMOST,
                    0, 0, 0, 0,
                    NativeWin.SWP_NOMOVE | NativeWin.SWP_NOSIZE | NativeWin.SWP_NOACTIVATE);
            }
            catch { }
        }

        private static bool IsTopMost(IntPtr hwnd)
        {
            long exStyle = NativeWin.GetWindowLongPtr64(hwnd, NativeWin.GWL_EXSTYLE).ToInt64();
            return (exStyle & NativeWin.WS_EX_TOPMOST) != 0;
        }

        private static string GetProcName(IntPtr hwnd)
        {
            try
            {
                uint pid;
                NativeWin.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return "";
                using (var p = Process.GetProcessById((int)pid))
                    return p.ProcessName ?? "";
            }
            catch { return ""; }
        }

        private static bool IsIgnored(string procName)
        {
            if (string.IsNullOrEmpty(procName)) return true;
            string l = procName.ToLowerInvariant();
            return l == "explorer" || l == "stream station" || l == "streamdock" ||
                   l == "shellexperiencehost" || l == "startmenuexperiencehost" || l == "searchhost";
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty)
                {
                    IntPtr hwnd = NativeWin.GetForegroundWindow();
                    string procName = hwnd != IntPtr.Zero ? GetProcName(hwnd) : "";
                    bool valid = hwnd != IntPtr.Zero && !IsIgnored(procName);
                    bool pinned = valid && IsTopMost(hwnd);
                    string label = valid ? procName : "Ninguna";

                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        string sig = string.Format("{0}|{1}|{2}", valid, pinned, label);
                        if (sig == ctx.LastSig) continue;
                        ctx.LastSig = sig;

                        string b64 = RenderPngBase64(valid, pinned, label);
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

                await Task.Delay(_forceRefresh ? 100 : 400, ct).ConfigureAwait(false);
                _forceRefresh = false;
            }
        }

        private static string RenderPngBase64(bool valid, bool pinned, string appName)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(pinned ? Color.FromArgb(16, 42, 32) : Color.FromArgb(16, 18, 24));

                Color accent = !valid
                    ? Color.FromArgb(120, 130, 148)
                    : (pinned ? Color.FromArgb(74, 222, 128) : Color.FromArgb(148, 163, 184));

                string topText = pinned ? "PIN ON" : "PIN OFF";
                string botText = pinned ? "Fijada encima" : "Pulsa para fijar";

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(185, 195, 210)))
                using (var topFont = new Font("Segoe UI", 12.5f, FontStyle.Bold))
                using (var mainFont = new Font("Segoe UI", 14.5f, FontStyle.Bold))
                using (var botFont = new Font("Segoe UI", 9.5f, FontStyle.Regular))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString(topText, topFont, accBrush, new RectangleF(4, 18, 136, 24), sf);
                    g.DrawString(appName, mainFont, whiteBrush, new RectangleF(8, 46, 128, 56), sf);
                    g.DrawString(botText, botFont, dimBrush, new RectangleF(4, 108, 136, 24), sf);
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
