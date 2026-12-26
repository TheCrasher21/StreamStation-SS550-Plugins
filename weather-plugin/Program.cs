using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace WeatherPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public string City = "Santiago";
        public double Lat = -33.4489;
        public double Lon = -70.6693;
        public string LastCityLookedUp = "";
        public string LastSig = "";
    }

    internal struct WeatherData
    {
        public bool Valid;
        public int Temp;
        public int Min;
        public int Max;
        public int Code;
    }

    internal static class Program
    {
        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        private static ClientWebSocket _ws;
        private static volatile bool _forcePoll;

        public static void Main(string[] args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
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

                if (evt == "willAppear" || evt == "didReceiveSettings")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    ApplySettings(state, msg);
                    state.LastSig = "";
                    _forcePoll = true;
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "keyDown")
                {
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.LastSig = "";
                    _forcePoll = true;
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
                if (settings != null && settings.ContainsKey("city"))
                {
                    string c = (settings["city"] as string ?? "").Trim();
                    if (!string.IsNullOrEmpty(c)) state.City = c;
                }
            }
            catch { }
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            DateTime lastPoll = DateTime.MinValue;
            var cache = new ConcurrentDictionary<string, WeatherData>();

            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty && (_forcePoll || (DateTime.UtcNow - lastPoll).TotalMinutes >= 15))
                {
                    _forcePoll = false;
                    lastPoll = DateTime.UtcNow;

                    foreach (var kv in Contexts)
                    {
                        var ctx = kv.Value;
                        if (!string.Equals(ctx.City, ctx.LastCityLookedUp, StringComparison.OrdinalIgnoreCase))
                        {
                            await GeocodeCityAsync(ctx).ConfigureAwait(false);
                        }
                        var w = await FetchWeatherAsync(ctx.Lat, ctx.Lon).ConfigureAwait(false);
                        if (w.Valid) cache[ctx.City] = w;
                        else if (cache.ContainsKey(ctx.City)) w = cache[ctx.City];

                        await RenderAndSendAsync(ctx, w).ConfigureAwait(false);
                    }
                }
                await Task.Delay(1000, ct).ConfigureAwait(false);
            }
        }

        private static async Task GeocodeCityAsync(ContextState ctx)
        {
            ctx.LastCityLookedUp = ctx.City;
            try
            {
                string url = "https://geocoding-api.open-meteo.com/v1/search?name=" + Uri.EscapeDataString(ctx.City) + "&count=1&language=es";
                string body = await Http.GetStringAsync(url).ConfigureAwait(false);
                var data = Json.Deserialize<Dictionary<string, object>>(body);
                var results = data != null && data.ContainsKey("results") ? data["results"] as ArrayList : null;
                if (results != null && results.Count > 0)
                {
                    var r0 = results[0] as Dictionary<string, object>;
                    if (r0 != null)
                    {
                        ctx.Lat = Convert.ToDouble(r0["latitude"], CultureInfo.InvariantCulture);
                        ctx.Lon = Convert.ToDouble(r0["longitude"], CultureInfo.InvariantCulture);
                    }
                }
            }
            catch { }
        }

        private static async Task<WeatherData> FetchWeatherAsync(double lat, double lon)
        {
            var w = new WeatherData();
            try
            {
                string url = string.Format(CultureInfo.InvariantCulture,
                    "https://api.open-meteo.com/v1/forecast?latitude={0:0.####}&longitude={1:0.####}&current=temperature_2m,weather_code&daily=temperature_2m_max,temperature_2m_min&timezone=auto&forecast_days=1",
                    lat, lon);
                string body = await Http.GetStringAsync(url).ConfigureAwait(false);
                var data = Json.Deserialize<Dictionary<string, object>>(body);
                var cur = data != null && data.ContainsKey("current") ? data["current"] as Dictionary<string, object> : null;
                var daily = data != null && data.ContainsKey("daily") ? data["daily"] as Dictionary<string, object> : null;
                if (cur != null)
                {
                    w.Temp = (int)Math.Round(Convert.ToDouble(cur["temperature_2m"], CultureInfo.InvariantCulture));
                    w.Code = Convert.ToInt32(cur["weather_code"], CultureInfo.InvariantCulture);
                    if (daily != null)
                    {
                        var maxs = daily["temperature_2m_max"] as ArrayList;
                        var mins = daily["temperature_2m_min"] as ArrayList;
                        if (maxs != null && maxs.Count > 0) w.Max = (int)Math.Round(Convert.ToDouble(maxs[0], CultureInfo.InvariantCulture));
                        if (mins != null && mins.Count > 0) w.Min = (int)Math.Round(Convert.ToDouble(mins[0], CultureInfo.InvariantCulture));
                    }
                    w.Valid = true;
                }
            }
            catch { }
            return w;
        }

        private static async Task RenderAndSendAsync(ContextState ctx, WeatherData w)
        {
            string sig = string.Format("{0}|{1}|{2}|{3}|{4}", ctx.City, w.Valid, w.Temp, w.Min, w.Max);
            if (sig == ctx.LastSig) return;
            ctx.LastSig = sig;

            string b64 = RenderPngBase64(ctx.City, w);
            await SendJsonAsync(new Dictionary<string, object>
            {
                { "event", "setImage" },
                { "context", ctx.ContextId },
                { "payload", new Dictionary<string, object> { { "image", "data:image/png;base64," + b64 }, { "target", 0 } } }
            }).ConfigureAwait(false);
        }

        private static string GetIcon(int code)
        {
            if (code == 0) return "☀";
            if (code <= 2) return "⛅";
            if (code == 3 || code == 45 || code == 48) return "☁";
            if (code >= 95) return "⛈";
            if (code >= 71 && code <= 77) return "❄";
            return "🌧";
        }

        private static string RenderPngBase64(string city, WeatherData w)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(16, 18, 24));

                Color accent = Color.FromArgb(56, 189, 248);
                string icon = w.Valid ? GetIcon(w.Code) : "☁";
                string temp = w.Valid ? (w.Temp + "°C") : "--°C";
                string range = w.Valid ? string.Format("{0}° / {1}°", w.Min, w.Max) : "Cargando...";

                using (var accBrush = new SolidBrush(accent))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(185, 195, 210)))
                using (var cityFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var iconFont = new Font("Segoe UI Emoji", 20f, FontStyle.Regular))
                using (var tempFont = new Font("Segoe UI", 22f, FontStyle.Bold))
                using (var subFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center, Trimming = StringTrimming.EllipsisCharacter })
                {
                    g.FillRectangle(accBrush, 16, 10, 112, 4);
                    g.DrawString(city.ToUpperInvariant(), cityFont, accBrush, new RectangleF(6, 16, 132, 22), sf);
                    g.DrawString(icon, iconFont, whiteBrush, new RectangleF(10, 42, 44, 48), sf);
                    g.DrawString(temp, tempFont, whiteBrush, new RectangleF(48, 42, 88, 48), sf);
                    g.DrawString(range, subFont, dimBrush, new RectangleF(6, 104, 132, 24), sf);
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
