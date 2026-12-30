using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Windows.Graphics.Imaging;
using Windows.Media;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace YajarvisHub;

/// <summary>
/// Native Windows SMTC integration (ported 1:1 from Python `app/win_smtc.py`, commit 23285ea):
///   - Publishes title, artist, album, WebP/JPEG/base64-to-PNG cover art (<= 512px), timeline & seek
///   - Routes Play, Pause, Stop, Next, Previous, and Seek back to the YaJarvis speaker
/// </summary>
public sealed class WindowsSmtcService : IDisposable
{
    private const int MaxCoverBytes = 4 * 1024 * 1024;
    private const uint MaxThumbDim = 512;

    private readonly BridgeEngine _engine;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(4) };

    private MediaPlayer? _player;
    private SystemMediaTransportControls? _smtc;
    private string _lastArtHash = "";
    private string _lastTitle = "";
    private string _lastArtist = "";
    private string _lastAlbum = "";
    private MediaPlaybackStatus _lastStatus = MediaPlaybackStatus.Closed;

    public WindowsSmtcService(BridgeEngine engine)
    {
        _engine = engine;
    }

    public void Start()
    {
        try
        {
            _player = new MediaPlayer();
            _player.CommandManager.IsEnabled = false;
            _smtc = _player.SystemMediaTransportControls;
            _smtc.IsEnabled = true;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsStopEnabled = true;
            _smtc.IsNextEnabled = true;
            _smtc.IsPreviousEnabled = true;
            _smtc.ButtonPressed += OnButtonPressed;
            _smtc.PlaybackPositionChangeRequested += OnSeekRequested;
            _engine.Log("info", "Windows SMTC (медиашторка и перемотка) активен");
            Task.Run(() => PollLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            _engine.Log("warn", $"Windows SMTC недоступен: {ex.Message}");
        }
    }

    public void Notify()
    {
        try { _wake.Release(); } catch (SemaphoreFullException) { }
    }

    private async void OnButtonPressed(SystemMediaTransportControls sender, SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        try
        {
            switch (args.Button)
            {
                case SystemMediaTransportControlsButton.Play:
                    await _engine.SpeakerApi.MusicActionAsync(new JsonObject { ["action"] = "resume" });
                    break;
                case SystemMediaTransportControlsButton.Pause:
                    await _engine.SpeakerApi.MusicActionAsync(new JsonObject { ["action"] = "pause" });
                    break;
                case SystemMediaTransportControlsButton.Stop:
                    await _engine.SpeakerApi.MusicActionAsync(new JsonObject { ["action"] = "stop" });
                    break;
                case SystemMediaTransportControlsButton.Next:
                    await _engine.SpeakerApi.MusicActionAsync(new JsonObject { ["action"] = "next" });
                    break;
                case SystemMediaTransportControlsButton.Previous:
                    await _engine.SpeakerApi.MusicActionAsync(new JsonObject { ["action"] = "prev" });
                    break;
            }
            Notify();
        }
        catch { }
    }

    private async void OnSeekRequested(SystemMediaTransportControls sender, PlaybackPositionChangeRequestedEventArgs args)
    {
        try
        {
            int sec = Math.Max(0, (int)Math.Round(args.RequestedPlaybackPosition.TotalSeconds));
            await _engine.SpeakerApi.MusicActionAsync(new JsonObject { ["action"] = "seek", ["sec"] = sec });
            Notify();
        }
        catch { }
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var snap = _engine.Snapshot();
                bool fallbackPlaying = snap["music_playing"]?.GetValue<bool>() == true;
                var resp = await _engine.SpeakerApi.GetMusicAsync();
                var data = resp["ok"]?.GetValue<bool>() == true ? resp["data"] as JsonObject : null;
                await UpdateSmtcAsync(data, fallbackPlaying);
            }
            catch { }

            try { await _wake.WaitAsync(TimeSpan.FromSeconds(2), ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private static string FirstStr(params JsonNode?[] nodes)
    {
        foreach (var n in nodes)
        {
            var s = n?.ToString().Trim();
            if (!string.IsNullOrEmpty(s)) return s;
        }
        return "";
    }

    private async Task UpdateSmtcAsync(JsonObject? data, bool fallbackPlaying)
    {
        if (_smtc is null) return;
        var track = data?["track"] as JsonObject;
        bool loading = data?["loading"]?.GetValue<bool>() == true;
        bool paused = data?["paused"]?.GetValue<bool>() == true;
        bool playing = (data?["playing"]?.GetValue<bool>() == true && !paused && !loading) || (fallbackPlaying && !paused);

        string title = FirstStr(track?["Title"], track?["title"], data?["title"]);
        string artist = FirstStr(track?["Author"], track?["author"], data?["source_name"]);
        string album = FirstStr(data?["album"], track?["Album"], track?["album"], data?["source_name"]);
        string art = FirstStr(data?["cover"], track?["Art"], track?["Thumb"], track?["art"], track?["thumb"], track?["cover"]);
        double pos = Math.Max(0, JsonUtil.AsDouble(data?["pos"], 0));
        double dur = Math.Max(0, JsonUtil.AsDouble(data?["dur"], JsonUtil.AsDouble(track?["Duration"], JsonUtil.AsDouble(track?["duration"], 0))));
        if (dur > 0) pos = Math.Min(pos, dur);

        bool active = !string.IsNullOrEmpty(title) || playing || paused;
        if (!active)
        {
            if (_lastStatus != MediaPlaybackStatus.Closed)
            {
                _smtc.PlaybackStatus = MediaPlaybackStatus.Closed;
                _lastStatus = MediaPlaybackStatus.Closed;
            }
            return;
        }

        if (string.IsNullOrEmpty(title)) title = FirstStr(data?["source_name"], "YaJarvis");
        if (string.IsNullOrEmpty(artist)) artist = playing ? "Воспроизведение музыки" : "На паузе";

        var status = playing ? MediaPlaybackStatus.Playing : paused ? MediaPlaybackStatus.Paused : MediaPlaybackStatus.Stopped;
        if (status != _lastStatus)
        {
            _smtc.PlaybackStatus = status;
            _lastStatus = status;
        }

        if (title != _lastTitle || artist != _lastArtist || album != _lastAlbum || art != _lastArtHash)
        {
            var upd = _smtc.DisplayUpdater;
            upd.Type = MediaPlaybackType.Music;
            upd.MusicProperties.Title = title;
            upd.MusicProperties.Artist = artist;
            upd.MusicProperties.AlbumTitle = album;

            if (art != _lastArtHash)
            {
                _lastArtHash = art;
                var pngBytes = await FetchAndNormalizeToPngAsync(art);
                if (pngBytes is { Length: > 0 })
                {
                    var ras = new InMemoryRandomAccessStream();
                    await ras.WriteAsync(pngBytes.AsBuffer());
                    ras.Seek(0);
                    upd.Thumbnail = RandomAccessStreamReference.CreateFromStream(ras);
                }
            }
            upd.Update();
            _lastTitle = title;
            _lastArtist = artist;
            _lastAlbum = album;
        }

        if (dur > 0)
        {
            _smtc.UpdateTimelineProperties(new SystemMediaTransportControlsTimelineProperties
            {
                StartTime = TimeSpan.Zero,
                EndTime = TimeSpan.FromSeconds(dur),
                MinSeekTime = TimeSpan.Zero,
                MaxSeekTime = TimeSpan.FromSeconds(dur),
                Position = TimeSpan.FromSeconds(pos),
            });
        }
    }

    private async Task<byte[]?> FetchAndNormalizeToPngAsync(string art)
    {
        byte[]? raw = null;
        if (string.IsNullOrEmpty(art))
        {
            using var s = typeof(WindowsSmtcService).Assembly.GetManifestResourceStream("YajarvisHub.Assets.icon.png");
            if (s is not null)
            {
                using var ms = new MemoryStream();
                await s.CopyToAsync(ms);
                raw = ms.ToArray();
            }
        }
        else if (art.StartsWith("data:image/") && art.Contains(";base64,"))
        {
            var b64 = art[(art.IndexOf(";base64,", StringComparison.Ordinal) + 8)..];
            try { raw = Convert.FromBase64String(b64); } catch { return null; }
        }
        else if (art.StartsWith("http://") || art.StartsWith("https://"))
        {
            try
            {
                var bytes = await _http.GetByteArrayAsync(art);
                if (bytes.Length <= MaxCoverBytes) raw = bytes;
            }
            catch { return null; }
        }
        if (raw is null || raw.Length == 0 || raw.Length > MaxCoverBytes) return null;

        // Decode WebP / JPEG / GIF / PNG natively via WinRT WIC and encode as PNG <= 512px
        try
        {
            using var inStream = new InMemoryRandomAccessStream();
            await inStream.WriteAsync(raw.AsBuffer());
            inStream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(inStream);
            uint w = decoder.PixelWidth, h = decoder.PixelHeight;
            double scale = Math.Min(1.0, (double)MaxThumbDim / Math.Max(1u, Math.Max(w, h)));
            var transform = new BitmapTransform
            {
                ScaledWidth = (uint)Math.Max(1, Math.Round(w * scale)),
                ScaledHeight = (uint)Math.Max(1, Math.Round(h * scale)),
                InterpolationMode = BitmapInterpolationMode.Fant
            };
            var px = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
            using var outStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform.ScaledWidth, transform.ScaledHeight, 96, 96, px.DetachPixelData());
            await encoder.FlushAsync();
            outStream.Seek(0);
            var result = new byte[outStream.Size];
            await outStream.ReadAsync(result.AsBuffer(), (uint)result.Length, InputStreamOptions.None);
            return result;
        }
        catch { return raw; }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _player?.Dispose(); } catch { }
        _http.Dispose();
        _cts.Dispose();
    }
}
