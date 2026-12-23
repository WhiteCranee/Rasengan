using System.Runtime.InteropServices;
using Rasengan.Core.Abstractions;
using NAudio.Wave;

namespace Rasengan.Windows.Audio;

/// <summary>
/// Low-latency Windows audio engine for 16kHz PCM16 microphone streaming (Voxtral Realtime STT)
/// and instant-flush 24kHz PCM16 playback (Voxtral Realtime TTS) with RMS level metering.
/// </summary>
public sealed class WasapiAudioEngine : IAudioEngine
{
    private readonly object _micLock = new();
    private readonly object _playLock = new();

    private WaveInEvent? _waveIn;
    private WaveOutEvent? _waveOut;
    private BufferedWaveProvider? _playbackBuffer;
    private volatile bool _isCapturing;
    private bool _disposed;

    public event Action<ReadOnlyMemory<byte>, float>? MicrophoneAudioReady;
    public event Action<float>? PlaybackLevelChanged;

    public bool IsCapturing => _isCapturing;
    public bool IsPlayingAudio => (_playbackBuffer?.BufferedBytes ?? 0) > 1920; // >40ms buffered

    public WasapiAudioEngine()
    {
        InitializePlaybackLocked();
    }

    public void StartMicrophone()
    {
        lock (_micLock)
        {
            if (_disposed || _isCapturing)
            {
                return;
            }

            if (WaveInEvent.DeviceCount <= 0)
            {
                throw new InvalidOperationException("No Windows microphone input device detected.");
            }

            var waveIn = new WaveInEvent
            {
                WaveFormat = new WaveFormat(16000, 16, 1),
                BufferMilliseconds = 20,
                NumberOfBuffers = 4
            };
            waveIn.DataAvailable += OnMicDataAvailable;
            waveIn.RecordingStopped += OnMicRecordingStopped;
            waveIn.StartRecording();

            _waveIn = waveIn;
            _isCapturing = true;
        }
    }

    public void StopMicrophone()
    {
        lock (_micLock)
        {
            _isCapturing = false;
            if (_waveIn is null)
            {
                return;
            }

            try
            {
                _waveIn.DataAvailable -= OnMicDataAvailable;
                _waveIn.RecordingStopped -= OnMicRecordingStopped;
                _waveIn.StopRecording();
                _waveIn.Dispose();
            }
            catch
            {
            }

            _waveIn = null;
        }
    }

    public void EnqueuePlaybackPcm24k(ReadOnlySpan<byte> pcm24kMono16)
    {
        int alignedLen = pcm24kMono16.Length & ~1;
        if (alignedLen <= 0 || _disposed)
        {
            return;
        }

        ReadOnlySpan<byte> aligned = pcm24kMono16[..alignedLen];
        float rms = ComputePcm16Rms(aligned);

        lock (_playLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_playbackBuffer is null || _waveOut is null)
            {
                InitializePlaybackLocked();
            }

            if (_playbackBuffer is null || _waveOut is null)
            {
                return;
            }

            byte[] copy = aligned.ToArray();
            _playbackBuffer.AddSamples(copy, 0, copy.Length);

            if (_waveOut.PlaybackState != PlaybackState.Playing)
            {
                try
                {
                    _waveOut.Play();
                }
                catch
                {
                    // Audio output device may have changed (e.g. headphones plugged/unplugged); recover cleanly
                    try { _waveOut.Dispose(); } catch { }
                    _waveOut = null;
                    _playbackBuffer = null;
                    InitializePlaybackLocked();
                    _playbackBuffer?.AddSamples(copy, 0, copy.Length);
                }
            }
        }

        PlaybackLevelChanged?.Invoke(rms);
    }

    public void FlushPlaybackImmediately()
    {
        lock (_playLock)
        {
            try
            {
                _playbackBuffer?.ClearBuffer();
            }
            catch
            {
            }
        }

        PlaybackLevelChanged?.Invoke(0f);
    }

    private void InitializePlaybackLocked()
    {
        try
        {
            _playbackBuffer = new BufferedWaveProvider(new WaveFormat(24000, 16, 1))
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromSeconds(20),
                ReadFully = true
            };

            _waveOut = new WaveOutEvent
            {
                DesiredLatency = 48,
                NumberOfBuffers = 3
            };
            _waveOut.Init(_playbackBuffer);
            _waveOut.Play();
        }
        catch
        {
            _waveOut?.Dispose();
            _waveOut = null;
            _playbackBuffer = null;
        }
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (!_isCapturing || e.BytesRecorded <= 0)
        {
            return;
        }

        byte[] chunk = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, chunk, 0, e.BytesRecorded);
        float rms = ComputePcm16Rms(chunk);
        MicrophoneAudioReady?.Invoke(chunk, rms);
    }

    private void OnMicRecordingStopped(object? sender, StoppedEventArgs e)
    {
        _isCapturing = false;
    }

    private static float ComputePcm16Rms(ReadOnlySpan<byte> pcm16Bytes)
    {
        if (pcm16Bytes.Length < 2)
        {
            return 0f;
        }

        ReadOnlySpan<short> samples = MemoryMarshal.Cast<byte, short>(pcm16Bytes);
        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double normalized = samples[i] / 32768.0;
            sumSq += normalized * normalized;
        }

        float rms = (float)Math.Sqrt(sumSq / samples.Length);
        return Math.Clamp(rms * 2.8f, 0f, 1f);
    }

    public void Dispose()
    {
        _disposed = true;
        StopMicrophone();

        lock (_playLock)
        {
            try
            {
                _playbackBuffer?.ClearBuffer();
                _waveOut?.Stop();
                _waveOut?.Dispose();
            }
            catch
            {
            }

            _waveOut = null;
            _playbackBuffer = null;
        }
    }
}
