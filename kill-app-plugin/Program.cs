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

namespace KillAppPlugin
{
    internal enum KillPhase
    {
        Idle,
        Armed,
        Killed
    }

    internal class ContextState
    {
        public string ContextId;
        public KillPhase Phase = KillPhase.Idle;
        public uint ArmedPid;
        public string ArmedName = "";
        public DateTime PhaseUntil = DateTime.MinValue;
        public string LastSig = "";
    }

    internal static class NativeWin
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
                    HandleKeyPress(state);
                    state.LastSig = "";
                    _forceRefresh = true;
                }
            }
            catch { }
        }

        private static void HandleKeyPress(ContextState state)
        {
            if (state.Phase == KillPhase.Armed && DateTime.UtcNow <= state.PhaseUntil && state.ArmedPid > 0)
            {
                try
                {
                    using (var proc = Process.GetProcessById((int)state.ArmedPid))
                    {
                        if (!IsProtectedProcess(proc.ProcessName))
                        {
                            proc.Kill();
                            state.Phase = KillPhase.Killed;
                            state.PhaseUntil = DateTime.UtcNow.AddSeconds(1.5);
                            return;
                        }
                    }
                }
                catch { }

                state.Phase = KillPhase.Idle;
                return;
            }

            uint pid;
            string name;
            if (GetForegroundInfo(out pid, out name) && !IsProtectedProcess(name))
            {
                state.Phase = KillPhase.Armed;
                state.ArmedPid = pid;
                state.ArmedName = name;
                state.PhaseUntil = DateTime.UtcNow.AddSeconds(3);
            }
        }

        private static bool GetForegroundInfo(out uint pid, out string procName)
        {
            pid = 0;
            procName = "";
            try
            {
                IntPtr hwnd = NativeWin.GetForegroundWindow();
                if (hwnd == IntPtr.Zero) return false;
                NativeWin.GetWindowThreadProcessId(hwnd, out pid);
                if (pid == 0) return false;
                using (var proc = Process.GetProcessById((int)pid))
                {
                    procName = proc.ProcessName ?? "";
                    return !string.IsNullOrEmpty(procName);
                }
            }
            catch { }
            return false;
        }

        private static bool IsProtectedProcess(string procName)
        {
            if (string.IsNullOrEmpty(procName)) return true;
            string l = procName.ToLowerInvariant();
            return l == "explorer" || l == "dwm" || l == "csrss" || l == "winlogon" ||
                   l == "svchost" || l == "system" || l == "idle" || l == "taskmgr" ||
                   l == "stream station" || l == "streamdock" || l == "killappplugin" ||
                   l == "shellexperiencehost" || l == "startmenuexperiencehost" || l == "searchhost";
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty)
                {
                    uint fgPid;
                    string fgName;
                    bool hasFg = GetForegroundInfo(out fgPid, out fgName);

                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        if (ctx.Phase != KillPhase.Idle && DateTime.UtcNow > ctx.PhaseUntil)
                        {
                            ctx.Phase = KillPhase.Idle;
                        }

                        string displayName = ctx.Phase == KillPhase.Idle
                            ? (hasFg ? (IsProtectedProcess(fgName) ? "Protegido" : fgName) : "Ninguna")
                            : ctx.ArmedName;

                        await UpdateContextAsync(ctx, displayName).ConfigureAwait(false);
                    }
                }

                await Task.Delay(_forceRefresh ? 100 : 400, ct).ConfigureAwait(false);
                _forceRefresh = false;
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, string displayName)
        {
            string sig = string.Format("{0}|{1}", ctx.Phase, displayName);
            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            string b64 = RenderPngBase64(ctx.Phase, displayName);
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

        private static string RenderPngBase64(KillPhase phase, string appName)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

                Color bg = phase == KillPhase.Armed
                    ? Color.FromArgb(127, 29, 29)
                    : (phase == KillPhase.Killed ? Color.FromArgb(20, 83, 45) : Color.FromArgb(16, 18, 24));
                g.Clear(bg);

                Color accent = phase == KillPhase.Armed
                    ? Color.FromArgb(254, 202, 202)
                    : (phase == KillPhase.Killed ? Color.FromArgb(74, 222, 128) : Color.FromArgb(239, 68, 68));

                string topText = phase == KillPhase.Armed
                    ? "¿CERRAR?"
                    : (phase == KillPhase.Killed ? "CERRADO ✓" : "KILL APP");

                string botText = phase == KillPhase.Armed
                    ? "Pulsa otra vez"
                    : (phase == KillPhase.Killed ? "Proceso cerrado" : "2x toque = cerrar");

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(190, 200, 215)))
                using (var topFont = new Font("Segoe UI", 12f, FontStyle.Bold))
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
