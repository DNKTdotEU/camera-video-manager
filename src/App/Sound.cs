using System.Diagnostics;
using SDL;
using static SDL.SDL3;

namespace CameraVideoManager.App;

/// <summary>Plays raw 16-bit stereo sound. Stays silent when the computer has no sound output.</summary>
internal sealed unsafe class Sound : IDisposable
{
    private const int BytesPerSecond = Core.FfmpegArguments.SoundRate * 4;
    private static readonly bool Ready = SDL_InitSubSystem(SDL_InitFlags.SDL_INIT_AUDIO);

    private readonly object _lock = new();
    private SDL_AudioStream* _stream;
    private long _written;

    public Sound()
    {
        if (!Ready) return;
        var spec = new SDL_AudioSpec { format = SDL_AudioFormat.SDL_AUDIO_S16LE, channels = 2, freq = Core.FfmpegArguments.SoundRate };
        _stream = SDL_OpenAudioDeviceStream(SDL_AUDIO_DEVICE_DEFAULT_PLAYBACK, &spec, null, IntPtr.Zero);
    }

    public bool Works => _stream != null;

    public TimeSpan Buffered { get { lock (_lock) return Time(Queued); } }
    public TimeSpan Position { get { lock (_lock) return Time(_written - Queued); } }

    public void Start() { lock (_lock) if (_stream != null) SDL_ResumeAudioStreamDevice(_stream); }

    public void Write(ReadOnlySpan<byte> data)
    {
        lock (_lock)
        {
            if (_stream == null) return;
            fixed (byte* p = data) SDL_PutAudioStreamData(_stream, (IntPtr)p, data.Length);
            _written += data.Length;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_stream != null) SDL_DestroyAudioStream(_stream);
            _stream = null;
        }
    }

    private long Queued => _stream == null ? 0 : Math.Max(0, SDL_GetAudioStreamQueued(_stream));
    private static TimeSpan Time(long bytes) => TimeSpan.FromSeconds((double)bytes / BytesPerSecond);
}
