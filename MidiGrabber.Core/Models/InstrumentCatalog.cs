namespace MidiGrabber.Core.Models;

public enum InstrumentFamily
{
    Drums,
    Bass,
    ElectricPiano,
    Guitar,
    Violin,
    Trumpet,
    Flute,
    AnalogSynth,
    Congas
}

public sealed record InstrumentPreset(
    int Program,
    bool IsDrum,
    string DisplayName,
    string Category,
    InstrumentFamily Family
)
{
    public string ComboLabel => IsDrum
        ? $"{Category} — {DisplayName} (Ch 10)"
        : $"{Category} — {DisplayName} (GM {Program + 1})";
}

public static class InstrumentCatalog
{
    private static readonly string[] GmNames =
    [
        // 0-7 Piano
        "Acoustic Grand Piano", "Bright Acoustic Piano", "Electric Grand Piano", "Honky-Tonk Piano",
        "Electric Piano 1 (Rhodes)", "Electric Piano 2 (Chorused)", "Harpsichord", "Clavinet",
        // 8-15 Chromatic Percussion
        "Celesta", "Glockenspiel", "Music Box", "Vibraphone",
        "Marimba", "Xylophone", "Tubular Bells", "Dulcimer",
        // 16-23 Organ
        "Drawbar Organ", "Percussive Organ", "Rock Organ", "Church Organ",
        "Reed Organ", "Accordion", "Harmonica", "Tango Accordion",
        // 24-31 Guitar
        "Acoustic Guitar (Nylon)", "Acoustic Guitar (Steel)", "Electric Guitar (Jazz)", "Electric Guitar (Clean)",
        "Electric Guitar (Muted)", "Overdriven Guitar", "Distortion Guitar", "Guitar Harmonics",
        // 32-39 Bass
        "Acoustic Bass", "Electric Bass (Finger)", "Electric Bass (Pick)", "Fretless Bass",
        "Slap Bass 1", "Slap Bass 2", "Synth Bass 1", "Synth Bass 2",
        // 40-47 Strings
        "Violin", "Viola", "Cello", "Contrabass",
        "Tremolo Strings", "Pizzicato Strings", "Orchestral Harp", "Timpani",
        // 48-55 Ensemble
        "String Ensemble 1", "String Ensemble 2", "Synth Strings 1", "Synth Strings 2",
        "Choir Aahs", "Voice Oohs", "Synth Voice", "Orchestra Hit",
        // 56-63 Brass
        "Trumpet", "Trombone", "Tuba", "Muted Trumpet",
        "French Horn", "Brass Section", "Synth Brass 1", "Synth Brass 2",
        // 64-71 Reed
        "Soprano Sax", "Alto Sax", "Tenor Sax", "Baritone Sax",
        "Oboe", "English Horn", "Bassoon", "Clarinet",
        // 72-79 Pipe
        "Piccolo", "Flute", "Recorder", "Pan Flute",
        "Blown Bottle", "Shakuhachi", "Whistle", "Ocarina",
        // 80-87 Synth Lead
        "Synth Lead 1 (Square)", "Synth Lead 2 (Sawtooth)", "Synth Lead 3 (Calliope)", "Synth Lead 4 (Chiff)",
        "Synth Lead 5 (Charang)", "Synth Lead 6 (Voice)", "Synth Lead 7 (Fifths)", "Synth Lead 8 (Bass + Lead)",
        // 88-95 Synth Pad
        "Synth Pad 1 (New Age)", "Synth Pad 2 (Warm)", "Synth Pad 3 (Polysynth)", "Synth Pad 4 (Choir)",
        "Synth Pad 5 (Bowed)", "Synth Pad 6 (Metallic)", "Synth Pad 7 (Halo)", "Synth Pad 8 (Sweep)",
        // 96-103 Synth Effects
        "FX 1 (Rain)", "FX 2 (Soundtrack)", "FX 3 (Crystal)", "FX 4 (Atmosphere)",
        "FX 5 (Brightness)", "FX 6 (Goblins)", "FX 7 (Echoes)", "FX 8 (Sci-Fi)",
        // 104-111 Ethnic
        "Sitar", "Banjo", "Shamisen", "Koto",
        "Kalimba", "Bagpipe", "Fiddle", "Shanai",
        // 112-119 Percussive
        "Tinkle Bell", "Agogo", "Steel Drums", "Woodblock",
        "Taiko Drum", "Melodic Tom", "Synth Drum", "Reverse Cymbal",
        // 120-127 Sound Effects
        "Guitar Fret Noise", "Breath Noise", "Seashore", "Bird Tweet",
        "Telephone Ring", "Helicopter", "Applause", "Gunshot"
    ];

    public static IReadOnlyList<InstrumentPreset> AllPresets { get; } = BuildAllPresets();
    public static IReadOnlyList<InstrumentPreset> MelodicPresets { get; } = AllPresets.Where(p => !p.IsDrum).ToList();
    public static InstrumentPreset DrumKitPreset { get; } = AllPresets.First(p => p.IsDrum);

    private static List<InstrumentPreset> BuildAllPresets()
    {
        var list = new List<InstrumentPreset>(129)
        {
            new InstrumentPreset(0, true, "Standard Drum Kit", "Drums", InstrumentFamily.Drums)
        };

        for (int p = 0; p < 128; p++)
        {
            var fam = GetFamily(p, isDrum: false);
            var cat = GetCategoryLabel(fam);
            list.Add(new InstrumentPreset(p, false, GmNames[p], cat, fam));
        }

        // Order cleanly by family group so the plain-English dropdown is easy to scan
        var familyOrder = new Dictionary<InstrumentFamily, int>
        {
            [InstrumentFamily.Drums] = 0,
            [InstrumentFamily.Bass] = 1,
            [InstrumentFamily.ElectricPiano] = 2,
            [InstrumentFamily.Guitar] = 3,
            [InstrumentFamily.Violin] = 4,
            [InstrumentFamily.Trumpet] = 5,
            [InstrumentFamily.Flute] = 6,
            [InstrumentFamily.AnalogSynth] = 7,
            [InstrumentFamily.Congas] = 8
        };

        return list
            .OrderBy(p => familyOrder[p.Family])
            .ThenBy(p => p.Program)
            .ToList();
    }

    public static string GetGmName(int program, bool isDrum)
    {
        if (isDrum) return "Standard Drum Kit";
        return GmNames[Math.Clamp(program, 0, 127)];
    }

    public static InstrumentPreset FindPreset(int program, bool isDrum)
    {
        if (isDrum) return DrumKitPreset;
        int clamped = Math.Clamp(program, 0, 127);
        return AllPresets.First(p => !p.IsDrum && p.Program == clamped);
    }

    public static InstrumentFamily GetFamily(int program, bool isDrum)
    {
        if (isDrum) return InstrumentFamily.Drums;
        return program switch
        {
            >= 32 and <= 39 => InstrumentFamily.Bass,
            >= 0 and <= 7 => InstrumentFamily.ElectricPiano,
            >= 16 and <= 23 => InstrumentFamily.ElectricPiano,
            >= 24 and <= 31 => InstrumentFamily.Guitar,
            >= 104 and <= 107 => InstrumentFamily.Guitar,
            >= 40 and <= 46 => InstrumentFamily.Violin,
            >= 48 and <= 55 => InstrumentFamily.Violin,
            110 => InstrumentFamily.Violin,
            >= 56 and <= 63 => InstrumentFamily.Trumpet,
            >= 64 and <= 79 => InstrumentFamily.Flute,
            109 or 111 => InstrumentFamily.Flute,
            >= 80 and <= 103 => InstrumentFamily.AnalogSynth,
            47 => InstrumentFamily.Congas,
            >= 8 and <= 15 => InstrumentFamily.Congas,
            108 => InstrumentFamily.Congas,
            >= 112 and <= 127 => InstrumentFamily.Congas,
            _ => InstrumentFamily.ElectricPiano
        };
    }

    public static string GetCategoryLabel(InstrumentFamily family) => family switch
    {
        InstrumentFamily.Drums => "Drums",
        InstrumentFamily.Bass => "Bass",
        InstrumentFamily.ElectricPiano => "Electric Piano / Keys",
        InstrumentFamily.Guitar => "Guitar",
        InstrumentFamily.Violin => "Strings / Violin",
        InstrumentFamily.Trumpet => "Brass / Trumpet",
        InstrumentFamily.Flute => "Woodwinds / Flute",
        InstrumentFamily.AnalogSynth => "Synth",
        InstrumentFamily.Congas => "Percussion / Congas",
        _ => "Keys"
    };

    /// <summary>
    /// Exact filename stem under Assets\Instruments\&lt;stem&gt;.png so John's sprite sheet slices drop right in.
    /// </summary>
    public static string GetAssetFileName(InstrumentFamily family) => family switch
    {
        InstrumentFamily.Drums => "drums.png",
        InstrumentFamily.Bass => "bass.png",
        InstrumentFamily.ElectricPiano => "electric_piano.png",
        InstrumentFamily.Guitar => "guitar.png",
        InstrumentFamily.Violin => "violin.png",
        InstrumentFamily.Trumpet => "trumpet.png",
        InstrumentFamily.Flute => "flute.png",
        InstrumentFamily.AnalogSynth => "analog_synth.png",
        InstrumentFamily.Congas => "congas.png",
        _ => "electric_piano.png"
    };

    /// <summary>
    /// Color-coded MIDI note preview hex color per instrument family.
    /// </summary>
    public static string GetPreviewColorHex(InstrumentFamily family) => family switch
    {
        InstrumentFamily.Drums => "#E59A38",        // Warm amber
        InstrumentFamily.Bass => "#2CC4B3",         // Studio teal
        InstrumentFamily.ElectricPiano => "#A78BFA",// Soft lavender (matches mockup)
        InstrumentFamily.Guitar => "#F0B43C",       // Warm gold (matches mockup)
        InstrumentFamily.Violin => "#C77DFF",       // Soft violet
        InstrumentFamily.Trumpet => "#F2C94C",      // Brass gold
        InstrumentFamily.Flute => "#7ED99A",        // Mint green
        InstrumentFamily.AnalogSynth => "#FF6B9D",  // Analog rose
        InstrumentFamily.Congas => "#D98E4E",       // Conga ochre
        _ => "#2CC4B3"
    };
}
