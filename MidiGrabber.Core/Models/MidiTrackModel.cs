using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace MidiGrabber.Core.Models;

public sealed class MidiTrackModel : INotifyPropertyChanged
{
    private string _displayName = string.Empty;
    private int _previewProgram;
    private bool _isSelectedForExport = true;
    private bool _isMuted;
    private bool _isSoloed;
    private float _volume = 0.85f;
    private float _peakLevel;
    private bool _isExpanded;

    public required string TrackId { get; init; }
    public required string DetectedInstrumentName { get; init; }
    public required int DetectedProgram { get; init; }
    public required bool IsDrum { get; init; }
    public required IReadOnlyList<NoteEvent> Notes { get; init; }
    public IReadOnlyList<DrumLaneModel> DrumLanes { get; init; } = [];

    public string DisplayName
    {
        get => _displayName;
        set { if (_displayName != value) { _displayName = value; OnPropertyChanged(); } }
    }

    public int PreviewProgram
    {
        get => _previewProgram;
        set
        {
            int clamped = Math.Clamp(value, 0, 127);
            if (_previewProgram != clamped)
            {
                _previewProgram = clamped;
                OnPropertyChanged();
                OnPropertyChanged(nameof(PreviewFamily));
                OnPropertyChanged(nameof(ArtworkFileName));
                OnPropertyChanged(nameof(PreviewColorHex));
            }
        }
    }

    /// <summary>
    /// Export selection is strictly independent of Mute, Solo, and monitor Volume.
    /// </summary>
    public bool IsSelectedForExport
    {
        get => _isSelectedForExport;
        set { if (_isSelectedForExport != value) { _isSelectedForExport = value; OnPropertyChanged(); } }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set { if (_isMuted != value) { _isMuted = value; OnPropertyChanged(); } }
    }

    public bool IsSoloed
    {
        get => _isSoloed;
        set { if (_isSoloed != value) { _isSoloed = value; OnPropertyChanged(); } }
    }

    public float Volume
    {
        get => _volume;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(_volume - clamped) > 0.0001f)
            {
                _volume = clamped;
                OnPropertyChanged();
            }
        }
    }

    public float PeakLevel
    {
        get => _peakLevel;
        set
        {
            float clamped = Math.Clamp(value, 0f, 1f);
            if (Math.Abs(_peakLevel - clamped) > 0.001f)
            {
                _peakLevel = clamped;
                OnPropertyChanged();
            }
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded != value) { _isExpanded = value; OnPropertyChanged(); } }
    }

    public InstrumentFamily PreviewFamily => InstrumentCatalog.GetFamily(PreviewProgram, IsDrum);
    public string ArtworkFileName => InstrumentCatalog.GetAssetFileName(PreviewFamily);
    public string PreviewColorHex => InstrumentCatalog.GetPreviewColorHex(PreviewFamily);
    public string DetectedDetailsText => IsDrum
        ? $"Detected: {DetectedInstrumentName} (Ch 10) • {Notes.Count} hits"
        : $"Detected: {DetectedInstrumentName} (GM {DetectedProgram + 1}) • {Notes.Count} notes";

    public int GetExportProgram(bool writePreviewInstrumentChoices)
        => IsDrum ? 0 : (writePreviewInstrumentChoices ? PreviewProgram : DetectedProgram);

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
