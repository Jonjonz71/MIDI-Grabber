using System.Text;

namespace MidiGrabber.Core.Services;

public static class FileNameHelper
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars()
        .Concat([':', '*', '?', '"', '<', '>', '|', '/', '\\'])
        .Distinct()
        .ToArray();

    public static string Sanitize(string raw, string fallback = "Track")
    {
        if (string.IsNullOrWhiteSpace(raw))
            return fallback;

        var sb = new StringBuilder(raw.Length);
        foreach (char c in raw.Trim())
        {
            sb.Append(InvalidChars.Contains(c) ? '_' : c);
        }
        var cleaned = sb.ToString().Trim().TrimEnd('.');
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    /// <summary>
    /// Generates collision-safe filenames for separate MIDI exports, even when multiple
    /// tracks share the exact same display name.
    /// </summary>
    public static Dictionary<string, string> BuildUniqueFilePaths(
        string outputDirectory,
        string baseSongName,
        IEnumerable<(string StableId, string DisplayName)> items)
    {
        string safeSong = Sanitize(baseSongName, "MidiGrabber");
        var list = items.ToList();
        var nameCounts = list
            .GroupBy(i => Sanitize(i.DisplayName, "Track"), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

        var seenPerName = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new Dictionary<string, string>();

        foreach (var (stableId, displayName) in list)
        {
            string safeTrack = Sanitize(displayName, "Track");
            seenPerName.TryGetValue(safeTrack, out int idx);
            idx++;
            seenPerName[safeTrack] = idx;

            string candidateName = nameCounts[safeTrack] > 1
                ? $"{safeSong} - {safeTrack} ({idx}).mid"
                : $"{safeSong} - {safeTrack}.mid";

            string fullPath = Path.Combine(outputDirectory, candidateName);
            int extra = idx;
            while (!usedPaths.Add(fullPath))
            {
                extra++;
                fullPath = Path.Combine(outputDirectory, $"{safeSong} - {safeTrack} ({extra}).mid");
            }

            result[stableId] = fullPath;
        }

        return result;
    }
}
