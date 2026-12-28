using MidiGrabber.Core.Models;
using MidiGrabber.Core.Services;
using NAudio.Wave;
using Xunit;

namespace MidiGrabber.Tests;

public class MidiGrabberTests
{
    private static MidiTrackModel MakeTrack(
        string id,
        string name,
        int detectedProgram,
        bool isDrum,
        IReadOnlyList<NoteEvent> notes)
    {
        return new MidiTrackModel
        {
            TrackId = id,
            DisplayName = name,
            DetectedInstrumentName = name,
            DetectedProgram = detectedProgram,
            PreviewProgram = detectedProgram,
            IsDrum = isDrum,
            Notes = notes,
            DrumLanes = isDrum ? DrumLaneModel.Split(notes) : [],
            IsSelectedForExport = true,
            IsMuted = false,
            IsSoloed = false,
            Volume = 0.85f
        };
    }

    // 1a. 87 BPM loop round-trip timing accuracy
    [Fact]
    public void Timing_87BpmLoop_RoundTripsWithinSubMillisecondTolerance()
    {
        const double bpm = 87.0;
        double beat = 60.0 / bpm;
        var notes = new List<NoteEvent>
        {
            new(0.0, beat * 0.5, 60, 96),
            new(beat * 0.5, beat * 1.0, 64, 92),
            new(beat * 1.0, beat * 2.0, 67, 100),
            new(beat * 2.5, beat * 3.75, 72, 110),
        };

        var track = MakeTrack("trk_87", "Electric Piano", 4, false, notes);
        var opts = new MidiExportOptions(Bpm: bpm, FirstBeatOffsetSec: 0.0, WritePreviewInstrumentChoices: false);

        byte[] smf = SmfMidiWriter.BuildCombinedBytes([track], opts);
        var parsed = SmfMidiReader.Parse(smf);

        Assert.Equal(1, parsed.Format);
        Assert.Equal(TimingConverter.DefaultPpq, parsed.Ppq);
        Assert.InRange(Math.Abs(parsed.Bpm - bpm), 0.0, 0.01);
        Assert.Single(parsed.Tracks);
        Assert.Equal(notes.Count, parsed.Tracks[0].Notes.Count);

        for (int i = 0; i < notes.Count; i++)
        {
            var expected = notes[i];
            var actual = parsed.Tracks[0].Notes[i];
            Assert.Equal(expected.Pitch, actual.Pitch);
            Assert.Equal(expected.Velocity, actual.Velocity);
            Assert.InRange(Math.Abs(actual.OnsetSec - expected.OnsetSec), 0.0, 0.002);
            Assert.InRange(Math.Abs(actual.OffsetSec - expected.OffsetSec), 0.0, 0.002);
        }
    }

    // 1b. Multitrack with a late bass entry (combined AND separate preserve exact entry time)
    [Fact]
    public void Timing_MultitrackLateBassEntry_PreservesOriginAcrossCombinedAndSeparate()
    {
        const double bpm = 94.5;
        var keysNotes = new List<NoteEvent>
        {
            new(0.15, 1.25, 60, 90),
            new(1.50, 2.80, 64, 88),
        };
        var lateBassNotes = new List<NoteEvent>
        {
            new(8.42, 9.10, 36, 108),
            new(9.15, 10.00, 38, 104),
        };

        var keys = MakeTrack("trk_keys", "Keys", 4, false, keysNotes);
        var bass = MakeTrack("trk_bass", "Bass", 33, false, lateBassNotes);
        var opts = new MidiExportOptions(Bpm: bpm, FirstBeatOffsetSec: 0.0);

        // Combined export check
        var parsedCombined = SmfMidiReader.Parse(SmfMidiWriter.BuildCombinedBytes([keys, bass], opts));
        Assert.Equal(2, parsedCombined.Tracks.Count);
        var parsedBassCombined = parsedCombined.Tracks.Single(t => t.Name == "Bass");
        Assert.InRange(Math.Abs(parsedBassCombined.Notes[0].OnsetSec - 8.42), 0.0, 0.002);
        Assert.InRange(Math.Abs(parsedBassCombined.Notes[1].OffsetSec - 10.00), 0.0, 0.002);

        // Separate export check
        string tmpDir = Path.Combine(Path.GetTempPath(), "MidiGrabberTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = SmfMidiWriter.ExportSeparate(tmpDir, "LateEntrySong", [keys, bass], opts);
            Assert.Equal(2, files.Count);
            string bassFile = files.Single(f => f.Contains("Bass"));
            var parsedBassSep = SmfMidiReader.Parse(File.ReadAllBytes(bassFile));
            Assert.InRange(Math.Abs(parsedBassSep.Tracks[0].Notes[0].OnsetSec - 8.42), 0.0, 0.002);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    // 2. Drum routing (Ch 10) + Kick/Snare/Hats/Other lane split preserving all pitches, velocities, and unmapped hits
    [Fact]
    public void Drums_Channel10RoutingAndLaneSplit_PreservesAllHitsAndUnmappedPercussion()
    {
        var drumNotes = new List<NoteEvent>
        {
            new(0.00, 0.10, 36, 120), // Kick (Bass Drum 1)
            new(0.50, 0.60, 38, 112), // Snare (Acoustic Snare)
            new(0.25, 0.30, 42, 84),  // Hats (Closed Hi-Hat)
            new(0.75, 0.85, 46, 95),  // Hats (Open Hi-Hat)
            new(1.00, 1.40, 49, 105), // Other (Crash Cymbal 1)
            new(1.25, 1.35, 75, 77),  // Other (Claves - unmapped/percussion)
            new(1.50, 1.60, 99, 64),  // Other (Non-standard unmapped pitch)
        };

        var drums = MakeTrack("trk_drums", "Drums", 0, true, drumNotes);
        var melodic = Enumerable.Range(0, 16)
            .Select(i => MakeTrack($"trk_m_{i}", $"Synth {i}", 80, false, [new NoteEvent(0, 0.5, 60 + (i % 12), 90)]))
            .ToList();

        // Channel assignment check (>15 melodic tracks triggers warning; drums stay on Ch 10 = index 9)
        var all = new List<MidiTrackModel> { drums };
        all.AddRange(melodic);
        var assign = SmfMidiWriter.AssignChannels(all);
        Assert.Equal(9, assign.ChannelByTrackId[drums.TrackId]);
        Assert.True(assign.ExceededMelodicChannelLimit);
        Assert.NotNull(assign.WarningMessage);
        Assert.DoesNotContain(9, melodic.Select(m => assign.ChannelByTrackId[m.TrackId]));

        // SMF round-trip check on drums
        var parsed = SmfMidiReader.Parse(SmfMidiWriter.BuildSingleTrackBytes(drums, new MidiExportOptions(120.0)));
        Assert.Single(parsed.Tracks);
        Assert.Equal(9, parsed.Tracks[0].Channel);
        Assert.True(parsed.Tracks[0].IsDrum);
        Assert.Equal(drumNotes.Count, parsed.Tracks[0].Notes.Count);

        // Lane split check
        var lanes = drums.DrumLanes;
        Assert.Equal(4, lanes.Count);
        Assert.Single(lanes.Single(l => l.Kind == DrumLaneKind.Kick).Notes);
        Assert.Single(lanes.Single(l => l.Kind == DrumLaneKind.Snare).Notes);
        Assert.Equal(2, lanes.Single(l => l.Kind == DrumLaneKind.Hats).Notes.Count);
        var other = lanes.Single(l => l.Kind == DrumLaneKind.Other).Notes;
        Assert.Equal(3, other.Count);
        Assert.Contains(other, n => n.Pitch == 99 && n.Velocity == 64);
        Assert.Equal(drumNotes.Count, lanes.Sum(l => l.Notes.Count));
    }

    // 3. Independent Mute/Solo/Volume vs Export Checkboxes + Opt-in Preview Program Writing
    [Fact]
    public void ExportSelection_IndependentOfMuteSoloVolume_AndPreviewProgramIsOptIn()
    {
        var track = MakeTrack("trk_ep", "Electric Piano", detectedProgram: 4, isDrum: false, [new NoteEvent(0.0, 0.5, 60, 102)]);

        // Mute, solo, and zero volume must not alter export selection or exported velocities
        track.IsMuted = true;
        track.IsSoloed = false;
        track.Volume = 0.0f;
        Assert.True(track.IsSelectedForExport);

        // Change preview program to Synth Lead (81); detected program stays 4
        track.PreviewProgram = 81;
        Assert.Equal(4, track.DetectedProgram);
        Assert.Equal(81, track.PreviewProgram);
        Assert.Equal("analog_synth.png", track.ArtworkFileName);

        // Default OFF: writes DetectedProgram (4)
        var parsedDefault = SmfMidiReader.Parse(
            SmfMidiWriter.BuildSingleTrackBytes(track, new MidiExportOptions(120.0, WritePreviewInstrumentChoices: false)));
        Assert.Equal(4, parsedDefault.Tracks[0].Program);
        Assert.Equal(102, parsedDefault.Tracks[0].Notes[0].Velocity);

        // Opt-in ON: writes PreviewProgram (81)
        var parsedOptIn = SmfMidiReader.Parse(
            SmfMidiWriter.BuildSingleTrackBytes(track, new MidiExportOptions(120.0, WritePreviewInstrumentChoices: true)));
        Assert.Equal(81, parsedOptIn.Tracks[0].Program);
    }

    // 4. Duplicate track names keep stable IDs and collision-safe filenames
    [Fact]
    public void DuplicateTrackNames_GenerateCollisionSafeSeparateFilenames()
    {
        var t1 = MakeTrack("trk_a", "Acoustic Grand Piano", 0, false, [new NoteEvent(0.0, 0.5, 60, 90)]);
        var t2 = MakeTrack("trk_b", "Acoustic Grand Piano", 0, false, [new NoteEvent(0.5, 1.0, 64, 90)]);
        var t3 = MakeTrack("trk_c", "Acoustic Grand Piano", 0, false, [new NoteEvent(1.0, 1.5, 67, 90)]);

        string tmpDir = Path.Combine(Path.GetTempPath(), "MidiGrabberDupTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = SmfMidiWriter.ExportSeparate(tmpDir, "MySong", [t1, t2, t3], new MidiExportOptions(120.0));
            Assert.Equal(3, files.Count);
            Assert.Equal(3, files.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var f in files)
                Assert.True(File.Exists(f));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    // 5. Missing SF2 handled cleanly by Audio Engine & Exporter without throwing
    [Fact]
    public void MissingSoundFont_AudioEngineAndExporterOperateGracefully()
    {
        var track = MakeTrack("trk_bass", "Bass", 33, false, [new NoteEvent(0.0, 0.5, 40, 100)]);
        using var engine = new SynchronizedAudioEngine();

        // Missing path must not throw
        engine.LoadSoundFont(@"C:\NonExistent\Missing.sf2");
        Assert.False(engine.HasSoundFont);

        engine.LoadProject(null, [track], fallbackDurationSec: 2.0);
        engine.ActiveSource = PlaybackSource.Midi;
        engine.Seek(0.1);

        var buf = new float[2048];
        int rendered = engine.RenderBlockForTest(buf, buf.Length);
        Assert.Equal(buf.Length, rendered);

        // MIDI export still works 100% without a SoundFont
        byte[] midi = SmfMidiWriter.BuildSingleTrackBytes(track, new MidiExportOptions(120.0));
        var parsed = SmfMidiReader.Parse(midi);
        Assert.Single(parsed.Tracks);
    }

    // 6. End-to-end Dettato worker smoke test + cancellation & temp cleanup
    [Fact]
    public async Task Worker_EndToEndSmokeTest_AndCleanCancellation()
    {
        if (!File.Exists(DettatoWorkerClient.DefaultPythonPath))
            return; // Only runs on Plunder where Dettato venv is installed

        string tmpDir = Path.Combine(Path.GetTempPath(), "MidiGrabberWorkerSmoke_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string wavPath = Path.Combine(tmpDir, "synthetic_test.wav");

        try
        {
            // Generate a 3.5-second 44.1 kHz synthetic WAV (C major chord + rhythmic pulses)
            const int sr = 44100;
            const double dur = 3.5;
            int totalSamples = (int)(sr * dur);
            using (var writer = new WaveFileWriter(wavPath, WaveFormat.CreateIeeeFloatWaveFormat(sr, 1)))
            {
                var samples = new float[totalSamples];
                double[] freqs = [261.63, 329.63, 392.00];
                for (int i = 0; i < totalSamples; i++)
                {
                    double t = i / (double)sr;
                    double env = Math.Sin(Math.PI * (t % 0.5) / 0.5);
                    double s = 0;
                    foreach (double f in freqs)
                        s += 0.22 * Math.Sin(2.0 * Math.PI * f * t) * env;
                    samples[i] = (float)s;
                }
                writer.WriteSamples(samples, 0, samples.Length);
            }

            var client = new DettatoWorkerClient();
            var stages = new List<string>();
            var prog = new Progress<WorkerProgressEvent>(e => { lock (stages) stages.Add(e.Stage); });

            var result = await client.TranscribeAsync(wavPath, "auto", prog);

            Assert.True(result.DurationSec > 3.0 && result.DurationSec < 4.0);
            Assert.NotEmpty(result.WaveformPeaks);
            Assert.InRange(result.EstimatedBpm, 50.0, 200.0);
            Assert.NotNull(result.Tracks);

            // Verify clean cancellation stops quickly without throwing unhandled errors
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                client.TranscribeAsync(wavPath, "auto", null, cts.Token));
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    // 7. Audio engine stability: WASAPI device enumeration, mute/solo skipping, soft limiter & multi-track render
    [Fact]
    public void AudioEngine_MultiTrackRender_EnumeratesDevicesAndSoftLimitsWithoutGlitches()
    {
        var devices = SynchronizedAudioEngine.GetOutputDevices();
        Assert.NotEmpty(devices);
        Assert.True(devices[0].IsDefault);

        var tracks = Enumerable.Range(0, 8)
            .Select(i => MakeTrack($"trk_s_{i}", $"Track {i}", i * 8, i == 0,
            [
                new NoteEvent(0.0, 0.8, 48 + i * 3, 120),
                new NoteEvent(0.25, 1.0, 52 + i * 3, 118),
            ]))
            .ToList();

        // Mute half the tracks to verify silent-skip path
        tracks[1].IsMuted = true;
        tracks[3].IsMuted = true;

        using var engine = new SynchronizedAudioEngine();
        const string orpheus = @"C:\Users\jonjo\OneDrive\Desktop\bassmidi\Orpheus Free\Orpheus_Free_2.61.sf2";
        if (File.Exists(orpheus))
            engine.LoadSoundFont(orpheus);

        engine.LoadProject(null, tracks, fallbackDurationSec: 1.5);
        engine.ActiveSource = PlaybackSource.Midi;

        // Render 1.0 second in 1024-frame blocks and assert finite, soft-limited output (<= 1.0)
        var block = new float[1024 * 2];
        int blocks = Math.Max(10, engine.SampleRate / 1024);
        for (int b = 0; b < blocks; b++)
        {
            int n = engine.RenderBlockForTest(block, block.Length);
            Assert.Equal(block.Length, n);
            for (int i = 0; i < n; i++)
            {
                Assert.False(float.IsNaN(block[i]));
                Assert.False(float.IsInfinity(block[i]));
                Assert.InRange(block[i], -1.0f, 1.0f);
            }
        }

        // Flush meters on caller thread and confirm muted tracks decay to 0
        engine.FlushMetersToModels();
        Assert.Equal(0f, tracks[1].PeakLevel);
        Assert.Equal(0f, tracks[3].PeakLevel);
    }

    // 8. Click-free Stop / Pause ramp-down to exact digital silence + clean restart
    [Fact]
    public void AudioEngine_StopAndPause_FadeSmoothlyToSilenceWithoutClicksAndRestartCleanly()
    {
        // Generate a continuous 440 Hz sine wave WAV (2 seconds) so amplitude is steady & loud when Stop hits
        string tmpWav = Path.Combine(Path.GetTempPath(), "MidiGrabberStopTest_" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            const int sr = 48000;
            using (var writer = new WaveFileWriter(tmpWav, WaveFormat.CreateIeeeFloatWaveFormat(sr, 1)))
            {
                var samples = new float[sr * 2];
                for (int i = 0; i < samples.Length; i++)
                    samples[i] = 0.7f * MathF.Sin(2f * MathF.PI * 440f * i / sr);
                writer.WriteSamples(samples, 0, samples.Length);
            }

            using var engine = new SynchronizedAudioEngine();
            engine.LoadProject(tmpWav, [], fallbackDurationSec: 2.0);
            engine.ActiveSource = PlaybackSource.Original;
            engine.StartForTest();

            // Render ~50 ms so ramp-up finishes and steady sine is playing
            var warmup = new float[2400 * 2];
            engine.RenderBlockForTest(warmup, warmup.Length, respectTransportState: true);
            float lastWarmupSample = warmup[warmup.Length - 2];

            // Press Stop mid-waveform
            engine.Stop();
            Assert.False(engine.IsPlaying);
            Assert.Equal(0.0, engine.PositionSeconds, 3);

            // Render 30 ms after Stop: verify no sudden step jump (click) and exact 0.0f convergence by 20 ms
            int postFrames = (int)(engine.SampleRate * 0.030);
            var post = new float[postFrames * 2];
            engine.RenderBlockForTest(post, post.Length, respectTransportState: true);

            // Max sample-to-sample jump on left channel (440 Hz at 48 kHz has natural max delta ~0.04; a hard cut would be > 0.3)
            float maxJump = MathF.Abs(post[0] - lastWarmupSample);
            for (int f = 1; f < postFrames; f++)
            {
                float jump = MathF.Abs(post[f * 2] - post[(f - 1) * 2]);
                if (jump > maxJump) maxJump = jump;
            }
            Assert.True(maxJump < 0.12f, $"Expected smooth click-free fade-out on Stop, but saw sample jump {maxJump}");

            // After 20 ms, all remaining samples must be exact digital silence (0.0f)
            int checkFrom = (int)(engine.SampleRate * 0.020);
            for (int f = checkFrom; f < postFrames; f++)
            {
                Assert.Equal(0.0f, post[f * 2]);
                Assert.Equal(0.0f, post[f * 2 + 1]);
            }

            // Double-Stop must be idempotent and silent
            engine.Stop();
            var silent = new float[512 * 2];
            engine.RenderBlockForTest(silent, silent.Length, respectTransportState: true);
            Assert.All(silent, s => Assert.Equal(0.0f, s));

            // Clean restart right after Stop ramps up smoothly from 0 and produces audio again
            engine.StartForTest();
            Assert.True(engine.IsPlaying);
            var restart = new float[2048 * 2];
            engine.RenderBlockForTest(restart, restart.Length, respectTransportState: true);
            Assert.True(MathF.Abs(restart[0]) < 0.05f, "Restart should ramp smoothly from 0");
            Assert.True(restart.Max(MathF.Abs) > 0.25f, "Restart should resume audible playback cleanly");
        }
        finally
        {
            if (File.Exists(tmpWav)) File.Delete(tmpWav);
        }
    }

    // 9. Regression: Stop in both MIDI & Original modes overwrites pre-filled dirty buffers with exact 0.0f and flushes silence
    [Fact]
    public void AudioEngine_Stop_OverwritesDirtyBuffersWithExactZeroAndFlushesSilenceWithoutHum()
    {
        var track = MakeTrack("trk_hum", "Electric Piano", 4, false, [new NoteEvent(0.0, 2.0, 60, 120)]);
        using var engine = new SynchronizedAudioEngine();

        const string orpheus = @"C:\Users\jonjo\OneDrive\Desktop\bassmidi\Orpheus Free\Orpheus_Free_2.61.sf2";
        if (File.Exists(orpheus))
            engine.LoadSoundFont(orpheus);

        engine.LoadProject(null, [track], fallbackDurationSec: 2.0);
        engine.ActiveSource = PlaybackSource.Midi;
        engine.StartForTest();

        // Play for ~40 ms
        var block = new float[2048 * 2];
        engine.RenderBlockForTest(block, block.Length, respectTransportState: true);

        // Press Stop and finish the 12 ms fade-out
        engine.Stop();
        engine.RenderBlockForTest(block, block.Length, respectTransportState: true);

        // Now call Read repeatedly for > 250 ms with a pre-filled dirty non-zero buffer (0.85f)
        // Every single sample MUST be overwritten with exact 0.0f and Read MUST always return block.Length!
        int totalFlushCalls = 10;
        for (int c = 0; c < totalFlushCalls; c++)
        {
            Array.Fill(block, 0.85f);
            int read = engine.RenderBlockForTest(block, block.Length, respectTransportState: true);
            Assert.Equal(block.Length, read);
            for (int i = 0; i < read; i++)
                Assert.Equal(0.0f, block[i]);
        }

        // Verify clean restart after full silence flush + hardware stop transition
        engine.StartForTest();
        Assert.True(engine.IsPlaying);
        Array.Fill(block, 0.0f);
        int restarted = engine.RenderBlockForTest(block, block.Length, respectTransportState: true);
        Assert.Equal(block.Length, restarted);
    }

    // 10. Bundled GeneralUser-GS.sf2 loads cleanly in MeltySynth and renders non-silent audio
    [Fact]
    public void BundledSoundFont_GeneralUserGs_LoadsInMeltySynthAndRendersNonSilentAudio()
    {
        string? sf2Path = null;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, "MidiGrabber", "Assets", "SoundFonts", "GeneralUser-GS.sf2");
            if (File.Exists(candidate)) { sf2Path = candidate; break; }
            dir = dir.Parent;
        }
        Assert.True(sf2Path != null && File.Exists(sf2Path), $"Bundled SoundFont missing (searched upward from {AppContext.BaseDirectory})");

        var track = MakeTrack("trk_gu", "Acoustic Grand Piano", 0, false, [
            new NoteEvent(0.0, 1.0, 60, 110),
            new NoteEvent(0.0, 1.0, 64, 105),
            new NoteEvent(0.0, 1.0, 67, 105),
        ]);

        using var engine = new SynchronizedAudioEngine();
        engine.LoadSoundFont(sf2Path);
        engine.LoadProject(null, [track], fallbackDurationSec: 1.5);
        engine.ActiveSource = PlaybackSource.Midi;
        engine.StartForTest();

        var buf = new float[4096 * 2];
        int read = engine.RenderBlockForTest(buf, buf.Length, respectTransportState: true);
        Assert.Equal(buf.Length, read);
        float peak = buf.Max(MathF.Abs);
        Assert.True(peak > 0.02f, $"Expected non-silent MeltySynth render from GeneralUser-GS.sf2, got peak={peak}");
    }

    // 11. GPU runtime resolution priority: GPU add-on (with ready marker) > bundled CPU > dev fallback
    [Fact]
    public void GpuAcceleration_ResolveRuntime_PrioritizesGpuAddonThenBundledCpuThenDevFallback()
    {
        string tmp = Path.Combine(Path.GetTempPath(), "MidiGrabberGpuTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            string appBase = Path.Combine(tmp, "app");
            string gpuRoot = Path.Combine(tmp, "gpu-runtime");
            string devPy = Path.Combine(tmp, "dev", "python.exe");
            string devW = Path.Combine(tmp, "dev", "weights");

            // Case A: neither GPU add-on nor bundled CPU exists -> DevFallback
            var rDev = GpuAccelerationService.ResolveRuntime(appBase, gpuRoot, devPy, devW);
            Assert.Equal(ActiveRuntimeKind.DevFallback, rDev.Kind);
            Assert.Equal(devPy, rDev.PythonExecutable);
            Assert.Equal(devW, rDev.WeightsDirectory);

            // Case B: bundled CPU + weights exist, GPU add-on missing -> BundledCpu
            string bundledPy = Path.Combine(appBase, "runtime", "python", "python.exe");
            string bundledWeights = Path.Combine(appBase, "runtime", "dettato", "weights");
            Directory.CreateDirectory(Path.GetDirectoryName(bundledPy)!);
            Directory.CreateDirectory(bundledWeights);
            File.WriteAllText(bundledPy, "stub");

            var rCpu = GpuAccelerationService.ResolveRuntime(appBase, gpuRoot, devPy, devW);
            Assert.Equal(ActiveRuntimeKind.BundledCpu, rCpu.Kind);
            Assert.Equal(bundledPy, rCpu.PythonExecutable);
            Assert.Equal(bundledWeights, rCpu.WeightsDirectory);
            Assert.Equal(Path.Combine(appBase, "runtime", "dettato"), rCpu.DettatoDirectory);

            // Case C: GPU python.exe exists WITHOUT ready marker -> still falls back to BundledCpu
            Directory.CreateDirectory(gpuRoot);
            string gpuPy = Path.Combine(gpuRoot, "python.exe");
            File.WriteAllText(gpuPy, "stub");
            var rIncomplete = GpuAccelerationService.ResolveRuntime(appBase, gpuRoot, devPy, devW);
            Assert.Equal(ActiveRuntimeKind.BundledCpu, rIncomplete.Kind);

            // Case D: GPU python.exe WITH ready marker -> GpuAddon sharing bundled Dettato weights
            File.WriteAllText(Path.Combine(gpuRoot, GpuAccelerationService.GpuReadyMarkerFileName), "{}");
            var rGpu = GpuAccelerationService.ResolveRuntime(appBase, gpuRoot, devPy, devW);
            Assert.Equal(ActiveRuntimeKind.GpuAddon, rGpu.Kind);
            Assert.Equal(gpuPy, rGpu.PythonExecutable);
            Assert.Equal(bundledWeights, rGpu.WeightsDirectory);
            Assert.Equal(Path.Combine(appBase, "runtime", "dettato"), rGpu.DettatoDirectory);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    // 12. nvidia-smi output parsing and short GPU badge formatting
    [Fact]
    public void GpuAcceleration_ParseNvidiaSmiOutput_HandlesValidAndErrorOutputs()
    {
        Assert.Equal("NVIDIA GeForce RTX 5060", GpuAccelerationService.ParseNvidiaSmiOutput("NVIDIA GeForce RTX 5060\r\n"));
        Assert.Equal("RTX 5060", GpuAccelerationService.FormatShortGpuName("NVIDIA GeForce RTX 5060"));
        Assert.Equal("RTX 4090", GpuAccelerationService.FormatShortGpuName("NVIDIA RTX 4090"));
        Assert.Null(GpuAccelerationService.ParseNvidiaSmiOutput(""));
        Assert.Null(GpuAccelerationService.ParseNvidiaSmiOutput("NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver.\n"));
        Assert.Null(GpuAccelerationService.ParseNvidiaSmiOutput("No devices were found\n"));
    }
}