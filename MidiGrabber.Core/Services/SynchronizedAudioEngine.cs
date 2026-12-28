using MeltySynth;
using MidiGrabber.Core.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MidiGrabber.Core.Services;

public enum PlaybackSource
{
    Original,
    Midi
}

public sealed record AudioOutputDeviceInfo(string? DeviceId, string DisplayName, bool IsDefault)
{
    public override string ToString() => DisplayName;
}

/// <summary>
/// Glitch-free synchronized single-clock audio engine using WASAPI Shared Mode (with WaveOutEvent fallback),
/// sample-accurate ~12 ms ramp-in/ramp-out, 200 ms exact-zero silence flush before stopping the hardware
/// stream (eliminating both stop-clicks and idle hardware hum), zero-allocation callbacks, lightweight
/// per-track MeltySynth settings, pre-decoded RAM original audio, and soft-limited headroom mixing.
/// </summary>
public sealed class SynchronizedAudioEngine : IDisposable
{
    public const int DefaultSampleRate = 48000;
    public const int Channels = 2;
    private const double CrossfadeSeconds = 0.015;      // ~15 ms crossfade on Original <-> MIDI switch
    private const double TransportRampSeconds = 0.012;  // ~12 ms click-free ramp on Play/Pause/Stop/Seek
    private const double SilenceFlushSeconds = 0.200;   // 200 ms exact 0.0f flush before stopping WASAPI stream
    private const float MidiBusHeadroom = 0.72f;

    private enum TransportState
    {
        Stopped,
        Playing,
        FadingToPause,
        FadingToStop,
        FadingToSeek,
        FlushingSilence
    }

    private readonly object _stateLock = new();
    private readonly object _renderLock = new();

    private IWavePlayer? _outputDevice;
    private MMDevice? _activeMmDevice;
    private MixSampleProvider? _mixer;
    private string? _selectedDeviceId;
    private int _sampleRate = DefaultSampleRate;
    private int _crossfadeSamples = (int)(DefaultSampleRate * CrossfadeSeconds);
    private int _transportRampSamples = (int)(DefaultSampleRate * TransportRampSeconds);
    private int _silenceFlushFrames = (int)(DefaultSampleRate * SilenceFlushSeconds);

    // Pre-decoded stereo original audio in RAM at _sampleRate (zero disk I/O in Read())
    private float[] _originalStereo = [];
    private string? _loadedAudioPath;
    private IReadOnlyList<MidiTrackModel> _loadedTracks = [];
    private double _loadedFallbackDurationSec;

    private long _totalFrames;
    private long _framePosition;
    private long _pendingSeekFrame = -1;
    private long _uiDisplayFrameOverride = -1;
    private int _silenceFramesFlushed;
    private long _transportGeneration;

    private volatile int _transportState = (int)TransportState.Stopped;
    private volatile bool _uiIsPlaying;
    private float _transportGain; // 0.0f = silent, 1.0f = full gain (ramped on audio thread)

    private volatile PlaybackSource _targetSource = PlaybackSource.Midi;
    private float _midiMixRatio = 1.0f; // 0 = Original, 1 = MIDI

    private SoundFont? _soundFont;
    private string? _soundFontPath;
    private TrackSynthState[] _trackStates = [];

    // Pre-allocated scratch buffers so RenderInternal() makes zero heap allocations per callback
    private float[] _midiL = new float[8192];
    private float[] _midiR = new float[8192];
    private float[] _tmpL = new float[8192];
    private float[] _tmpR = new float[8192];

    public bool HasSoundFont => _soundFont != null;
    public string? SoundFontPath => _soundFontPath;
    public bool IsPlaying => _uiIsPlaying;
    public int SampleRate => _sampleRate;
    public string? SelectedDeviceId => _selectedDeviceId;
    public string ActiveDriverName { get; private set; } = "Uninitialized";
    public double DurationSeconds => _totalFrames / (double)_sampleRate;

    public double PositionSeconds
    {
        get
        {
            long ov = Interlocked.Read(ref _uiDisplayFrameOverride);
            long frame = ov >= 0 ? ov : Interlocked.Read(ref _framePosition);
            return frame / (double)_sampleRate;
        }
    }

    public PlaybackSource ActiveSource
    {
        get => _targetSource;
        set => _targetSource = value;
    }

    public SynchronizedAudioEngine()
    {
        _sampleRate = ProbeDeviceSampleRate(null);
        UpdateRampLengths();
    }

    private void UpdateRampLengths()
    {
        _crossfadeSamples = Math.Max(64, (int)Math.Round(_sampleRate * CrossfadeSeconds));
        _transportRampSamples = Math.Max(64, (int)Math.Round(_sampleRate * TransportRampSeconds));
        _silenceFlushFrames = Math.Max(2048, (int)Math.Round(_sampleRate * SilenceFlushSeconds));
    }

    public static IReadOnlyList<AudioOutputDeviceInfo> GetOutputDevices()
    {
        var list = new List<AudioOutputDeviceInfo>
        {
            new(null, "System Default (WASAPI)", true)
        };

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var d in devices)
            {
                try
                {
                    list.Add(new AudioOutputDeviceInfo(d.ID, d.FriendlyName, false));
                }
                finally
                {
                    d.Dispose();
                }
            }
        }
        catch
        {
            // Headless / no WASAPI endpoints available: keep System Default entry
        }

        return list;
    }

    public void SetOutputDevice(string? deviceId)
    {
        bool wasPlaying = _uiIsPlaying;
        double savedPosSec = PositionSeconds;

        lock (_stateLock)
        {
            Interlocked.Increment(ref _transportGeneration);
            _selectedDeviceId = deviceId;
            DisposeOutputDeviceLocked();

            int newRate = ProbeDeviceSampleRate(deviceId);
            bool rateChanged = newRate != _sampleRate;
            _sampleRate = newRate;
            UpdateRampLengths();

            if (rateChanged && (_loadedTracks.Count > 0 || !string.IsNullOrEmpty(_loadedAudioPath)))
            {
                RebuildProjectAtCurrentSampleRateLocked(savedPosSec);
            }
            else
            {
                lock (_renderLock)
                {
                    HardSeekLocked(savedPosSec);
                }
            }

            if (wasPlaying)
            {
                EnsureOutputDeviceLocked();
                _uiIsPlaying = true;
                _transportGain = 0f;
                _transportState = (int)TransportState.Playing;
                StartOutputDeviceSafeLocked();
            }
        }
    }

    public void LoadSoundFont(string? sf2Path)
    {
        SoundFont? loaded = null;
        if (!string.IsNullOrWhiteSpace(sf2Path) && File.Exists(sf2Path))
            loaded = new SoundFont(sf2Path);

        lock (_stateLock)
        {
            lock (_renderLock)
            {
                _soundFont = loaded;
                _soundFontPath = loaded != null ? sf2Path : null;
                foreach (var ts in _trackStates)
                {
                    if (loaded != null)
                        ts.AttachSoundFont(loaded, _sampleRate);
                    else
                        ts.DetachSoundFont();
                }
            }
        }
    }

    public void LoadProject(string? originalAudioPath, IReadOnlyList<MidiTrackModel> tracks, double fallbackDurationSec)
    {
        int targetRate = _sampleRate;
        float[] decoded = [];
        if (!string.IsNullOrWhiteSpace(originalAudioPath) && File.Exists(originalAudioPath))
        {
            decoded = DecodeToStereo(originalAudioPath, targetRate);
        }

        lock (_stateLock)
        {
            _loadedAudioPath = originalAudioPath;
            _loadedTracks = tracks;
            _loadedFallbackDurationSec = fallbackDurationSec;

            if (targetRate != _sampleRate && !string.IsNullOrWhiteSpace(originalAudioPath) && File.Exists(originalAudioPath))
                decoded = DecodeToStereo(originalAudioPath, _sampleRate);

            ApplyDecodedProjectLocked(decoded, tracks, fallbackDurationSec, startSec: 0.0);
        }
    }

    private void RebuildProjectAtCurrentSampleRateLocked(double preservePosSec)
    {
        float[] decoded = [];
        if (!string.IsNullOrWhiteSpace(_loadedAudioPath) && File.Exists(_loadedAudioPath))
            decoded = DecodeToStereo(_loadedAudioPath, _sampleRate);

        ApplyDecodedProjectLocked(decoded, _loadedTracks, _loadedFallbackDurationSec, preservePosSec);
    }

    private void ApplyDecodedProjectLocked(
        float[] decoded,
        IReadOnlyList<MidiTrackModel> tracks,
        double fallbackDurationSec,
        double startSec)
    {
        long audioFrames = decoded.Length / Channels;
        long midiFrames = (long)Math.Ceiling(Math.Max(0.1, fallbackDurationSec) * _sampleRate);
        foreach (var t in tracks)
        {
            if (t.Notes.Count > 0)
            {
                long endF = (long)Math.Ceiling(t.Notes.Max(n => n.OffsetSec) * _sampleRate);
                if (endF > midiFrames) midiFrames = endF;
            }
        }

        var newStates = new TrackSynthState[tracks.Count];
        for (int i = 0; i < tracks.Count; i++)
            newStates[i] = new TrackSynthState(tracks[i], _soundFont, _sampleRate);

        lock (_renderLock)
        {
            Interlocked.Increment(ref _transportGeneration);
            _uiIsPlaying = false;
            _transportState = (int)TransportState.Stopped;
            _transportGain = 0f;
            _silenceFramesFlushed = 0;
            Interlocked.Exchange(ref _uiDisplayFrameOverride, -1);
            Interlocked.Exchange(ref _pendingSeekFrame, -1);

            _originalStereo = decoded;
            _totalFrames = Math.Max(audioFrames, midiFrames);
            _trackStates = newStates;

            long targetFrame = (long)Math.Round(Math.Clamp(startSec, 0.0, DurationSeconds) * _sampleRate);
            Interlocked.Exchange(ref _framePosition, targetFrame);
            ResetSynthsAtFrameLocked(targetFrame);
        }
    }

    public void NotifyTrackProgramChanged(string trackId)
    {
        var states = _trackStates;
        for (int i = 0; i < states.Length; i++)
        {
            if (states[i].Track.TrackId == trackId)
            {
                states[i].RequestProgramUpdate();
                break;
            }
        }
    }

    /// <summary>
    /// Call from the UI dispatcher timer to copy lock-free audio-thread peak levels onto MidiTrackModel.
    /// Avoids firing INotifyPropertyChanged on the audio callback thread.
    /// </summary>
    public void FlushMetersToModels()
    {
        var states = _trackStates;
        for (int i = 0; i < states.Length; i++)
        {
            states[i].Track.PeakLevel = states[i].CurrentPeak;
        }
    }

    public void Play()
    {
        lock (_stateLock)
        {
            EnsureOutputDeviceLocked();
            StartPlaybackInternal();
            StartOutputDeviceSafeLocked();
        }
    }

    /// <summary>
    /// Starts playback state for deterministic unit testing without opening a Windows audio device.
    /// </summary>
    public void StartForTest() => StartPlaybackInternal();

    private void StartPlaybackInternal()
    {
        Interlocked.Increment(ref _transportGeneration);
        var cur = (TransportState)_transportState;
        _uiIsPlaying = true;

        if (cur == TransportState.FadingToStop)
        {
            Interlocked.Exchange(ref _pendingSeekFrame, 0);
            Interlocked.Exchange(ref _uiDisplayFrameOverride, 0);
            _transportState = (int)TransportState.FadingToSeek;
            return;
        }

        if (cur is TransportState.Stopped or TransportState.FlushingSilence)
        {
            lock (_renderLock)
            {
                long pos = Interlocked.Read(ref _framePosition);
                if (_totalFrames > 0 && pos >= _totalFrames)
                    pos = 0;
                Interlocked.Exchange(ref _framePosition, pos);
                ResetSynthsAtFrameLocked(pos);
                _transportGain = 0f;
            }
        }

        Interlocked.Exchange(ref _uiDisplayFrameOverride, -1);
        _transportState = (int)TransportState.Playing;
    }

    public void Pause()
    {
        _uiIsPlaying = false;
        var cur = (TransportState)_transportState;
        if (cur is TransportState.Playing or TransportState.FadingToSeek)
        {
            _transportState = (int)TransportState.FadingToPause;
        }
    }

    public void Stop()
    {
        _uiIsPlaying = false;
        Interlocked.Exchange(ref _uiDisplayFrameOverride, 0);

        var cur = (TransportState)_transportState;
        if (cur is TransportState.Stopped or TransportState.FlushingSilence)
        {
            lock (_renderLock)
            {
                HardSeekLocked(0.0);
                Interlocked.Exchange(ref _uiDisplayFrameOverride, -1);
            }
            return;
        }

        if (cur == TransportState.FadingToStop)
            return; // Idempotent double-stop

        _transportState = (int)TransportState.FadingToStop;
    }

    public void Seek(double seconds)
    {
        long target = (long)Math.Round(Math.Clamp(seconds, 0.0, DurationSeconds) * _sampleRate);
        var cur = (TransportState)_transportState;

        if (cur is TransportState.Stopped or TransportState.FlushingSilence)
        {
            lock (_renderLock)
            {
                HardSeekLocked(seconds);
            }
            return;
        }

        Interlocked.Exchange(ref _pendingSeekFrame, target);
        Interlocked.Exchange(ref _uiDisplayFrameOverride, target);
        if (_uiIsPlaying)
            _transportState = (int)TransportState.FadingToSeek;
        else
            _transportState = (int)TransportState.FadingToPause;
    }

    private void HardSeekLocked(double seconds)
    {
        long target = (long)Math.Round(Math.Clamp(seconds, 0.0, DurationSeconds) * _sampleRate);
        Interlocked.Exchange(ref _framePosition, target);
        Interlocked.Exchange(ref _pendingSeekFrame, -1);
        ResetSynthsAtFrameLocked(target);
    }

    /// <summary>
    /// Deterministic render entrypoint for automated unit tests (does not open any Windows audio device).
    /// When respectTransportState is false (default), forces Playing if currently Stopped.
    /// </summary>
    public int RenderBlockForTest(float[] buffer, int count, bool respectTransportState = false)
    {
        if (!respectTransportState && (TransportState)_transportState == TransportState.Stopped)
            StartPlaybackInternal();
        return RenderInternal(buffer, 0, count, allowLongLockWait: true);
    }

    private static int ProbeDeviceSampleRate(string? deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using var dev = string.IsNullOrWhiteSpace(deviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : enumerator.GetDevice(deviceId);
            int rate = dev.AudioClient.MixFormat.SampleRate;
            if (rate >= 16000 && rate <= 192000)
                return rate;
        }
        catch
        {
            // Ignore and fall back to 48 kHz
        }
        return DefaultSampleRate;
    }

    private void EnsureOutputDeviceLocked()
    {
        if (_outputDevice != null) return;

        _mixer = new MixSampleProvider(this, _sampleRate);

        // 1. Primary: WASAPI Shared Mode (event-driven, 120 ms buffer, matching native mix format rate)
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            _activeMmDevice = string.IsNullOrWhiteSpace(_selectedDeviceId)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : enumerator.GetDevice(_selectedDeviceId);

            var wasapi = new WasapiOut(_activeMmDevice, AudioClientShareMode.Shared, useEventSync: true, latency: 120);
            wasapi.Init(_mixer);
            _outputDevice = wasapi;
            ActiveDriverName = "WASAPI Shared";
            return;
        }
        catch
        {
            _activeMmDevice?.Dispose();
            _activeMmDevice = null;
        }

        // 2. Clean fallback: WaveOutEvent with generous 3-buffer 150 ms latency
        var waveOut = new WaveOutEvent { DesiredLatency = 150, NumberOfBuffers = 3 };
        waveOut.Init(_mixer);
        _outputDevice = waveOut;
        ActiveDriverName = "WaveOut (Fallback)";
    }

    private void StartOutputDeviceSafeLocked()
    {
        if (_outputDevice == null) return;
        if (_outputDevice.PlaybackState == PlaybackState.Playing) return;

        try
        {
            _outputDevice.Play();
        }
        catch
        {
            // Some Windows audio drivers dislike Play() after Stop(); recreate cleanly
            DisposeOutputDeviceLocked();
            EnsureOutputDeviceLocked();
            _outputDevice?.Play();
        }
    }

    private void StopHardwareIfStillIdle(long expectedGeneration)
    {
        lock (_stateLock)
        {
            if (Interlocked.Read(ref _transportGeneration) != expectedGeneration)
                return;
            if ((TransportState)_transportState != TransportState.Stopped)
                return;

            try
            {
                if (_outputDevice != null && _outputDevice.PlaybackState != PlaybackState.Stopped)
                    _outputDevice.Stop();
            }
            catch
            {
                // Ignore transient device stop errors
            }
        }
    }

    private void DisposeOutputDeviceLocked()
    {
        _uiIsPlaying = false;
        _transportState = (int)TransportState.Stopped;
        _transportGain = 0f;
        _silenceFramesFlushed = 0;
        try { _outputDevice?.Stop(); } catch { }
        try { _outputDevice?.Dispose(); } catch { }
        _outputDevice = null;
        try { _activeMmDevice?.Dispose(); } catch { }
        _activeMmDevice = null;
        _mixer = null;
    }

    private void ResetSynthsAtFrameLocked(long frame)
    {
        var states = _trackStates;
        for (int i = 0; i < states.Length; i++)
            states[i].ResetForFrame(frame);
    }

    private void EnsureScratchCapacity(int frames)
    {
        if (_midiL.Length >= frames) return;
        int newSize = Math.Max(frames, _midiL.Length * 2);
        _midiL = new float[newSize];
        _midiR = new float[newSize];
        _tmpL = new float[newSize];
        _tmpR = new float[newSize];
    }

    private int RenderInternal(float[] buffer, int offset, int count, bool allowLongLockWait = false)
    {
        // Ironclad invariant: ALWAYS clear output buffer to exact 0.0f first and ALWAYS return count
        Array.Clear(buffer, offset, count);
        int framesRequested = count / Channels;
        if (framesRequested <= 0) return count;

        var state = (TransportState)_transportState;
        if (state == TransportState.Stopped)
            return count;

        if (state == TransportState.FlushingSilence)
        {
            _silenceFramesFlushed += framesRequested;
            if (_silenceFramesFlushed >= _silenceFlushFrames)
            {
                long gen = Interlocked.Read(ref _transportGeneration);
                _transportState = (int)TransportState.Stopped;
                // Hardware ring buffer is now 100% digital zeros; stop WASAPI cleanly off the audio thread
                _ = Task.Run(() => StopHardwareIfStillIdle(gen));
            }
            return count;
        }

        bool locked = false;
        try
        {
            locked = Monitor.TryEnter(_renderLock, allowLongLockWait ? 500 : 5);
            if (!locked) return count; // Buffer already cleared to exact 0.0f

            state = (TransportState)_transportState;
            if (state is TransportState.Stopped or TransportState.FlushingSilence)
                return count;

            long pos = Interlocked.Read(ref _framePosition);
            if (_totalFrames <= 0 || pos >= _totalFrames)
            {
                EnterSilenceFlushLocked(resetToZero: state == TransportState.FadingToStop);
                return count;
            }

            int framesToRender = (int)Math.Min(framesRequested, _totalFrames - pos);
            EnsureScratchCapacity(framesToRender);

            var states = _trackStates;
            bool anySolo = false;
            for (int i = 0; i < states.Length; i++)
            {
                if (states[i].Track.IsSoloed)
                {
                    anySolo = true;
                    break;
                }
            }

            Array.Clear(_midiL, 0, framesToRender);
            Array.Clear(_midiR, 0, framesToRender);

            for (int s = 0; s < states.Length; s++)
            {
                var ts = states[s];
                bool audible = !ts.Track.IsMuted && (!anySolo || ts.Track.IsSoloed);
                float gain = audible ? ts.Track.Volume : 0f;

                if (!audible || gain <= 0.0001f)
                {
                    ts.AdvanceSilent(pos, framesToRender);
                    ts.DecayPeakToZero();
                    continue;
                }

                ts.ProcessEventsAndRender(pos, framesToRender, _tmpL, _tmpR);

                float peak = 0f;
                for (int i = 0; i < framesToRender; i++)
                {
                    float l = _tmpL[i] * gain;
                    float r = _tmpR[i] * gain;
                    _midiL[i] += l;
                    _midiR[i] += r;
                    float a = MathF.Max(MathF.Abs(l), MathF.Abs(r));
                    if (a > peak) peak = a;
                }

                ts.UpdatePeak(peak * _transportGain);
            }

            float targetRatio = _targetSource == PlaybackSource.Midi ? 1.0f : 0.0f;
            float crossStep = 1.0f / _crossfadeSamples;
            float rampStep = 1.0f / _transportRampSamples;
            bool isFadingOut = state is TransportState.FadingToPause or TransportState.FadingToStop or TransportState.FadingToSeek;
            var orig = _originalStereo;

            int framesAdvanced = 0;
            bool fadeOutCompleted = false;

            for (int i = 0; i < framesToRender; i++)
            {
                if (_midiMixRatio < targetRatio)
                    _midiMixRatio = MathF.Min(targetRatio, _midiMixRatio + crossStep);
                else if (_midiMixRatio > targetRatio)
                    _midiMixRatio = MathF.Max(targetRatio, _midiMixRatio - crossStep);

                if (isFadingOut)
                    _transportGain = MathF.Max(0.0f, _transportGain - rampStep);
                else
                    _transportGain = MathF.Min(1.0f, _transportGain + rampStep);

                float origL = 0f, origR = 0f;
                long origIdx = (pos + i) * Channels;
                if (origIdx + 1 < orig.Length)
                {
                    origL = orig[origIdx];
                    origR = orig[origIdx + 1];
                }

                float mRatio = _midiMixRatio;
                float oRatio = 1.0f - mRatio;

                float sumL = (origL * oRatio + (_midiL[i] * MidiBusHeadroom) * mRatio) * _transportGain;
                float sumR = (origR * oRatio + (_midiR[i] * MidiBusHeadroom) * mRatio) * _transportGain;

                buffer[offset + i * 2] = MathF.Tanh(sumL);
                buffer[offset + i * 2 + 1] = MathF.Tanh(sumR);
                framesAdvanced = i + 1;

                if (isFadingOut && _transportGain <= 0.0f)
                {
                    fadeOutCompleted = true;
                    break; // Remaining samples in buffer stay exact 0.0f
                }
            }

            pos += framesAdvanced;
            Interlocked.Exchange(ref _framePosition, pos);

            if (fadeOutCompleted)
            {
                if (state == TransportState.FadingToStop)
                {
                    EnterSilenceFlushLocked(resetToZero: true);
                }
                else if (state == TransportState.FadingToPause)
                {
                    long pending = Interlocked.Exchange(ref _pendingSeekFrame, -1);
                    if (pending >= 0)
                    {
                        Interlocked.Exchange(ref _framePosition, pending);
                        ResetSynthsAtFrameLocked(pending);
                    }
                    else
                    {
                        for (int i = 0; i < states.Length; i++)
                        {
                            states[i].AllNotesOff(immediate: true);
                            states[i].SetPeak(0f);
                        }
                    }
                    EnterSilenceFlushLocked(resetToZero: false);
                }
                else if (state == TransportState.FadingToSeek)
                {
                    long pending = Interlocked.Exchange(ref _pendingSeekFrame, -1);
                    long targetFrame = pending >= 0 ? pending : 0;
                    Interlocked.Exchange(ref _framePosition, targetFrame);
                    Interlocked.Exchange(ref _uiDisplayFrameOverride, -1);
                    ResetSynthsAtFrameLocked(targetFrame);
                    _transportState = _uiIsPlaying ? (int)TransportState.Playing : (int)TransportState.FlushingSilence;
                }
            }
            else if (pos >= _totalFrames)
            {
                EnterSilenceFlushLocked(resetToZero: false);
            }
        }
        finally
        {
            if (locked) Monitor.Exit(_renderLock);
        }

        return count;
    }

    private void EnterSilenceFlushLocked(bool resetToZero)
    {
        _uiIsPlaying = false;
        _transportGain = 0f;
        _silenceFramesFlushed = 0;
        Interlocked.Increment(ref _transportGeneration);
        Interlocked.Exchange(ref _pendingSeekFrame, -1);
        Interlocked.Exchange(ref _uiDisplayFrameOverride, -1);

        if (resetToZero)
        {
            Interlocked.Exchange(ref _framePosition, 0);
            ResetSynthsAtFrameLocked(0);
        }
        else
        {
            var states = _trackStates;
            for (int i = 0; i < states.Length; i++)
            {
                states[i].AllNotesOff(immediate: true);
                states[i].SetPeak(0f);
            }
        }

        _transportState = (int)TransportState.FlushingSilence;
    }

    private static float[] DecodeToStereo(string path, int targetSampleRate)
    {
        using var reader = new AudioFileReader(path);
        ISampleProvider provider = reader;

        if (provider.WaveFormat.Channels == 1)
            provider = new MonoToStereoSampleProvider(provider);
        else if (provider.WaveFormat.Channels > 2)
            provider = new MultiplexingSampleProvider([provider], 2);

        if (provider.WaveFormat.SampleRate != targetSampleRate)
            provider = new WdlResamplingSampleProvider(provider, targetSampleRate);

        var chunks = new List<float[]>();
        int total = 0;
        var buf = new float[targetSampleRate * Channels];
        int read;
        while ((read = provider.Read(buf, 0, buf.Length)) > 0)
        {
            var copy = new float[read];
            Array.Copy(buf, copy, read);
            chunks.Add(copy);
            total += read;
        }

        var result = new float[total];
        int dst = 0;
        foreach (var c in chunks)
        {
            Array.Copy(c, 0, result, dst, c.Length);
            dst += c.Length;
        }
        return result;
    }

    public void Dispose()
    {
        lock (_stateLock)
        {
            Interlocked.Increment(ref _transportGeneration);
            DisposeOutputDeviceLocked();
        }
    }

    private sealed class MixSampleProvider(SynchronizedAudioEngine engine, int sampleRate) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, Channels);
        public int Read(float[] buffer, int offset, int count) => engine.RenderInternal(buffer, offset, count);
    }

    private sealed class TrackSynthState
    {
        private readonly record struct ScheduledEvent(long Frame, bool IsNoteOn, int Pitch, int Velocity);

        public MidiTrackModel Track { get; }
        private Synthesizer? _synth;
        private readonly List<ScheduledEvent> _events;
        private int _nextEventIndex;
        private bool _wasAudible = true;
        private volatile bool _programDirty;
        private volatile float _peak;

        private int Channel => Track.IsDrum ? SmfMidiWriter.DrumChannel : 0;
        public float CurrentPeak => _peak;

        public TrackSynthState(MidiTrackModel track, SoundFont? sf, int sampleRate)
        {
            Track = track;
            _events = new List<ScheduledEvent>(track.Notes.Count * 2);
            foreach (var n in track.Notes)
            {
                long onF = Math.Max(0, (long)Math.Round(n.OnsetSec * sampleRate));
                long offF = Math.Max(onF + 1, (long)Math.Round(n.OffsetSec * sampleRate));
                _events.Add(new ScheduledEvent(onF, true, n.Pitch, n.Velocity));
                _events.Add(new ScheduledEvent(offF, false, n.Pitch, 0));
            }
            _events.Sort((a, b) =>
            {
                int cmp = a.Frame.CompareTo(b.Frame);
                if (cmp != 0) return cmp;
                return a.IsNoteOn.CompareTo(b.IsNoteOn);
            });

            if (sf != null)
                AttachSoundFont(sf, sampleRate);
        }

        public void AttachSoundFont(SoundFont sf, int sampleRate)
        {
            var settings = new SynthesizerSettings(sampleRate)
            {
                BlockSize = 64,
                MaximumPolyphony = 24,
                EnableReverbAndChorus = false
            };
            _synth = new Synthesizer(sf, settings);
            ApplyProgramImmediate();
        }

        public void DetachSoundFont() => _synth = null;

        public void RequestProgramUpdate() => _programDirty = true;

        private void ApplyProgramImmediate()
        {
            _programDirty = false;
            if (_synth == null) return;
            int prog = Track.IsDrum ? 0 : Math.Clamp(Track.PreviewProgram, 0, 127);
            _synth.ProcessMidiMessage(Channel, 0xC0, prog, 0);
        }

        public void AllNotesOff(bool immediate)
        {
            if (_synth == null) return;
            _synth.ProcessMidiMessage(Channel, 0xB0, 120, 0); // All Sound Off
            _synth.ProcessMidiMessage(Channel, 0xB0, 123, 0); // All Notes Off
            _synth.NoteOffAll(immediate);
        }

        public void ResetForFrame(long frame)
        {
            _peak = 0f;
            if (_synth != null)
            {
                AllNotesOff(immediate: true);
                _synth.Reset();
                ApplyProgramImmediate();
            }

            int idx = 0;
            while (idx < _events.Count && _events[idx].Frame < frame)
                idx++;
            _nextEventIndex = idx;
        }

        public void SetPeak(float v) => _peak = v;

        public void UpdatePeak(float blockPeak)
        {
            float prev = _peak;
            _peak = blockPeak >= prev ? MathF.Min(1f, blockPeak * 1.6f) : prev * 0.72f;
        }

        public void DecayPeakToZero()
        {
            float prev = _peak;
            _peak = prev > 0.01f ? prev * 0.65f : 0f;
        }

        public void AdvanceSilent(long startFrame, int frameCount)
        {
            if (_wasAudible)
            {
                AllNotesOff(immediate: true);
                _wasAudible = false;
            }
            if (_programDirty)
                ApplyProgramImmediate();

            long endFrame = startFrame + frameCount;
            while (_nextEventIndex < _events.Count && _events[_nextEventIndex].Frame < endFrame)
                _nextEventIndex++;
        }

        public void ProcessEventsAndRender(long startFrame, int frameCount, float[] outL, float[] outR)
        {
            _wasAudible = true;
            if (_programDirty)
                ApplyProgramImmediate();

            Array.Clear(outL, 0, frameCount);
            Array.Clear(outR, 0, frameCount);

            long endFrame = startFrame + frameCount;

            if (_synth == null)
            {
                while (_nextEventIndex < _events.Count && _events[_nextEventIndex].Frame < endFrame)
                    _nextEventIndex++;
                return;
            }

            int cursor = 0;
            while (cursor < frameCount)
            {
                long currentFrame = startFrame + cursor;

                while (_nextEventIndex < _events.Count && _events[_nextEventIndex].Frame <= currentFrame)
                {
                    var ev = _events[_nextEventIndex++];
                    if (ev.IsNoteOn)
                        _synth.ProcessMidiMessage(Channel, 0x90, ev.Pitch, ev.Velocity);
                    else
                        _synth.ProcessMidiMessage(Channel, 0x80, ev.Pitch, 0);
                }

                long nextEvFrame = _nextEventIndex < _events.Count ? _events[_nextEventIndex].Frame : endFrame;
                int chunk = (int)Math.Min(endFrame - currentFrame, Math.Max(1, nextEvFrame - currentFrame));
                chunk = Math.Min(chunk, frameCount - cursor);

                _synth.Render(outL.AsSpan(cursor, chunk), outR.AsSpan(cursor, chunk));
                cursor += chunk;
            }
        }
    }
}
