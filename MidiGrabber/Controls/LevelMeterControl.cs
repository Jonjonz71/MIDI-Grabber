using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace MidiGrabber.Controls;

/// <summary>
/// 16-segment horizontal vintage console LED meter in studio teal (#2CC4B3).
/// </summary>
public sealed class LevelMeterControl : UserControl
{
    private const int SegmentCount = 16;
    private readonly Rectangle[] _segments = new Rectangle[SegmentCount];

    private static readonly SolidColorBrush LitTeal = new(Color.FromArgb(255, 44, 196, 179));
    private static readonly SolidColorBrush LitAmber = new(Color.FromArgb(255, 229, 154, 56));
    private static readonly SolidColorBrush Unlit = new(Color.FromArgb(255, 46, 51, 58));

    public LevelMeterControl()
    {
        Height = 14;
        var grid = new Grid { ColumnSpacing = 2 };
        for (int i = 0; i < SegmentCount; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var rect = new Rectangle
            {
                RadiusX = 1.5,
                RadiusY = 1.5,
                Fill = Unlit,
                Height = 11,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(rect, i);
            grid.Children.Add(rect);
            _segments[i] = rect;
        }
        Content = grid;
    }

    public void SetLevel(float normalizedLevel)
    {
        int lit = (int)Math.Round(Math.Clamp(normalizedLevel, 0f, 1f) * SegmentCount);
        for (int i = 0; i < SegmentCount; i++)
        {
            if (i < lit)
                _segments[i].Fill = i >= SegmentCount - 2 ? LitAmber : LitTeal;
            else
                _segments[i].Fill = Unlit;
        }
    }
}
