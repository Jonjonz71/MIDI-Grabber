using System.Text;
using MidiGrabber.Core.Models;

namespace MidiGrabber.Core.Services;

public sealed record ParsedMidiTrack(
    string Name,
    int Channel,
    int Program,
    bool IsDrum,
    IReadOnlyList<NoteEvent> Notes
);

public sealed record ParsedMidiFile(
    int Format,
    int Ppq,
    double Bpm,
    IReadOnlyList<ParsedMidiTrack> Tracks
);

public static class SmfMidiReader
{
    public static ParsedMidiFile Parse(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        if (ReadAscii(ms, 4) != "MThd")
            throw new InvalidDataException("Missing MThd header.");

        uint headerLen = ReadUInt32BE(ms);
        ushort format = ReadUInt16BE(ms);
        ushort trackCount = ReadUInt16BE(ms);
        ushort ppq = ReadUInt16BE(ms);
        if (headerLen > 6)
            ms.Position += (headerLen - 6);

        double bpm = 120.0;
        var parsedTracks = new List<ParsedMidiTrack>();

        for (int t = 0; t < trackCount; t++)
        {
            if (ReadAscii(ms, 4) != "MTrk")
                throw new InvalidDataException($"Missing MTrk header at track {t}.");
            uint chunkLen = ReadUInt32BE(ms);
            long endPos = ms.Position + chunkLen;

            string trackName = $"Track {t}";
            int channel = -1;
            int program = 0;
            long absTick = 0;
            byte runningStatus = 0;

            var activeNotes = new Dictionary<(int Ch, int Pitch), Queue<(long StartTick, int Velocity)>>();
            var completedRaw = new List<(long StartTick, long EndTick, int Pitch, int Velocity)>();

            while (ms.Position < endPos)
            {
                long delta = ReadVlq(ms);
                absTick += delta;

                int peek = ms.ReadByte();
                if (peek < 0) break;
                byte status;
                if ((peek & 0x80) != 0)
                {
                    status = (byte)peek;
                    if (status < 0xF0) runningStatus = status;
                }
                else
                {
                    status = runningStatus;
                    ms.Position--;
                }

                if (status == 0xFF)
                {
                    int metaType = ms.ReadByte();
                    long len = ReadVlq(ms);
                    byte[] data = ReadExact(ms, (int)len);
                    if (metaType == 0x03)
                    {
                        trackName = Encoding.UTF8.GetString(data);
                    }
                    else if (metaType == 0x51 && data.Length == 3)
                    {
                        int mpqn = (data[0] << 16) | (data[1] << 8) | data[2];
                        bpm = TimingConverter.MicrosecondsPerQuarterToBpm(mpqn);
                    }
                    else if (metaType == 0x2F)
                    {
                        break;
                    }
                }
                else if (status == 0xF0 || status == 0xF7)
                {
                    long len = ReadVlq(ms);
                    ms.Position += len;
                }
                else
                {
                    int cmd = status & 0xF0;
                    int ch = status & 0x0F;
                    if (channel < 0) channel = ch;

                    if (cmd == 0xC0 || cmd == 0xD0)
                    {
                        int d1 = ms.ReadByte();
                        if (cmd == 0xC0) program = d1;
                    }
                    else
                    {
                        int d1 = ms.ReadByte();
                        int d2 = ms.ReadByte();
                        if (cmd == 0x90 && d2 > 0)
                        {
                            var key = (ch, d1);
                            if (!activeNotes.TryGetValue(key, out var q))
                            {
                                q = new Queue<(long, int)>();
                                activeNotes[key] = q;
                            }
                            q.Enqueue((absTick, d2));
                        }
                        else if (cmd == 0x80 || (cmd == 0x90 && d2 == 0))
                        {
                            var key = (ch, d1);
                            if (activeNotes.TryGetValue(key, out var q) && q.Count > 0)
                            {
                                var (st, vel) = q.Dequeue();
                                completedRaw.Add((st, absTick, d1, vel));
                            }
                        }
                    }
                }
            }

            ms.Position = endPos;

            if (completedRaw.Count > 0 || channel >= 0)
            {
                var notes = completedRaw
                    .OrderBy(n => n.StartTick)
                    .ThenBy(n => n.Pitch)
                    .Select(n => new NoteEvent(
                        TimingConverter.TicksToSeconds(n.StartTick, bpm, ppq),
                        TimingConverter.TicksToSeconds(n.EndTick, bpm, ppq),
                        n.Pitch,
                        n.Velocity))
                    .ToList();

                int resolvedChannel = channel >= 0 ? channel : 0;
                parsedTracks.Add(new ParsedMidiTrack(
                    trackName,
                    resolvedChannel,
                    program,
                    resolvedChannel == SmfMidiWriter.DrumChannel,
                    notes));
            }
        }

        return new ParsedMidiFile(format, ppq, bpm, parsedTracks);
    }

    private static string ReadAscii(Stream s, int count) => Encoding.ASCII.GetString(ReadExact(s, count));

    private static byte[] ReadExact(Stream s, int count)
    {
        var buf = new byte[count];
        int read = 0;
        while (read < count)
        {
            int n = s.Read(buf, read, count - read);
            if (n <= 0) throw new EndOfStreamException();
            read += n;
        }
        return buf;
    }

    private static ushort ReadUInt16BE(Stream s)
    {
        var b = ReadExact(s, 2);
        return (ushort)((b[0] << 8) | b[1]);
    }

    private static uint ReadUInt32BE(Stream s)
    {
        var b = ReadExact(s, 4);
        return ((uint)b[0] << 24) | ((uint)b[1] << 16) | ((uint)b[2] << 8) | b[3];
    }

    private static long ReadVlq(Stream s)
    {
        long value = 0;
        while (true)
        {
            int b = s.ReadByte();
            if (b < 0) throw new EndOfStreamException();
            value = (value << 7) | (uint)(b & 0x7F);
            if ((b & 0x80) == 0) break;
        }
        return value;
    }
}
