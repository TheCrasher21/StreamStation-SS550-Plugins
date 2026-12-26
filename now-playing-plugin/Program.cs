using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace NowPlayingPlugin
{
    internal class ContextState
    {
        public string ContextId;
        public int ScrollOffset;
        public string LastTrackKey = "";
        public string LastRenderSig = "";
    }

    internal class MediaInfo
    {
        public bool HasSession;
        public bool IsPlaying;
        public string Title = "";
        public string Artist = "";
        public byte[] ArtBytes;
    }

    internal static class Program
    {
        private static readonly ConcurrentDictionary<string, ContextState> Contexts =
            new ConcurrentDictionary<string, ContextState>();

        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
        private static readonly SemaphoreSlim SendLock = new SemaphoreSlim(1, 1);
        private static ClientWebSocket _ws;
        private static GlobalSystemMediaTransportControlsSessionManager _sessionManager;
        private static string _cachedArtKey = "";
        private static byte[] _cachedArtBytes;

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
                    state.LastRenderSig = "";
                }
                else if (evt == "willDisappear")
                {
                    ContextState removed;
                    Contexts.TryRemove(context, out removed);
                }
                else if (evt == "keyDown")
                {
                    await TogglePlayPauseAsync().ConfigureAwait(false);
                    var state = Contexts.GetOrAdd(context, id => new ContextState { ContextId = id });
                    state.LastRenderSig = "";
                }
            }
            catch
            {
            }
        }

        private static Task<T> AwaitOp<T>(IAsyncOperation<T> op)
        {
            var tcs = new TaskCompletionSource<T>();
            op.Completed = (info, status) =>
            {
                if (status == AsyncStatus.Completed)
                    tcs.TrySetResult(info.GetResults());
                else if (status == AsyncStatus.Canceled)
                    tcs.TrySetCanceled();
                else
                    tcs.TrySetException(info.ErrorCode ?? new Exception("WinRT async error"));
            };
            return tcs.Task;
        }

        private static async Task<GlobalSystemMediaTransportControlsSessionManager> GetManagerAsync()
        {
            if (_sessionManager == null)
            {
                _sessionManager = await AwaitOp(GlobalSystemMediaTransportControlsSessionManager.RequestAsync()).ConfigureAwait(false);
            }
            return _sessionManager;
        }

        private static GlobalSystemMediaTransportControlsSession PickActiveSession(GlobalSystemMediaTransportControlsSessionManager mgr)
        {
            if (mgr == null) return null;
            var current = mgr.GetCurrentSession();
            if (current != null)
            {
                var info = current.GetPlaybackInfo();
                if (info != null && info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    return current;
            }

            var sessions = mgr.GetSessions();
            if (sessions != null)
            {
                foreach (var s in sessions)
                {
                    var info = s.GetPlaybackInfo();
                    if (info != null && info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                        return s;
                }
            }

            return current;
        }

        private static async Task TogglePlayPauseAsync()
        {
            try
            {
                var mgr = await GetManagerAsync().ConfigureAwait(false);
                var session = PickActiveSession(mgr);
                if (session != null)
                {
                    await AwaitOp(session.TryTogglePlayPauseAsync()).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        private static async Task<MediaInfo> ReadMediaAsync()
        {
            var res = new MediaInfo();
            try
            {
                var mgr = await GetManagerAsync().ConfigureAwait(false);
                var session = PickActiveSession(mgr);
                if (session == null) return res;

                res.HasSession = true;
                var playback = session.GetPlaybackInfo();
                res.IsPlaying = playback != null &&
                                playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                var props = await AwaitOp(session.TryGetMediaPropertiesAsync()).ConfigureAwait(false);
                if (props != null)
                {
                    res.Title = (props.Title ?? "").Trim();
                    res.Artist = (props.Artist ?? "").Trim();

                    string artKey = res.Title + "|" + res.Artist;
                    if (artKey == _cachedArtKey)
                    {
                        res.ArtBytes = _cachedArtBytes;
                    }
                    else if (props.Thumbnail != null)
                    {
                        try
                        {
                            using (IRandomAccessStreamWithContentType stream = await AwaitOp(props.Thumbnail.OpenReadAsync()).ConfigureAwait(false))
                            {
                                uint size = (uint)stream.Size;
                                if (size > 0 && size < 10 * 1024 * 1024)
                                {
                                    using (var reader = new DataReader(stream.GetInputStreamAt(0)))
                                    {
                                        await AwaitOp(reader.LoadAsync(size)).ConfigureAwait(false);
                                        byte[] buf = new byte[size];
                                        reader.ReadBytes(buf);
                                        _cachedArtBytes = buf;
                                        _cachedArtKey = artKey;
                                        res.ArtBytes = _cachedArtBytes;
                                    }
                                }
                            }
                        }
                        catch
                        {
                            _cachedArtBytes = null;
                            _cachedArtKey = artKey;
                        }
                    }
                    else
                    {
                        _cachedArtBytes = null;
                        _cachedArtKey = artKey;
                    }
                }
            }
            catch
            {
                _sessionManager = null;
            }
            return res;
        }

        private static async Task UpdateLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                if (!Contexts.IsEmpty)
                {
                    var media = await ReadMediaAsync().ConfigureAwait(false);
                    foreach (var kv in Contexts)
                    {
                        await UpdateContextAsync(kv.Value, media).ConfigureAwait(false);
                    }
                }

                await Task.Delay(750, ct).ConfigureAwait(false);
            }
        }

        private static async Task UpdateContextAsync(ContextState ctx, MediaInfo media)
        {
            string trackKey = media.Title + "|" + media.Artist;
            if (trackKey != ctx.LastTrackKey)
            {
                ctx.LastTrackKey = trackKey;
                ctx.ScrollOffset = 0;
            }
            else if (media.IsPlaying && media.Title.Length > 13)
            {
                ctx.ScrollOffset = (ctx.ScrollOffset + 2) % (media.Title.Length + 4);
            }

            string visibleTitle = GetVisibleSlice(media.Title, ctx.ScrollOffset, 13);
            string sig = string.Format("{0}|{1}|{2}|{3}|{4}",
                media.HasSession, media.IsPlaying, visibleTitle, media.Artist,
                media.ArtBytes != null ? media.ArtBytes.Length : 0);

            if (sig == ctx.LastRenderSig) return;
            ctx.LastRenderSig = sig;

            string b64 = RenderButtonPngBase64(media, visibleTitle);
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

        private static string GetVisibleSlice(string text, int offset, int maxLen)
        {
            if (string.IsNullOrEmpty(text)) return "";
            if (text.Length <= maxLen) return text;
            string padded = text + "   •   " + text;
            int idx = offset % (text.Length + 7);
            return padded.Substring(idx, Math.Min(maxLen, padded.Length - idx));
        }

        private static string RenderButtonPngBase64(MediaInfo media, string visibleTitle)
        {
            using (var bmp = new Bitmap(144, 144, PixelFormat.Format32bppArgb))
            using (var g = Graphics.FromImage(bmp))
            using (var ms = new MemoryStream())
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.FromArgb(18, 20, 26));

                // Draw album art background if available
                if (media.ArtBytes != null && media.ArtBytes.Length > 0)
                {
                    try
                    {
                        using (var artMs = new MemoryStream(media.ArtBytes))
                        using (var artImg = Image.FromStream(artMs))
                        {
                            g.DrawImage(artImg, 0, 0, 144, 144);
                        }
                        using (var overlay = new LinearGradientBrush(
                            new Rectangle(0, 0, 144, 144),
                            Color.FromArgb(135, 10, 12, 16),
                            Color.FromArgb(225, 10, 12, 16),
                            LinearGradientMode.Vertical))
                        {
                            g.FillRectangle(overlay, 0, 0, 144, 144);
                        }
                    }
                    catch
                    {
                    }
                }

                Color accent = !media.HasSession
                    ? Color.FromArgb(130, 140, 158)
                    : (media.IsPlaying ? Color.FromArgb(74, 222, 128) : Color.FromArgb(250, 204, 21));

                string badge = !media.HasSession ? "♪ SIN AUDIO" : (media.IsPlaying ? "▶ PLAY" : "❚❚ PAUSA");
                string titleText = string.IsNullOrEmpty(visibleTitle) ? "Nada reproduciendo" : visibleTitle;
                string artistText = media.Artist;
                if (artistText.Length > 16) artistText = artistText.Substring(0, 15) + "…";

                using (var barBrush = new SolidBrush(accent))
                using (var badgeFont = new Font("Segoe UI", 10.5f, FontStyle.Bold))
                using (var titleFont = new Font("Segoe UI", 13.5f, FontStyle.Bold))
                using (var artistFont = new Font("Segoe UI", 10f, FontStyle.Regular))
                using (var whiteBrush = new SolidBrush(Color.White))
                using (var dimBrush = new SolidBrush(Color.FromArgb(210, 220, 232)))
                using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
                {
                    g.FillRectangle(barBrush, 16, 10, 112, 4);
                    g.DrawString(badge, badgeFont, barBrush, new RectangleF(4, 18, 136, 24), sf);
                    g.DrawString(titleText, titleFont, whiteBrush, new RectangleF(6, 54, 132, 44), sf);
                    if (!string.IsNullOrEmpty(artistText))
                    {
                        g.DrawString(artistText, artistFont, dimBrush, new RectangleF(6, 102, 132, 28), sf);
                    }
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
