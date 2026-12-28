using System.Diagnostics;
using System.Text.Json;
using MidiGrabber.Core.Models;

namespace MidiGrabber.Core.Services;

public sealed class DettatoWorkerException : Exception
{
    public string Code { get; }
    public bool Retryable { get; }

    public DettatoWorkerException(string code, string message, bool retryable)
        : base(message)
    {
        Code = code;
        Retryable = retryable;
    }
}

public sealed class DettatoWorkerClient
{
    public const string DefaultPythonPath = @"C:\Users\jonjo\Dev\dettato\venv\Scripts\python.exe";
    public const string DefaultWeightsPath = @"C:\Users\jonjo\Dev\dettato\weights";

    private readonly string? _explicitPythonExecutable;
    private readonly string? _explicitWeightsDirectory;

    public string PythonExecutable => !string.IsNullOrWhiteSpace(_explicitPythonExecutable)
        ? _explicitPythonExecutable
        : GpuAccelerationService.ResolveRuntime().PythonExecutable;
    public string WorkerScriptPath { get; }
    public string WeightsDirectory => !string.IsNullOrWhiteSpace(_explicitWeightsDirectory)
        ? _explicitWeightsDirectory
        : GpuAccelerationService.ResolveRuntime().WeightsDirectory;

    public DettatoWorkerClient(
        string? pythonExecutable = null,
        string? workerScriptPath = null,
        string? weightsDirectory = null)
    {
        _explicitPythonExecutable = string.IsNullOrWhiteSpace(pythonExecutable) ? null : pythonExecutable;
        _explicitWeightsDirectory = string.IsNullOrWhiteSpace(weightsDirectory) ? null : weightsDirectory;
        WorkerScriptPath = !string.IsNullOrWhiteSpace(workerScriptPath)
            ? workerScriptPath
            : ResolveDefaultWorkerScript();
    }

    private static string ResolveDefaultWorkerScript()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "worker", "dettato_worker.py"),
            Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "worker", "dettato_worker.py"),
            @"C:\Users\jonjo\Dev\MidiGrabber\worker\dettato_worker.py"
        };
        foreach (var c in candidates)
        {
            var full = Path.GetFullPath(c);
            if (File.Exists(full)) return full;
        }
        return candidates[0];
    }

    public async Task<TranscriptionResult> TranscribeAsync(
        string audioFilePath,
        string device = "auto",
        IProgress<WorkerProgressEvent>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(PythonExecutable))
            throw new DettatoWorkerException("missing_python", $"Dettato Python venv not found at {PythonExecutable}", retryable: false);
        if (!File.Exists(WorkerScriptPath))
            throw new DettatoWorkerException("missing_worker", $"Worker script not found at {WorkerScriptPath}", retryable: false);

        string jobId = Guid.NewGuid().ToString("N")[..10];
        var psi = new ProcessStartInfo
        {
            FileName = PythonExecutable,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(WorkerScriptPath);
        psi.ArgumentList.Add("--input");
        psi.ArgumentList.Add(audioFilePath);
        psi.ArgumentList.Add("--job-id");
        psi.ArgumentList.Add(jobId);
        psi.ArgumentList.Add("--device");
        psi.ArgumentList.Add(device);
        psi.ArgumentList.Add("--weights");
        psi.ArgumentList.Add(WeightsDirectory);
        string bundledDettatoDir = Path.Combine(AppContext.BaseDirectory, "runtime", "dettato");
        if (Directory.Exists(bundledDettatoDir))
        {
            psi.Environment["DETTATO_DIR"] = bundledDettatoDir;
            psi.Environment["PYTHONNOUSERSITE"] = "1";
        }

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var stderrLines = new List<string>();
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                lock (stderrLines) stderrLines.Add(e.Data);
            }
        };

        if (!proc.Start())
            throw new DettatoWorkerException("start_failed", "Failed to start Dettato worker process.", retryable: true);

        proc.BeginErrorReadLine();

        using var reg = cancellationToken.Register(() =>
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { /* ignore race on exit */ }
        });

        TranscriptionResult? finalResult = null;
        WorkerErrorEvent? workerError = null;

        try
        {
            while (true)
            {
                string? line = await proc.StandardOutput.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                string? type = root.TryGetProperty("type", out var tProp) ? tProp.GetString() : null;

                if (type == "progress")
                {
                    string stage = root.GetProperty("stage").GetString() ?? "";
                    string msg = root.GetProperty("message").GetString() ?? "";
                    double? pct = root.TryGetProperty("progress", out var pProp) && pProp.ValueKind == JsonValueKind.Number
                        ? pProp.GetDouble()
                        : null;
                    progress?.Report(new WorkerProgressEvent(jobId, stage, msg, pct));
                }
                else if (type == "error")
                {
                    string code = root.GetProperty("code").GetString() ?? "worker_error";
                    string msg = root.GetProperty("message").GetString() ?? "Unknown worker error";
                    bool retry = root.TryGetProperty("retryable", out var rProp) && rProp.GetBoolean();
                    workerError = new WorkerErrorEvent(jobId, code, msg, retry);
                }
                else if (type == "result")
                {
                    finalResult = ParseResult(root);
                }
            }

            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                    proc.Kill(entireProcessTree: true);
            }
            catch { }
            throw;
        }

        if (workerError != null)
            throw new DettatoWorkerException(workerError.Code, workerError.Message, workerError.Retryable);

        if (finalResult != null)
            return finalResult;

        string errDetail;
        lock (stderrLines)
            errDetail = string.Join(Environment.NewLine, stderrLines.TakeLast(15));

        throw new DettatoWorkerException(
            "no_result",
            $"Worker exited with code {proc.ExitCode} without returning a result. {errDetail}".Trim(),
            retryable: true);
    }

    private static TranscriptionResult ParseResult(JsonElement root)
    {
        string jobId = root.GetProperty("job_id").GetString() ?? "";
        string source = root.GetProperty("source").GetString() ?? "";
        string deviceUsed = root.GetProperty("device_used").GetString() ?? "cpu";
        bool fellBack = root.TryGetProperty("fell_back_to_cpu", out var fb) && fb.GetBoolean();
        double duration = root.GetProperty("duration_sec").GetDouble();
        int sampleRate = root.GetProperty("sample_rate").GetInt32();
        double bpm = root.GetProperty("estimated_bpm").GetDouble();

        var peaks = root.GetProperty("waveform_peaks")
            .EnumerateArray()
            .Select(e => (float)e.GetDouble())
            .ToArray();

        var tracks = new List<MidiTrackModel>();
        foreach (var tEl in root.GetProperty("tracks").EnumerateArray())
        {
            string id = tEl.GetProperty("track_id").GetString() ?? Guid.NewGuid().ToString("N");
            string name = tEl.GetProperty("name").GetString() ?? "Track";
            int prog = tEl.GetProperty("detected_program").GetInt32();
            bool isDrum = tEl.GetProperty("is_drum").GetBoolean();

            var notes = new List<NoteEvent>();
            foreach (var nEl in tEl.GetProperty("notes").EnumerateArray())
            {
                notes.Add(new NoteEvent(
                    nEl.GetProperty("onset_sec").GetDouble(),
                    nEl.GetProperty("offset_sec").GetDouble(),
                    nEl.GetProperty("pitch").GetInt32(),
                    nEl.GetProperty("velocity").GetInt32()));
            }

            var lanes = isDrum ? DrumLaneModel.Split(notes) : [];
            tracks.Add(new MidiTrackModel
            {
                TrackId = id,
                DisplayName = name,
                DetectedInstrumentName = name,
                DetectedProgram = prog,
                PreviewProgram = prog,
                IsDrum = isDrum,
                Notes = notes,
                DrumLanes = lanes,
                IsSelectedForExport = true,
                IsMuted = false,
                IsSoloed = false,
                Volume = 0.85f
            });
        }

        return new TranscriptionResult
        {
            JobId = jobId,
            SourcePath = source,
            DeviceUsed = deviceUsed,
            FellBackToCpu = fellBack,
            DurationSec = duration,
            SampleRate = sampleRate,
            EstimatedBpm = bpm,
            WaveformPeaks = peaks,
            Tracks = tracks
        };
    }
}
