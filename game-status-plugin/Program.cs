using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace GameStatusPlugin
{
    internal enum ButtonKind
    {
        Split,
        PcOnly,
        SonyOnly
    }

    internal class ContextState
    {
        public string ContextId;
        public ButtonKind Kind;
        public string LastSig = "";
    }

    internal class PcGameStatus
    {
        public bool IsPlaying;
        public string Source = "PC"; // STEAM, PC, EPIC, etc.
        public string GameName = "Libre";
        public byte[] ImageBytes;
    }

    internal class SonyGameStatus
    {
        public bool IsPlaying;
        public bool Online;
        public string Platform = "PSN"; // PS5, PS4, REMOTE, PSN
        public string GameName = "Libre";
        public byte[] ImageBytes;
    }

    internal static class Program
    {
        private const string ActionSplit = "com.streamcraft.gamestatus.split";
        private const string ActionPc = "com.streamcraft.gamestatus.pc";
        private const string ActionSony = "com.streamcraft.gamestatus.sony";

        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;

        // PSN state
        private static string _npsso = "";
        private static string _psnAccessToken = "";
        private static DateTime _psnTokenExpiry = DateTime.MinValue;
        private static DateTime _lastPsnPoll = DateTime.MinValue;
        private static SonyGameStatus _cachedPsn = new SonyGameStatus { GameName = "Sin PSN" };
        private static int _lastLanState = -1; // -1 = unknown, 0 = off, 1 = standby, 2 = awake

        private static readonly Dictionary<int, string> SteamAppCache = new Dictionary<int, string>();
        private static readonly Dictionary<string, byte[]> ImageCache = new Dictionary<string, byte[]>();

        private static readonly string LogPath = Path.Combine(Path.GetTempPath(), "StreamCraft_GameStatus.log");
        private static void Log(string msg)
        {
            try
            {
                File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss ") + msg + Environment.NewLine);
            }
            catch { }
        }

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

                await SendJsonAsync(new Dictionary<string, object>
                {
                    { "event", "getGlobalSettings" },
                    { "context", pluginUuid }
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
                string action = msg.ContainsKey("action") ? msg["action"] as string : null;

                if (evt == "didReceiveGlobalSettings")
                {
                    ExtractNpssoFromPayload(msg);
                    return;
                }

                if (string.IsNullOrEmpty(context)) return;

                if (evt == "willAppear")
                {
                    ButtonKind kind = ParseKind(action);
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id, Kind = kind });
                    state.Kind = kind;
                    state.LastSig = "";
                    ExtractNpssoFromPayload(msg);
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "didReceiveSettings")
                {
                    ExtractNpssoFromPayload(msg);
                    ContextState state;
                    if (Contexts.TryGetValue(context, out state))
                        state.LastSig = "";
                }
                else if (evt == "keyDown")
                {
                    _lastPsnPoll = DateTime.MinValue; // Force immediate PSN refresh
                    ContextState state;
                    if (Contexts.TryGetValue(context, out state))
                        state.LastSig = "";
                }
            }
            catch
            {
            }
        }

        private static void ExtractNpssoFromPayload(Dictionary<string, object> msg)
        {
            try
            {
                if (!msg.ContainsKey("payload")) return;
                var payload = msg["payload"] as Dictionary<string, object>;
                if (payload == null) return;
                var settings = payload.ContainsKey("settings") ? payload["settings"] as Dictionary<string, object> : null;
                if (settings == null) return;

                if (settings.ContainsKey("npsso"))
                {
                    string rawToken = (settings["npsso"] as string ?? "").Trim();
                    var mTok = Regex.Match(rawToken, "[A-Za-z0-9]{40,}");
                    string token = mTok.Success ? mTok.Value : rawToken.Trim('"', '\'', ' ', '\t', '\r', '\n');
                    Log("ExtractNpsso len=" + token.Length);
                    if (token != _npsso)
                    {
                        _npsso = token;
                        _psnAccessToken = "";
                        _psnTokenExpiry = DateTime.MinValue;
                        _lastPsnPoll = DateTime.MinValue;
                    }
                }
            }
            catch
            {
            }
        }

        private static ButtonKind ParseKind(string action)
        {
            if (string.Equals(action, ActionPc, StringComparison.OrdinalIgnoreCase))
                return ButtonKind.PcOnly;
            if (string.Equals(action, ActionSony, StringComparison.OrdinalIgnoreCase))
                return ButtonKind.SonyOnly;
            return ButtonKind.Split;
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty)
                {
                    var pc = ReadPcGameStatus();
                    var sony = await ReadSonyStatusAsync().ConfigureAwait(false);

                    foreach (var kv in Contexts)
                    {
                        await UpdateContextAsync(kv.Value, pc, sony).ConfigureAwait(false);
                    }
                }

                await Task.Delay(2000, ct).ConfigureAwait(false);
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, PcGameStatus pc, SonyGameStatus sony)
        {
            string sig = string.Format("{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}|{8}|{9}",
                ctx.Kind, pc.IsPlaying, pc.Source, pc.GameName, pc.ImageBytes != null ? pc.ImageBytes.Length : 0,
                sony.IsPlaying, sony.Online, sony.Platform, sony.GameName, sony.ImageBytes != null ? sony.ImageBytes.Length : 0);

            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            string b64 = RenderPngBase64(ctx.Kind, pc, sony);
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

        private static PcGameStatus ReadPcGameStatus()
        {
            // 1. Check Steam RunningAppID in Registry
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam"))
                {
                    if (key != null)
                    {
                        object appIdObj = key.GetValue("RunningAppID");
                        int appId = appIdObj != null ? Convert.ToInt32(appIdObj) : 0;
                        if (appId > 0)
                        {
                            string steamPath = key.GetValue("SteamPath") as string ?? @"C:\Program Files (x86)\Steam";
                            string gameName = ResolveSteamAppName(steamPath, appId);
                            string exePath = FindSteamRunningExePath(steamPath, appId);
                            return new PcGameStatus
                            {
                                IsPlaying = true,
                                Source = "STEAM",
                                GameName = string.IsNullOrEmpty(gameName) ? ("App " + appId) : gameName,
                                ImageBytes = GetCachedExeIconBytes(exePath)
                            };
                        }
                    }
                }
            }
            catch
            {
            }

            // 2. Check RTSS active 3D app
            string rtssExePath;
            string rtssApp = ReadActiveRtssAppName(out rtssExePath);
            if (!string.IsNullOrEmpty(rtssApp))
            {
                return new PcGameStatus
                {
                    IsPlaying = true,
                    Source = "PC 3D",
                    GameName = rtssApp,
                    ImageBytes = GetCachedExeIconBytes(rtssExePath)
                };
            }

            // 3. Check common game library processes
            try
            {
                foreach (var proc in Process.GetProcesses())
                {
                    try
                    {
                        string pname = proc.ProcessName;
                        if (string.IsNullOrEmpty(pname)) continue;
                        string path = "";
                        try { path = proc.MainModule != null ? proc.MainModule.FileName : ""; } catch { }
                        if (string.IsNullOrEmpty(path)) continue;

                        string lower = path.ToLowerInvariant();
                        if (lower.Contains(@"\steamlibrary\steamapps\common\") ||
                            lower.Contains(@"\steam\steamapps\common\"))
                        {
                            if (!IsHelperExe(pname))
                                return new PcGameStatus { IsPlaying = true, Source = "STEAM", GameName = CleanGameName(pname), ImageBytes = GetCachedExeIconBytes(path) };
                        }
                        else if (lower.Contains(@"\epic games\") && !lower.Contains("epicgameslauncher"))
                        {
                            if (!IsHelperExe(pname))
                                return new PcGameStatus { IsPlaying = true, Source = "EPIC", GameName = CleanGameName(pname), ImageBytes = GetCachedExeIconBytes(path) };
                        }
                        else if (lower.Contains(@"\riot games\") && !lower.Contains("riotclient"))
                        {
                            if (!IsHelperExe(pname))
                                return new PcGameStatus { IsPlaying = true, Source = "RIOT", GameName = CleanGameName(pname), ImageBytes = GetCachedExeIconBytes(path) };
                        }
                        else if (lower.Contains(@"\xboxgames\") || lower.Contains(@"\ea games\") || lower.Contains(@"\ubisoft\"))
                        {
                            if (!IsHelperExe(pname))
                                return new PcGameStatus { IsPlaying = true, Source = "PC", GameName = CleanGameName(pname), ImageBytes = GetCachedExeIconBytes(path) };
                        }
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
            catch
            {
            }

            return new PcGameStatus { IsPlaying = false, Source = "PC / STEAM", GameName = "Libre" };
        }

        private static bool IsHelperExe(string pname)
        {
            string l = pname.ToLowerInvariant();
            return l.Contains("crash") || l.Contains("helper") || l.Contains("updater") ||
                   l.Contains("webhelper") || l.Contains("cef") || l.Contains("anticheat") ||
                   l.Contains("launcher") || l.Contains("bootstrap");
        }

        private static string CleanGameName(string raw)
        {
            return raw.Replace("-Win64-Shipping", "").Replace("_x64", "").Trim();
        }

        private static string ResolveSteamAppName(string steamPath, int appId)
        {
            string cached;
            if (SteamAppCache.TryGetValue(appId, out cached))
                return cached;

            var libraries = new List<string>();
            string normalized = steamPath.Replace('/', '\\');
            libraries.Add(normalized);

            try
            {
                string vdfPath = Path.Combine(normalized, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdfPath))
                {
                    string vdf = File.ReadAllText(vdfPath, Encoding.UTF8);
                    foreach (Match m in Regex.Matches(vdf, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string p = m.Groups[1].Value.Replace("\\\\", "\\");
                        if (!libraries.Contains(p))
                            libraries.Add(p);
                    }
                }
            }
            catch { }

            foreach (string lib in libraries)
            {
                try
                {
                    string acf = Path.Combine(lib, "steamapps", "appmanifest_" + appId + ".acf");
                    if (File.Exists(acf))
                    {
                        string content = File.ReadAllText(acf, Encoding.UTF8);
                        var m = Regex.Match(content, "\"name\"\\s+\"([^\"]+)\"");
                        if (m.Success)
                        {
                            string name = m.Groups[1].Value;
                            SteamAppCache[appId] = name;
                            return name;
                        }
                    }
                }
                catch { }
            }

            return null;
        }

        private static byte[] GetCachedExeIconBytes(string exePath)
        {
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath)) return null;
            byte[] cached;
            if (ImageCache.TryGetValue(exePath, out cached)) return cached;

            try
            {
                using (var ico = Icon.ExtractAssociatedIcon(exePath))
                {
                    if (ico != null)
                    {
                        using (var bmp = ico.ToBitmap())
                        using (var ms = new MemoryStream())
                        {
                            bmp.Save(ms, ImageFormat.Png);
                            byte[] bytes = ms.ToArray();
                            ImageCache[exePath] = bytes;
                            return bytes;
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static string FindSteamRunningExePath(string steamPath, int appId)
        {
            try
            {
                foreach (var proc in Process.GetProcesses())
                {
                    try
                    {
                        string path = proc.MainModule != null ? proc.MainModule.FileName : "";
                        if (!string.IsNullOrEmpty(path))
                        {
                            string l = path.ToLowerInvariant();
                            if ((l.Contains(@"\steamapps\common\") || l.Contains(@"\steamlibrary\steamapps\common\")) &&
                                !IsHelperExe(proc.ProcessName))
                            {
                                return path;
                            }
                        }
                    }
                    catch { }
                    finally { proc.Dispose(); }
                }
            }
            catch { }
            return null;
        }

        private static string ReadActiveRtssAppName(out string exePath)
        {
            exePath = null;
            try
            {
                using (var mmf = MemoryMappedFile.OpenExisting("RTSSSharedMemoryV2", MemoryMappedFileRights.Read))
                {
                    uint sig, ver, entrySize, arrOffset, arrCount;
                    using (var hdr = mmf.CreateViewAccessor(0, 32, MemoryMappedFileAccess.Read))
                    {
                        sig = hdr.ReadUInt32(0);
                        ver = hdr.ReadUInt32(4);
                        entrySize = hdr.ReadUInt32(8);
                        arrOffset = hdr.ReadUInt32(12);
                        arrCount = hdr.ReadUInt32(16);
                    }

                    if (sig != 0x52545353 || ver < 0x00020000 || entrySize < 284 || arrCount == 0)
                        return null;

                    uint nowTick = unchecked((uint)Environment.TickCount);
                    byte[] nameBytes = new byte[260];

                    using (var view = mmf.CreateViewAccessor(arrOffset, (long)entrySize * arrCount, MemoryMappedFileAccess.Read))
                    {
                        for (uint i = 0; i < arrCount; i++)
                        {
                            long baseOff = (long)i * entrySize;
                            uint pid = view.ReadUInt32(baseOff);
                            if (pid == 0) continue;

                            uint time1 = view.ReadUInt32(baseOff + 272);
                            uint frames = view.ReadUInt32(baseOff + 276);
                            if (unchecked(nowTick - time1) > 2500 || frames == 0) continue;

                            view.ReadArray(baseOff + 4, nameBytes, 0, 260);
                            int zeroIdx = Array.IndexOf(nameBytes, (byte)0);
                            string rawName = Encoding.Default.GetString(nameBytes, 0, zeroIdx >= 0 ? zeroIdx : 260);
                            string exeName = Path.GetFileNameWithoutExtension(rawName);
                            if (!string.IsNullOrEmpty(exeName) && !IsIgnoredRtssApp(exeName))
                            {
                                exePath = rawName;
                                return exeName;
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private static bool IsIgnoredRtssApp(string exeName)
        {
            string l = exeName.ToLowerInvariant();
            return l.Contains("smartconnect") || l.Contains("readyfor") ||
                   l.Contains("stream station") || l.Contains("streamdock") ||
                   l.Contains("inzonehub") || l.Contains("lghub") ||
                   l.Contains("wallpaper") || l.Contains("discord") ||
                   l.Contains("chrome") || l.Contains("msedge") ||
                   l.Contains("firefox") || l.Contains("opera") ||
                   l.Contains("cef") || l.Contains("obs64");
        }

        private static async Task<SonyGameStatus> ReadSonyStatusAsync()
        {
            // 1. Check local Remote Play / Chiaki-ng first
            try
            {
                if (Process.GetProcessesByName("chiaki").Length > 0)
                    return new SonyGameStatus { IsPlaying = true, Online = true, Platform = "CHIAKI", GameName = "PS Remote Play" };
                if (Process.GetProcessesByName("RemotePlay").Length > 0)
                    return new SonyGameStatus { IsPlaying = true, Online = true, Platform = "REMOTE", GameName = "PS Remote Play" };
            }
            catch { }

            // 2. Check PS5 on local network via UDP broadcast (works with DHCP)
            int lanState = CheckPs5LanState();
            if (lanState == 0)
            {
                return new SonyGameStatus { IsPlaying = false, Online = false, Platform = "PS5", GameName = "Apagada" };
            }
            if (lanState == 1)
            {
                return new SonyGameStatus { IsPlaying = false, Online = false, Platform = "PS5", GameName = "En reposo" };
            }

            // 3. If NPSSO configured, poll PSN every 20 seconds
            if (string.IsNullOrEmpty(_npsso))
            {
                return new SonyGameStatus { IsPlaying = false, Online = true, Platform = "PS5", GameName = "Encendida (Sin PSN)" };
            }

            if ((DateTime.UtcNow - _lastPsnPoll).TotalSeconds < 20)
            {
                return _cachedPsn;
            }

            _lastPsnPoll = DateTime.UtcNow;
            try
            {
                if (string.IsNullOrEmpty(_psnAccessToken) || DateTime.UtcNow >= _psnTokenExpiry)
                {
                    await RefreshPsnTokenAsync().ConfigureAwait(false);
                }

                if (!string.IsNullOrEmpty(_psnAccessToken))
                {
                    using (var client = new HttpClient())
                    {
                        client.Timeout = TimeSpan.FromSeconds(8);
                        client.DefaultRequestHeaders.Add("Authorization", "Bearer " + _psnAccessToken);
                        client.DefaultRequestHeaders.Add("User-Agent", "Mozilla/5.0 (Linux; Android 13; Pixel 7) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Mobile Safari/537.36");
                        client.DefaultRequestHeaders.Add("Accept", "application/json");
                        client.DefaultRequestHeaders.Add("Accept-Language", "es-ES,es;q=0.9,en;q=0.8");
                        var resp = await client.GetAsync("https://m.np.playstation.com/api/userProfile/v1/internal/users/me/presences?type=primary").ConfigureAwait(false);
                        string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        Log("Presence HTTP " + (int)resp.StatusCode);
                        if (resp.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            _psnAccessToken = "";
                            return _cachedPsn;
                        }

                        if (resp.IsSuccessStatusCode)
                        {
                            var data = Json.Deserialize<Dictionary<string, object>>(body);
                            var basic = data != null && data.ContainsKey("basicPresence")
                                ? data["basicPresence"] as Dictionary<string, object>
                                : null;

                            if (basic != null)
                            {
                                string avail = basic.ContainsKey("availability") ? (basic["availability"] as string ?? "") : "";
                                bool online = !avail.Equals("offline", StringComparison.OrdinalIgnoreCase);

                                string plat = "PSN";
                                var platInfo = basic.ContainsKey("primaryPlatformInfo")
                                    ? basic["primaryPlatformInfo"] as Dictionary<string, object>
                                    : null;
                                if (platInfo != null && platInfo.ContainsKey("platform"))
                                    plat = platInfo["platform"] as string ?? "PSN";

                                string title = null;
                                var titles = basic.ContainsKey("gameTitleInfoList")
                                    ? basic["gameTitleInfoList"] as System.Collections.ArrayList
                                    : null;
                                if (titles != null && titles.Count > 0)
                                {
                                    var first = titles[0] as Dictionary<string, object>;
                                    if (first != null && first.ContainsKey("titleName"))
                                        title = first["titleName"] as string;
                                }

                                _cachedPsn = new SonyGameStatus
                                {
                                    IsPlaying = !string.IsNullOrEmpty(title),
                                    Online = online,
                                    Platform = plat,
                                    GameName = !string.IsNullOrEmpty(title) ? title : (online ? "En menú (" + plat + ")" : "Desconectado")
                                };
                                return _cachedPsn;
                            }
                        }

                        // Fallback to web.np.playstation.com GraphQL getUserGameList (not blocked by Akamai)
                        string gqlUrl = "https://web.np.playstation.com/api/graphql/v1/op?operationName=getUserGameList" +
                            "&variables=" + Uri.EscapeDataString("{\"categories\":\"ps4_game,ps5_native_game\",\"limit\":3}") +
                            "&extensions=" + Uri.EscapeDataString("{\"persistedQuery\":{\"version\":1,\"sha256Hash\":\"e780a6d8b921ef0c59ec01ea5c5255671272ca0d819edb61320914cf7a78b3ae\"}}");

                        var gqlReq = (HttpWebRequest)WebRequest.Create(gqlUrl);
                        gqlReq.Method = "GET";
                        gqlReq.ContentType = "application/json";
                        gqlReq.Accept = "application/json";
                        gqlReq.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";
                        gqlReq.Headers.Add("Authorization", "Bearer " + _psnAccessToken);
                        gqlReq.Headers.Add("Origin", "https://www.playstation.com");
                        gqlReq.Timeout = 8000;

                        string gqlBody = "";
                        int gqlCode = 0;
                        using (var gqlResp = (HttpWebResponse)await gqlReq.GetResponseAsync().ConfigureAwait(false))
                        using (var sr = new StreamReader(gqlResp.GetResponseStream(), Encoding.UTF8))
                        {
                            gqlCode = (int)gqlResp.StatusCode;
                            gqlBody = await sr.ReadToEndAsync().ConfigureAwait(false);
                        }
                        Log("GraphQL HTTP " + gqlCode + " len=" + gqlBody.Length);
                        if (gqlCode >= 200 && gqlCode < 300)
                        {
                            var gData = Json.Deserialize<Dictionary<string, object>>(gqlBody);
                            var dataNode = gData != null && gData.ContainsKey("data") ? gData["data"] as Dictionary<string, object> : null;
                            var libNode = dataNode != null && dataNode.ContainsKey("gameLibraryTitlesRetrieve") ? dataNode["gameLibraryTitlesRetrieve"] as Dictionary<string, object> : null;
                            var games = libNode != null && libNode.ContainsKey("games") ? libNode["games"] as System.Collections.ArrayList : null;
                            if (games != null && games.Count > 0)
                            {
                                var g0 = games[0] as Dictionary<string, object>;
                                if (g0 != null)
                                {
                                    string name = g0.ContainsKey("name") ? (g0["name"] as string ?? "") : "";
                                    string plat = g0.ContainsKey("platform") ? (g0["platform"] as string ?? "PSN") : "PSN";
                                    string imgUrl = "";
                                    if (g0.ContainsKey("image"))
                                    {
                                        var imgObj = g0["image"] as Dictionary<string, object>;
                                        if (imgObj != null && imgObj.ContainsKey("url"))
                                            imgUrl = imgObj["url"] as string ?? "";
                                    }
                                    if (!string.IsNullOrEmpty(name))
                                    {
                                        byte[] artBytes = await GetCachedUrlImageBytesAsync(imgUrl, client).ConfigureAwait(false);
                                        Log("GraphQL TopGame=" + name + " plat=" + plat + " img=" + (artBytes != null ? artBytes.Length : 0));
                                        _cachedPsn = new SonyGameStatus
                                        {
                                            IsPlaying = true,
                                            Online = true,
                                            Platform = plat,
                                            GameName = name,
                                            ImageBytes = artBytes
                                        };
                                        return _cachedPsn;
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }

            return _cachedPsn;
        }

        private static int CheckPs5LanState()
        {
            // Returns: 2 = Awake (200 Ok), 1 = Standby (620), 0 = Off / No response
            try
            {
                using (var udp = new UdpClient())
                {
                    udp.EnableBroadcast = true;
                    udp.Client.ReceiveTimeout = 600;
                    byte[] req = Encoding.ASCII.GetBytes("SRCH * HTTP/1.1\r\ndevice-discovery-protocol-version:00030010\r\n");
                    udp.Send(req, req.Length, new IPEndPoint(IPAddress.Broadcast, 9302));

                    var remote = new IPEndPoint(IPAddress.Any, 0);
                    byte[] resp = udp.Receive(ref remote);
                    string text = Encoding.ASCII.GetString(resp);
                    int state = text.Contains("200 Ok") ? 2 : (text.Contains("620") ? 1 : 2);
                    if (state != _lastLanState)
                    {
                        _lastLanState = state;
                        Log("PS5 LAN discovery=" + state + " from " + remote.Address);
                    }
                    return state;
                }
            }
            catch
            {
                if (_lastLanState != 0)
                {
                    _lastLanState = 0;
                    Log("PS5 LAN discovery=0 (off/no reply)");
                }
                return 0;
            }
        }

        private static async Task<byte[]> GetCachedUrlImageBytesAsync(string url, HttpClient client)
        {
            if (string.IsNullOrEmpty(url)) return null;
            byte[] cached;
            if (ImageCache.TryGetValue(url, out cached)) return cached;

            try
            {
                var bytes = await client.GetByteArrayAsync(url).ConfigureAwait(false);
                if (bytes != null && bytes.Length > 0)
                {
                    ImageCache[url] = bytes;
                    return bytes;
                }
            }
            catch { }
            return null;
        }

        private static async Task RefreshPsnTokenAsync()
        {
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using (var client = new HttpClient(handler))
            {
                client.Timeout = TimeSpan.FromSeconds(10);
                var req = new HttpRequestMessage(HttpMethod.Get,
                    "https://ca.account.sony.com/api/authz/v3/oauth/authorize?access_type=offline&client_id=09515159-7237-4370-9b40-3806e67c0891&response_type=code&scope=psn:mobile.v2.core%20psn:clientapp&redirect_uri=com.scee.psxandroid.scecompcall://redirect");
                req.Headers.Add("Cookie", "npsso=" + _npsso);

                var authResp = await client.SendAsync(req).ConfigureAwait(false);
                var loc = authResp.Headers.Location != null ? authResp.Headers.Location.ToString() : "";
                Log("Authorize HTTP " + (int)authResp.StatusCode + " loc=" + loc);
                var m = Regex.Match(loc, "[?&]code=([^&]+)");
                if (!m.Success)
                {
                    string errBody = await authResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    Log("Authorize failed body=" + errBody);
                    _cachedPsn = new SonyGameStatus { GameName = "NPSSO inválido" };
                    return;
                }

                string code = Uri.UnescapeDataString(m.Groups[1].Value);
                var tokenReq = new HttpRequestMessage(HttpMethod.Post, "https://ca.account.sony.com/api/authz/v3/oauth/token");
                tokenReq.Headers.Add("Authorization", "Basic MDk1MTUxNTktNzIzNy00MzcwLTliNDAtMzgwNmU2N2MwODkxOnVjUGprYTV0bnRCMktxc1A=");
                tokenReq.Content = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("code", code),
                    new KeyValuePair<string, string>("redirect_uri", "com.scee.psxandroid.scecompcall://redirect"),
                    new KeyValuePair<string, string>("grant_type", "authorization_code"),
                    new KeyValuePair<string, string>("token_format", "jwt")
                });

                var tokenResp = await client.SendAsync(tokenReq).ConfigureAwait(false);
                string tokenJson = await tokenResp.Content.ReadAsStringAsync().ConfigureAwait(false);
                Log("Token HTTP " + (int)tokenResp.StatusCode + " hasAccess=" + tokenJson.Contains("access_token"));
                var parsed = Json.Deserialize<Dictionary<string, object>>(tokenJson);
                if (parsed != null && parsed.ContainsKey("access_token"))
                {
                    _psnAccessToken = parsed["access_token"] as string ?? "";
                    _psnTokenExpiry = DateTime.UtcNow.AddMinutes(45);
                }
            }
        }

        private static string RenderPngBase64(ButtonKind kind, PcGameStatus pc, SonyGameStatus sony)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                if (kind == ButtonKind.Split)
                {
                    DrawSplitHalf(g, 0, 71, pc.Source, pc.GameName,
                        pc.IsPlaying ? Color.FromArgb(74, 222, 128) : Color.FromArgb(120, 130, 148),
                        Color.FromArgb(20, 28, 36), pc.IsPlaying);

                    using (var sep = new Pen(Color.FromArgb(55, 65, 81), 2))
                    {
                        g.DrawLine(sep, 8, 72, 136, 72);
                    }

                    Color psAccent = sony.IsPlaying
                        ? Color.FromArgb(56, 189, 248)
                        : (sony.Online ? Color.FromArgb(96, 165, 250) : Color.FromArgb(120, 130, 148));

                    DrawSplitHalf(g, 73, 71, sony.Platform, sony.GameName,
                        psAccent, Color.FromArgb(16, 24, 42), sony.IsPlaying || sony.Online);
                }
                else if (kind == ButtonKind.PcOnly)
                {
                    Color accent = pc.IsPlaying ? Color.FromArgb(74, 222, 128) : Color.FromArgb(130, 140, 158);
                    DrawSingleCard(g, pc.Source, pc.GameName, pc.IsPlaying ? "JUGANDO" : "EN ESPERA", accent, pc.ImageBytes);
                }
                else
                {
                    Color accent = sony.IsPlaying
                        ? Color.FromArgb(56, 189, 248)
                        : (sony.Online ? Color.FromArgb(96, 165, 250) : Color.FromArgb(130, 140, 158));
                    string sub = sony.IsPlaying ? "JUGANDO" : (sony.Online ? "EN LÍNEA" : "PLAYSTATION");
                    DrawSingleCard(g, sony.Platform, sony.GameName, sub, accent, sony.ImageBytes);
                }

                bmp.Save(ms, ImageFormat.Png);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static void DrawSplitHalf(Graphics g, int y, int h, string label, string value, Color accent, Color bg, bool active)
        {
            using (var bgBrush = new SolidBrush(bg))
            using (var accBrush = new SolidBrush(accent))
            using (var textBrush = new SolidBrush(active ? Color.White : Color.FromArgb(155, 165, 180)))
            using (var lblFont = new Font("Segoe UI", 9.5f, FontStyle.Bold))
            using (var valFont = new Font("Segoe UI", 11.5f, FontStyle.Bold))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            {
                g.FillRectangle(bgBrush, 0, y, 144, h);
                g.FillRectangle(accBrush, 8, y + 6, 4, h - 12);
                g.DrawString(label, lblFont, accBrush, new RectangleF(14, y + 4, 122, 20), sf);
                g.DrawString(value, valFont, textBrush, new RectangleF(14, y + 24, 122, h - 28), sf);
            }
        }

        private static void DrawSingleCard(Graphics g, string topLabel, string gameName, string bottomStatus, Color accent, byte[] bgImageBytes)
        {
            if (bgImageBytes != null && bgImageBytes.Length > 0)
            {
                try
                {
                    using (var ms = new MemoryStream(bgImageBytes))
                    using (var img = Image.FromStream(ms))
                    {
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.DrawImage(img, 0, 0, 144, 144);
                    }
                    using (var overlay = new SolidBrush(Color.FromArgb(165, 10, 12, 18)))
                    {
                        g.FillRectangle(overlay, 0, 0, 144, 144);
                    }
                }
                catch { }
            }

            using (var barBrush = new SolidBrush(accent))
            using (var topFont = new Font("Segoe UI", 11.5f, FontStyle.Bold))
            using (var mainFont = new Font("Segoe UI", gameName.Length > 18 ? 12.5f : 15f, FontStyle.Bold))
            using (var botFont = new Font("Segoe UI", 10f, FontStyle.Regular))
            using (var whiteBrush = new SolidBrush(Color.White))
            using (var dimBrush = new SolidBrush(Color.FromArgb(180, 190, 205)))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
            {
                g.FillRectangle(barBrush, 16, 10, 112, 4);
                g.DrawString(topLabel, topFont, barBrush, new RectangleF(6, 18, 132, 24), sf);
                g.DrawString(gameName, mainFont, whiteBrush, new RectangleF(8, 46, 128, 60), sf);
                g.DrawString(bottomStatus, botFont, dimBrush, new RectangleF(6, 110, 132, 24), sf);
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
