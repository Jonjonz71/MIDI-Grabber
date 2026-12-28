namespace MidiGrabber.Core.Models;

public enum DrumLaneKind
{
    Kick,
    Snare,
    Hats,
    Other
}

public sealed class DrumLaneModel
{
    public required DrumLaneKind Kind { get; init; }
    public required string Name { get; init; }
    public required IReadOnlyList<NoteEvent> Notes { get; init; }
    public bool IsSelectedForExport { get; set; } = true;

    public static DrumLaneKind ClassifyPitch(int pitch) => pitch switch
    {
        35 or 36 => DrumLaneKind.Kick,
        37 or 38 or 39 or 40 => DrumLaneKind.Snare,
        42 or 44 or 46 => DrumLaneKind.Hats,
        _ => DrumLaneKind.Other
    };

    /// <summary>
    /// Splits a drum track into Kick, Snare, Hats, and Other lanes while preserving
    /// every single hit's exact GM pitch, velocity, onset, offset, and all unmapped hits.
    /// </summary>
    public static IReadOnlyList<DrumLaneModel> Split(IReadOnlyList<NoteEvent> allDrumNotes)
    {
        var kick = new List<NoteEvent>();
        var snare = new List<NoteEvent>();
        var hats = new List<NoteEvent>();
        var other = new List<NoteEvent>();

        foreach (var note in allDrumNotes)
        {
            switch (ClassifyPitch(note.Pitch))
            {
                case DrumLaneKind.Kick: kick.Add(note); break;
                case DrumLaneKind.Snare: snare.Add(note); break;
                case DrumLaneKind.Hats: hats.Add(note); break;
                default: other.Add(note); break;
            }
        }

        return
        [
            new DrumLaneModel { Kind = DrumLaneKind.Kick, Name = "Kick", Notes = kick },
            new DrumLaneModel { Kind = DrumLaneKind.Snare, Name = "Snare", Notes = snare },
            new DrumLaneModel { Kind = DrumLaneKind.Hats, Name = "Hats", Notes = hats },
            new DrumLaneModel { Kind = DrumLaneKind.Other, Name = "Other", Notes = other },
        ];
    }
}
