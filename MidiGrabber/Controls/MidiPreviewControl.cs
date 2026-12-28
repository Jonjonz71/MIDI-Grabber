using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using MidiGrabber.Core.Models;
using Windows.UI;

namespace MidiGrabber.Controls;

/// <summary>
/// Recessed piano-roll MIDI note preview strip matching the vintage studio mixer layout.
/// </summary>
public sealed class MidiPreviewControl : UserControl
{
    private readonly Canvas _canvas = new();
    private readonly Line _playhead = new();
    private IReadOnlyList<NoteEvent> _notes = [];
    private double _durationSec = 1.0;
    private Color _noteColor = Color.FromArgb(255, 44, 196, 179);
    private double _progress;

    private static readonly SolidColorBrush GridLineBrush = new(Color.FromArgb(255, 36, 40, 46));
    private static readonly SolidColorBrush PlayheadBrush = new(Color.FromArgb(210, 229, 154, 56));

    public MidiPreviewControl()
    {
        Height = 68;
        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 21, 23, 26)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 46, 50, 57)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4),
            Child = _canvas
        };
        Content = border;

        _playhead.Stroke = PlayheadBrush;
        _playhead.StrokeThickness = 1.5;

        _canvas.SizeChanged += (_, _) => Redraw();
    }

    public void SetData(IReadOnlyList<NoteEvent> notes, double durationSec, string colorHex)
    {
        _notes = notes ?? [];
        _durationSec = Math.Max(0.1, durationSec);
        _noteColor = ParseHexColor(colorHex);
        Redraw();
    }

    public void SetColor(string colorHex)
    {
        _noteColor = ParseHexColor(colorHex);
        Redraw();
    }

    public void SetProgress(double normalizedProgress)
    {
        _progress = Math.Clamp(normalizedProgress, 0.0, 1.0);
        UpdatePlayhead();
    }

    private void Redraw()
    {
        _canvas.Children.Clear();
        double w = _canvas.ActualWidth;
        double h = _canvas.ActualHeight;
        if (w <= 6 || h <= 6) return;

        // Subtle studio gridlines (4 rows, 8 columns)
        for (int r = 1; r < 4; r++)
        {
            double y = h * r / 4.0;
            _canvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = y, Y2 = y, Stroke = GridLineBrush, StrokeThickness = 1 });
        }
        for (int c = 1; c < 8; c++)
        {
            double x = w * c / 8.0;
            _canvas.Children.Add(new Line { X1 = x, X2 = x, Y1 = 0, Y2 = h, Stroke = GridLineBrush, StrokeThickness = 1 });
        }

        if (_notes.Count > 0)
        {
            int minPitch = _notes.Min(n => n.Pitch);
            int maxPitch = _notes.Max(n => n.Pitch);
            int span = Math.Max(12, maxPitch - minPitch + 2);
            var brush = new SolidColorBrush(_noteColor);

            // Cap drawn rects on ultra-dense songs to keep UI silky smooth
            int step = _notes.Count > 1200 ? _notes.Count / 1200 : 1;
            double padY = 5;
            double innerH = Math.Max(8, h - padY * 2);

            for (int i = 0; i < _notes.Count; i += step)
            {
                var n = _notes[i];
                double x0 = Math.Clamp(n.OnsetSec / _durationSec, 0.0, 1.0) * w;
                double x1 = Math.Clamp(n.OffsetSec / _durationSec, 0.0, 1.0) * w;
                double nw = Math.Max(3.0, x1 - x0);

                double pitchNorm = (n.Pitch - minPitch) / (double)span;
                double y = padY + (1.0 - pitchNorm) * (innerH - 4.0);

                var rect = new Rectangle
                {
                    Width = nw,
                    Height = 3.5,
                    RadiusX = 1,
                    RadiusY = 1,
                    Fill = brush,
                    Opacity = 0.45 + 0.55 * (Math.Clamp(n.Velocity, 1, 127) / 127.0)
                };
                Canvas.SetLeft(rect, x0);
                Canvas.SetTop(rect, y);
                _canvas.Children.Add(rect);
            }
        }

        _canvas.Children.Add(_playhead);
        UpdatePlayhead();
    }

    private void UpdatePlayhead()
    {
        double w = _canvas.ActualWidth;
        double h = _canvas.ActualHeight;
        if (w <= 4 || h <= 4) return;
        double x = _progress * w;
        _playhead.X1 = x;
        _playhead.X2 = x;
        _playhead.Y1 = 0;
        _playhead.Y2 = h;
    }

    private static Color ParseHexColor(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Color.FromArgb(255, 44, 196, 179);
        string s = hex.TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return Color.FromArgb(255, r, g, b);
        }
        return Color.FromArgb(255, 44, 196, 179);
    }
}
