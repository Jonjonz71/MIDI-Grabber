using System.Text;
using MidiGrabber.Core.Models;

namespace MidiGrabber.Core.Services;

public sealed record MidiExportOptions(
    double Bpm = 120.0,
    double FirstBeatOffsetSec = 0.0,
    bool WritePreviewInstrumentChoices = false,
    int Ppq = TimingConverter.DefaultPpq,
    string SequenceName = "MIDI Grabber"
);

public sealed record ChannelAssignmentResult(
    IReadOnlyDictionary<string, int> ChannelByTrackId,
    bool ExceededMelodicChannelLimit,
    int MelodicTrackCount,
    string? WarningMessage
);

public static class SmfMidiWriter
{
    public const int DrumChannel = 9; // 0-based channel 9 = MIDI Channel 10
    private static readonly int[] MelodicChannels = [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15];

    public static ChannelAssignmentResult AssignChannels(IEnumerable<MidiTrackModel> tracks)
    {
        var map = new Dictionary<string, int>();
        int melodicCount = 0;

        foreach (var t in tracks)
        {
            if (t.IsDrum)
            {
                map[t.TrackId] = DrumChannel;
            }
            else
            {
                int ch = MelodicChannels[melodicCount % MelodicChannels.Length];
                map[t.TrackId] = ch;
                melodicCount++;
            }
        }

        bool exceeded = melodicCount > MelodicChannels.Length;
        string? warning = exceeded
            ? $"You selected {melodicCount} melodic tracks, which exceeds the 15 melodic channels available in a single Standard MIDI File (channel 10 is reserved for drums). Consider exporting separate files so every instrument keeps its own channel."
            : null;

        return new ChannelAssignmentResult(map, exceeded, melodicCount, warning);
    }

    public static byte[] BuildSingleTrackBytes(MidiTrackModel track, MidiExportOptions options)
        => BuildCombinedBytes([track], options);

    public static byte[] BuildDrumLaneBytes(MidiTrackModel drumTrack, DrumLaneModel lane, MidiExportOptions options)
    {
        var synthetic = new MidiTrackModel
        {
            TrackId = $"{drumTrack.TrackId}_{lane.Kind}",
            DisplayName = $"{drumTrack.DisplayName} - {lane.Name}",
            DetectedInstrumentName = drumTrack.DetectedInstrumentName,
            DetectedProgram = 0,
            PreviewProgram = 0,
            IsDrum = true,
            Notes = lane.Notes
        };
        return BuildCombinedBytes([synthetic], options);
    }

    public static byte[] BuildCombinedBytes(IReadOnlyList<MidiTrackModel> tracks, MidiExportOptions options)
    {
        int ppq = options.Ppq > 0 ? options.Ppq : TimingConverter.DefaultPpq;
        double bpm = Math.Clamp(options.Bpm, 20.0, 300.0);
        var assignment = AssignChannels(tracks);

        var trackChunks = new List<byte[]>(tracks.Count + 1)
        {
            BuildTempoTrackChunk(options.SequenceName, bpm)
        };

        foreach (var track in tracks)
        {
            int channel = assignment.ChannelByTrackId[track.TrackId];
            int program = track.GetExportProgram(options.WritePreviewInstrumentChoices);
            trackChunks.Add(BuildInstrumentTrackChunk(track.DisplayName, channel, program, track.IsDrum, track.Notes, bpm, ppq, options.FirstBeatOffsetSec));
        }

        using var ms = new MemoryStream();
        // MThd header: format 1, trackCount, ppq
        WriteAscii(ms, "MThd");
        WriteUInt32BE(ms, 6);
        WriteUInt16BE(ms, 1); // SMF Type 1
        WriteUInt16BE(ms, (ushort)trackChunks.Count);
        WriteUInt16BE(ms, (ushort)ppq);

        foreach (var chunk in trackChunks)
        {
            WriteAscii(ms, "MTrk");
            WriteUInt32BE(ms, (uint)chunk.Length);
            ms.Write(chunk, 0, chunk.Length);
        }

        return ms.ToArray();
    }

    public static void ExportCombined(string outputPath, IReadOnlyList<MidiTrackModel> tracks, MidiExportOptions options)
    {
        var dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllBytes(outputPath, BuildCombinedBytes(tracks, options));
    }

    public static IReadOnlyList<string> ExportSeparate(
        string outputDirectory,
        string baseSongName,
        IReadOnlyList<MidiTrackModel> tracks,
        MidiExportOptions options)
    {
        Directory.CreateDirectory(outputDirectory);
        var pathMap = FileNameHelper.BuildUniqueFilePaths(
            outputDirectory,
            baseSongName,
            tracks.Select(t => (t.TrackId, t.DisplayName)));

        var written = new List<string>(tracks.Count);
        foreach (var track in tracks)
        {
            string dst = pathMap[track.TrackId];
            File.WriteAllBytes(dst, BuildSingleTrackBytes(track, options));
            written.Add(dst);
        }
        return written;
    }

    private static byte[] BuildTempoTrackChunk(string sequenceName, double bpm)
    {
        using var ms = new MemoryStream();

        // Sequence/Track name
        WriteMetaText(ms, 0, 0x03, sequenceName);

        // Set Tempo (FF 51 03 tt tt tt)
        int mpqn = TimingConverter.BpmToMicrosecondsPerQuarter(bpm);
        WriteVlq(ms, 0);
        ms.WriteByte(0xFF);
        ms.WriteByte(0x51);
        ms.WriteByte(0x03);
        ms.WriteByte((byte)((mpqn >> 16) & 0xFF));
        ms.WriteByte((byte)((mpqn >> 8) & 0xFF));
        ms.WriteByte((byte)(mpqn & 0xFF));

        // 4/4 Time Signature (FF 58 04 04 02 18 08)
        WriteVlq(ms, 0);
        ms.WriteByte(0xFF);
        ms.WriteByte(0x58);
        ms.WriteByte(0x04);
        ms.WriteByte(0x04);
        ms.WriteByte(0x02);
        ms.WriteByte(0x18);
        ms.WriteByte(0x08);

        // End of Track
        WriteEndOfTrack(ms, 0);
        return ms.ToArray();
    }

    private readonly record struct RawMidiEvent(long Tick, int Priority, byte[] Data);

    private static byte[] BuildInstrumentTrackChunk(
        string trackName,
        int channel,
        int program,
        bool isDrum,
        IReadOnlyList<NoteEvent> notes,
        double bpm,
        int ppq,
        double firstBeatOffsetSec)
    {
        using var ms = new MemoryStream();

        WriteMetaText(ms, 0, 0x03, trackName);

        // Program change at tick 0 (for melodic tracks; for drums GM standard kit is program 0 on channel 10)
        int ch = Math.Clamp(channel, 0, 15);
        int prog = isDrum ? 0 : Math.Clamp(program, 0, 127);
        WriteVlq(ms, 0);
        ms.WriteByte((byte)(0xC0 | ch));
        ms.WriteByte((byte)prog);

        var events = new List<RawMidiEvent>(notes.Count * 2);
        foreach (var note in notes)
        {
            long startTick = TimingConverter.SecondsToTicks(note.OnsetSec, bpm, ppq, firstBeatOffsetSec);
            long endTick = TimingConverter.SecondsToTicks(note.OffsetSec, bpm, ppq, firstBeatOffsetSec);
            if (endTick <= startTick)
                endTick = startTick + 1;

            byte pitch = (byte)Math.Clamp(note.Pitch, 0, 127);
            byte vel = (byte)Math.Clamp(note.Velocity, 1, 127);

            // Priority 0 for NoteOff, 1 for NoteOn at identical ticks so re-attacks never get choked
            events.Add(new RawMidiEvent(startTick, 1, [(byte)(0x90 | ch), pitch, vel]));
            events.Add(new RawMidiEvent(endTick, 0, [(byte)(0x80 | ch), pitch, 0]));
        }

        events.Sort((a, b) =>
        {
            int cmp = a.Tick.CompareTo(b.Tick);
            if (cmp != 0) return cmp;
            cmp = a.Priority.CompareTo(b.Priority);
            if (cmp != 0) return cmp;
            return a.Data[1].CompareTo(b.Data[1]);
        });

        long prevTick = 0;
        foreach (var ev in events)
        {
            long delta = Math.Max(0, ev.Tick - prevTick);
            WriteVlq(ms, delta);
            ms.Write(ev.Data, 0, ev.Data.Length);
            prevTick = ev.Tick;
        }

        WriteEndOfTrack(ms, 0);
        return ms.ToArray();
    }

    private static void WriteMetaText(Stream s, long delta, byte metaType, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text ?? string.Empty);
        WriteVlq(s, delta);
        s.WriteByte(0xFF);
        s.WriteByte(metaType);
        WriteVlq(s, bytes.Length);
        s.Write(bytes, 0, bytes.Length);
    }

    private static void WriteEndOfTrack(Stream s, long delta)
    {
        WriteVlq(s, delta);
        s.WriteByte(0xFF);
        s.WriteByte(0x2F);
        s.WriteByte(0x00);
    }

    private static void WriteVlq(Stream s, long value)
    {
        ulong v = (ulong)Math.Max(0, value);
        Span<byte> buf = stackalloc byte[10];
        int count = 0;
        buf[count++] = (byte)(v & 0x7F);
        v >>= 7;
        while (v > 0)
        {
            buf[count++] = (byte)((v & 0x7F) | 0x80);
            v >>= 7;
        }
        for (int i = count - 1; i >= 0; i--)
            s.WriteByte(buf[i]);
    }

    private static void WriteAscii(Stream s, string text)
    {
        var b = Encoding.ASCII.GetBytes(text);
        s.Write(b, 0, b.Length);
    }

    private static void WriteUInt16BE(Stream s, ushort val)
    {
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)(val & 0xFF));
    }

    private static void WriteUInt32BE(Stream s, uint val)
    {
        s.WriteByte((byte)((val >> 24) & 0xFF));
        s.WriteByte((byte)((val >> 16) & 0xFF));
        s.WriteByte((byte)((val >> 8) & 0xFF));
        s.WriteByte((byte)(val & 0xFF));
    }
}
