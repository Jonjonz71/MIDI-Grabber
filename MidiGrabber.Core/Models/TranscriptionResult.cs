namespace MidiGrabber.Core.Models;

public sealed class TranscriptionResult
{
    public required string JobId { get; init; }
    public required string SourcePath { get; init; }
    public required string DeviceUsed { get; init; }
    public required bool FellBackToCpu { get; init; }
    public required double DurationSec { get; init; }
    public required int SampleRate { get; init; }
    public required double EstimatedBpm { get; init; }
    public required float[] WaveformPeaks { get; init; }
    public required IReadOnlyList<MidiTrackModel> Tracks { get; init; }
}

public sealed record WorkerProgressEvent(
    string JobId,
    string Stage,
    string Message,
    double? Progress
);

public sealed record WorkerErrorEvent(
    string JobId,
    string Code,
    string Message,
    bool Retryable
);
