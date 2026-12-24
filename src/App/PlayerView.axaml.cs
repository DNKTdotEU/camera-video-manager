using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CameraVideoManager.Core;

namespace CameraVideoManager.App;

public sealed partial class PlayerView : UserControl
{
    private const string Empty = "Tady si přehraješ záznam.\nVyber ho vlevo ze seznamu.";

    private Ffmpeg? _ffmpeg;
    private Recording? _recording;
    private EncodeOptions _options = EncodeOptions.YouTube;
    private WriteableBitmap? _bitmap;
    private CancellationTokenSource? _session;
    private TimeSpan _position;
    private bool _playing, _dragging, _showing, _running, _again, _sessionPlays;

    public PlayerView()
    {
        InitializeComponent();
        Message.Text = Empty;
        IsEnabled = false;
        Seek.ValueChanged += (_, e) => { if (!_showing) GoTo(TimeSpan.FromSeconds(e.NewValue)); };
        // The slider handles these events itself, so they have to be watched on the way down.
        Seek.AddHandler(PointerPressedEvent, (_, _) => _dragging = true, RoutingStrategies.Tunnel);
        Seek.AddHandler(PointerReleasedEvent, (_, _) => EndDrag(), RoutingStrategies.Tunnel | RoutingStrategies.Bubble, true);
        Seek.AddHandler(PointerCaptureLostEvent, (_, _) => EndDrag(), RoutingStrategies.Bubble | RoutingStrategies.Direct, true);
        Back.Click += (_, _) => GoTo(_position - TimeSpan.FromSeconds(10));
        Forward.Click += (_, _) => GoTo(_position + TimeSpan.FromSeconds(10));
        PlayPause.Click += (_, _) =>
        {
            if (!_playing && _position >= End) _position = TimeSpan.Zero;
            SetPlaying(!_playing);
            Restart();
        };
    }

    public void Use(Ffmpeg ffmpeg) => _ffmpeg = ffmpeg;

    public void Open(Recording? recording)
    {
        if (recording?.Path == _recording?.Path) return;
        _recording = recording;
        SetPlaying(false);
        _position = TimeSpan.Zero;
        _session?.Cancel();
        Picture.Source = _bitmap = null;
        IsEnabled = recording is not null;
        Message.Text = recording is null ? Empty : "Načítám…";
        Message.IsVisible = true;
        _showing = true;
        Seek.Maximum = Math.Max(1, recording?.Title.Duration.TotalSeconds ?? 1);
        Seek.Value = 0;
        _showing = false;
        // The very start of a tape is often black.
        if (recording is not null) GoTo(TimeSpan.FromSeconds(Math.Min(10, recording.Title.Duration.TotalSeconds / 4)));
        else ShowTime();
    }

    /// <summary>Lets go of the file.</summary>
    public async Task CloseAsync()
    {
        Open(null);
        for (int i = 0; _running && i < 100; i++) await Task.Delay(30);
    }

    public void SetOptions(EncodeOptions options)
    {
        bool visible = options with { Crf = 0, Codec = 0 } != _options with { Crf = 0, Codec = 0 };
        _options = options;
        ShowTime();
        if (visible) Restart();
    }

    public void Pause()
    {
        if (!_playing) return;
        SetPlaying(false);
        Restart();
    }

    private TimeSpan End => (_recording?.Title.Duration ?? TimeSpan.Zero) - TimeSpan.FromSeconds(0.3);

    private void GoTo(TimeSpan time)
    {
        _position = time < TimeSpan.Zero ? TimeSpan.Zero : time > End ? (End > TimeSpan.Zero ? End : TimeSpan.Zero) : time;
        ShowTime();
        Restart();
    }

    private void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (_playing) Restart();
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        PlayIcon.Data = (Geometry)Application.Current!.FindResource(playing ? "PauseIcon" : "PlayIcon")!;
    }

    /// <summary>Applies the newest position and options. Quick changes in a row are merged into one.</summary>
    private async void Restart()
    {
        if (_ffmpeg is null || _recording is null) return;
        _again = true;
        if (_sessionPlays) _session?.Cancel(); // A still picture may finish, so that something shows during a drag.
        if (_running) return;
        _running = true;
        while (_again && _recording is { } recording)
        {
            _again = false;
            _sessionPlays = _playing && !_dragging;
            using var session = _session = new CancellationTokenSource();
            try
            {
                if (await Playback.RunAsync(_ffmpeg, recording, _options, _position, _sessionPlays,
                        (data, w, h, at) => Dispatcher.UIThread.InvokeAsync(() => Show(data, w, h, at, session)).GetTask(), session.Token)
                    && !_again)
                    SetPlaying(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                if (!session.IsCancellationRequested) { SetPlaying(false); Message.Text = "Tohle místo se nepodařilo přehrát."; Message.IsVisible = true; }
            }
            _session = null;
        }
        _running = false;
    }

    private void Show(byte[] data, int width, int height, TimeSpan at, CancellationTokenSource session)
    {
        if (session.IsCancellationRequested) return;
        if (_bitmap is null || _bitmap.PixelSize != new PixelSize(width, height))
            Picture.Source = _bitmap = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using (var target = _bitmap.Lock())
            for (int y = 0; y < height; y++)
                Marshal.Copy(data, y * width * 4, target.Address + y * target.RowBytes, width * 4);
        Picture.InvalidateVisual();
        Message.IsVisible = false;
        if (!_sessionPlays || _dragging) return;
        _position = at;
        ShowTime();
    }

    private void ShowTime()
    {
        if (_recording is not { } r) { Time.Text = Info.Text = ""; return; }
        if (!_dragging)
        {
            _showing = true;
            Seek.Value = _position.TotalSeconds;
            _showing = false;
        }
        Time.Text = $"{_position:h\\:mm\\:ss} / {r.Title.Duration:h\\:mm\\:ss}";
        var (w, h) = FilterBuilder.DisplaySize(r.Title, _options);
        Info.Text = $"Výsledek {w}×{h}, {FilterBuilder.OutputRate(r.Title, _options):0.##} sn./s";
    }
}
