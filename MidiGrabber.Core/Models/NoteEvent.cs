namespace MidiGrabber.Core.Models;

/// <summary>
/// Immutable source note in seconds as produced by Dettato.
/// Never mutated by BPM changes, preview changes, or exports.
/// </summary>
public readonly record struct NoteEvent(
    double OnsetSec,
    double OffsetSec,
    int Pitch,
    int Velocity
);
