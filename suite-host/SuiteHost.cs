using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace SuiteHost
{
    internal class ChildWorker
    {
        public string ExeName;
        public string[] ActionPrefixes;
        public Process Proc;
        public WebSocket Ws;
        public SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        public ConcurrentDictionary<string, string> ReplayEvents = new ConcurrentDictionary<string, string>();
    }

    internal static class Program
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 10 * 1024 * 1024 };
        private static readonly SemaphoreSlim UpLock = new SemaphoreSlim(1, 1);
        private static readonly ConcurrentDictionary<string, ChildWorker> ContextMap = new ConcurrentDictionary<string, ChildWorker>();
        private static readonly List<ChildWorker> Workers = new List<ChildWorker>();
        private static ClientWebSocket _upstream;
        private static string _baseDir;

        public static void Main(string[] args)
        {
            RunAsync(args).GetAwaiter().GetResult();
        }

        private static async Task RunAsync(string[] args)
        {
            _baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string port = null, pluginUuid = null, registerEvent = null, info = "{}";
            for (int i = 0; i < args.Length - 1; i++)
            {
                string key = args[i].TrimStart('-').ToLowerInvariant();
                if (key == "port") port = args[i + 1];
                else if (key == "pluginuuid") pluginUuid = args[i + 1];
                else if (key == "registerevent") registerEvent = args[i + 1];
                else if (key == "info") info = args[i + 1];
            }
            if (string.IsNullOrEmpty(port) || string.IsNullOrEmpty(pluginUuid) || string.IsNullOrEmpty(registerEvent))
                return;

            LoadRoutes();

            int localPort = FindFreePort();
            var listener = new HttpListener();
            listener.Prefixes.Add("http://127.0.0.1:" + localPort + "/");
            listener.Start();

            using (_upstream = new ClientWebSocket())
            {
                await _upstream.ConnectAsync(new Uri("ws://127.0.0.1:" + port), CancellationToken.None).ConfigureAwait(false);
                await SendUpstreamAsync(Json.Serialize(new Dictionary<string, object>
                {
                    { "event", registerEvent },
                    { "uuid", pluginUuid }
                })).ConfigureAwait(false);

                var cts = new CancellationTokenSource();
                var acceptTask = AcceptChildrenLoopAsync(listener, cts.Token);

                // Spawn all child exes pointing to our local proxy port and auto-respawn if one exits
                for (int i = 0; i < Workers.Count; i++)
                {
                    int idx = i;
                    var _ = Task.Run(() => WatchChildAsync(idx, localPort, info, cts.Token));
                }

                await UpstreamReceiveLoopAsync(cts.Token).ConfigureAwait(false);
                cts.Cancel();
                try { listener.Stop(); } catch { }
                KillChildren();
                try { await acceptTask.ConfigureAwait(false); } catch { }
            }
        }

        private static async Task WatchChildAsync(int idx, int localPort, string info, CancellationToken ct)
        {
            var w = Workers[idx];
            string exePath = Path.Combine(_baseDir, w.ExeName);
            if (!File.Exists(exePath)) return;

            string childArgs = string.Format("-port {0} -pluginUUID child_{1} -registerEvent registerPlugin -info \"{2}\"",
                localPort, idx, info.Replace("\"", "\\\""));

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    w.Proc = Process.Start(new ProcessStartInfo(exePath, childArgs)
                    {
                        WorkingDirectory = _baseDir,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    if (w.Proc != null)
                    {
                        while (!ct.IsCancellationRequested && !w.Proc.HasExited)
                            await Task.Delay(500, ct).ConfigureAwait(false);
                    }
                }
                catch { }
                if (!ct.IsCancellationRequested)
                    await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }

        private static void LoadRoutes()
        {
            string routesFile = Path.Combine(_baseDir, "routes.txt");
            if (!File.Exists(routesFile)) return;
            foreach (string line in File.ReadAllLines(routesFile, Encoding.UTF8))
            {
                string t = line.Trim();
                if (string.IsNullOrEmpty(t) || t.StartsWith("#")) continue;
                int eq = t.IndexOf('=');
                if (eq <= 0) continue;
                string exe = t.Substring(0, eq).Trim();
                string[] prefixes = t.Substring(eq + 1).Split(',');
                for (int i = 0; i < prefixes.Length; i++) prefixes[i] = prefixes[i].Trim();
                Workers.Add(new ChildWorker { ExeName = exe, ActionPrefixes = prefixes });
            }
        }

        private static int FindFreePort()
        {
            var l = new TcpListener(IPAddress.Loopback, 0);
            l.Start();
            int p = ((IPEndPoint)l.LocalEndpoint).Port;
            l.Stop();
            return p;
        }

        private static async Task AcceptChildrenLoopAsync(HttpListener listener, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var ctx = await listener.GetContextAsync().ConfigureAwait(false);
                    if (!ctx.Request.IsWebSocketRequest)
                    {
                        ctx.Response.StatusCode = 400;
                        ctx.Response.Close();
                        continue;
                    }
                    var wsCtx = await ctx.AcceptWebSocketAsync(null).ConfigureAwait(false);
                    var _ = Task.Run(() => HandleChildWsAsync(wsCtx.WebSocket, ct));
                }
                catch { break; }
            }
        }

        private static async Task HandleChildWsAsync(WebSocket ws, CancellationToken ct)
        {
            ChildWorker owner = null;
            var buf = new byte[65536];
            var ms = new MemoryStream();
            try
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult res;
                    do
                    {
                        res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), ct).ConfigureAwait(false);
                        if (res.MessageType == WebSocketMessageType.Close) return;
                        ms.Write(buf, 0, res.Count);
                    } while (!res.EndOfMessage);

                    string raw = Encoding.UTF8.GetString(ms.ToArray());
                    if (owner == null)
                    {
                        var msg = Json.Deserialize<Dictionary<string, object>>(raw);
                        if (msg != null && msg.ContainsKey("uuid"))
                        {
                            string u = msg["uuid"] as string ?? "";
                            if (u.StartsWith("child_"))
                            {
                                int idx;
                                if (int.TryParse(u.Substring(6), out idx) && idx >= 0 && idx < Workers.Count)
                                {
                                    owner = Workers[idx];
                                    owner.Ws = ws;
                                    foreach (var kv in owner.ReplayEvents)
                                        await SendToChildAsync(owner, kv.Value).ConfigureAwait(false);
                                }
                            }
                        }
                        continue; // Do not forward child registerPlugin upstream
                    }

                    await SendUpstreamAsync(raw).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private static async Task UpstreamReceiveLoopAsync(CancellationToken ct)
        {
            var buf = new byte[65536];
            var ms = new MemoryStream();
            while (_upstream.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await _upstream.ReceiveAsync(new ArraySegment<byte>(buf), ct).ConfigureAwait(false);
                    if (res.MessageType == WebSocketMessageType.Close) return;
                    ms.Write(buf, 0, res.Count);
                } while (!res.EndOfMessage);

                string raw = Encoding.UTF8.GetString(ms.ToArray());
                await RouteDownstreamAsync(raw).ConfigureAwait(false);
            }
        }

        private static async Task RouteDownstreamAsync(string raw)
        {
            try
            {
                var msg = Json.Deserialize<Dictionary<string, object>>(raw);
                if (msg == null) return;

                string action = msg.ContainsKey("action") ? msg["action"] as string : null;
                string context = msg.ContainsKey("context") ? msg["context"] as string : null;

                ChildWorker target = null;
                if (!string.IsNullOrEmpty(action))
                {
                    foreach (var w in Workers)
                    {
                        foreach (string p in w.ActionPrefixes)
                        {
                            if (action.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                            {
                                target = w;
                                break;
                            }
                        }
                        if (target != null) break;
                    }
                    if (target != null && !string.IsNullOrEmpty(context))
                        ContextMap[context] = target;
                }
                else if (!string.IsNullOrEmpty(context))
                {
                    ContextMap.TryGetValue(context, out target);
                }

                if (target != null)
                {
                    string evt = msg.ContainsKey("event") ? msg["event"] as string : "";
                    if (!string.IsNullOrEmpty(context))
                    {
                        if (evt == "willAppear" || evt == "didReceiveSettings")
                            target.ReplayEvents[evt + "|" + context] = raw;
                        else if (evt == "willDisappear")
                        {
                            string dummy;
                            target.ReplayEvents.TryRemove("willAppear|" + context, out dummy);
                            target.ReplayEvents.TryRemove("didReceiveSettings|" + context, out dummy);
                        }
                    }
                    await SendToChildAsync(target, raw).ConfigureAwait(false);
                }
                else
                {
                    // Broadcast global events (e.g. didReceiveGlobalSettings) to all workers
                    foreach (var w in Workers)
                        await SendToChildAsync(w, raw).ConfigureAwait(false);
                }
            }
            catch { }
        }

        private static async Task SendToChildAsync(ChildWorker w, string raw)
        {
            if (w.Ws == null || w.Ws.State != WebSocketState.Open) return;
            byte[] bytes = Encoding.UTF8.GetBytes(raw);
            await w.SendLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (w.Ws != null && w.Ws.State == WebSocketState.Open)
                    await w.Ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally { w.SendLock.Release(); }
        }

        private static async Task SendUpstreamAsync(string raw)
        {
            if (_upstream == null || _upstream.State != WebSocketState.Open) return;
            byte[] bytes = Encoding.UTF8.GetBytes(raw);
            await UpLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_upstream.State == WebSocketState.Open)
                    await _upstream.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
            finally { UpLock.Release(); }
        }

        private static void KillChildren()
        {
            foreach (var w in Workers)
            {
                try { if (w.Proc != null && !w.Proc.HasExited) w.Proc.Kill(); } catch { }
            }
        }
    }
}
