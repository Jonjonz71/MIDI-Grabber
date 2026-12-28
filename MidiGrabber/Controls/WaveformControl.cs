using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.UI;

namespace MidiGrabber.Controls;

public sealed class WaveformControl : UserControl
{
    private readonly Canvas _canvas = new();
    private readonly Line _playhead = new();
    private readonly Ellipse _playheadCap = new();
    private readonly TextBlock _emptyText = new();

    private float[] _peaks = [];
    private double _progress; // 0..1
    private bool _isDragging;

    public event Action<double>? SeekRequested;

    private static readonly SolidColorBrush WaveBrush = new(Color.FromArgb(255, 166, 152, 130));
    private static readonly SolidColorBrush WavePlayedBrush = new(Color.FromArgb(255, 206, 188, 158));
    private static readonly SolidColorBrush AmberBrush = new(Color.FromArgb(255, 229, 154, 56));
    private static readonly SolidColorBrush CenterLineBrush = new(Color.FromArgb(90, 120, 125, 132));
    private static readonly SolidColorBrush MutedBrush = new(Color.FromArgb(255, 128, 133, 140));

    public WaveformControl()
    {
        Height = 56;
        MinWidth = 220;
        Background = new SolidColorBrush(Colors.Transparent);

        var root = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 22, 24, 28)),
            CornerRadius = new CornerRadius(6),
            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 42, 46, 53)),
            BorderThickness = new Thickness(1)
        };

        _emptyText.Text = "Drop or browse an audio file to inspect its waveform";
        _emptyText.Foreground = MutedBrush;
        _emptyText.FontSize = 12;
        _emptyText.HorizontalAlignment = HorizontalAlignment.Center;
        _emptyText.VerticalAlignment = VerticalAlignment.Center;

        _playhead.Stroke = AmberBrush;
        _playhead.StrokeThickness = 2;
        _playhead.Visibility = Visibility.Collapsed;

        _playheadCap.Width = 8;
        _playheadCap.Height = 8;
        _playheadCap.Fill = AmberBrush;
        _playheadCap.Visibility = Visibility.Collapsed;

        root.Children.Add(_canvas);
        root.Children.Add(_emptyText);
        Content = root;

        _canvas.SizeChanged += (_, _) => RedrawWaveform();
        root.PointerPressed += OnPointerPressed;
        root.PointerMoved += OnPointerMoved;
        root.PointerReleased += OnPointerReleased;
    }

    public void SetPeaks(float[] peaks)
    {
        _peaks = peaks ?? [];
        _emptyText.Visibility = _peaks.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        RedrawWaveform();
    }

    public void SetProgress(double normalizedProgress)
    {
        _progress = Math.Clamp(normalizedProgress, 0.0, 1.0);
        UpdatePlayhead();
    }

    private void RedrawWaveform()
    {
        _canvas.Children.Clear();
        double w = _canvas.ActualWidth;
        double h = _canvas.ActualHeight;
        if (w <= 4 || h <= 4) return;

        double midY = h * 0.5;
        var centerLine = new Line
        {
            X1 = 4,
            X2 = w - 4,
            Y1 = midY,
            Y2 = midY,
            Stroke = CenterLineBrush,
            StrokeThickness = 1
        };
        _canvas.Children.Add(centerLine);

        if (_peaks.Length > 0)
        {
            int barCount = Math.Max(40, Math.Min(_peaks.Length, (int)((w - 8) / 2.5)));
            double usableW = w - 8;
            double stepX = usableW / barCount;
            double maxHalfH = (h * 0.5) - 6;

            for (int i = 0; i < barCount; i++)
            {
                int srcIdx = (int)((double)i / barCount * _peaks.Length);
                srcIdx = Math.Clamp(srcIdx, 0, _peaks.Length - 1);
                double amp = Math.Clamp(_peaks[srcIdx], 0.02, 1.0);
                double halfH = Math.Max(1.5, amp * maxHalfH);
                double x = 4 + i * stepX;

                var line = new Line
                {
                    X1 = x,
                    X2 = x,
                    Y1 = midY - halfH,
                    Y2 = midY + halfH,
                    Stroke = WaveBrush,
                    StrokeThickness = Math.Max(1.2, stepX * 0.55)
                };
                _canvas.Children.Add(line);
            }
        }

        _canvas.Children.Add(_playhead);
        _canvas.Children.Add(_playheadCap);
        UpdatePlayhead();
    }

    private void UpdatePlayhead()
    {
        double w = _canvas.ActualWidth;
        double h = _canvas.ActualHeight;
        if (_peaks.Length == 0 || w <= 8 || h <= 4)
        {
            _playhead.Visibility = Visibility.Collapsed;
            _playheadCap.Visibility = Visibility.Collapsed;
            return;
        }

        double x = 4 + _progress * (w - 8);
        _playhead.X1 = x;
        _playhead.X2 = x;
        _playhead.Y1 = 4;
        _playhead.Y2 = h - 2;
        _playhead.Visibility = Visibility.Visible;

        Canvas.SetLeft(_playheadCap, x - 4);
        Canvas.SetTop(_playheadCap, 1);
        _playheadCap.Visibility = Visibility.Visible;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_peaks.Length == 0) return;
        _isDragging = true;
        ((UIElement)sender).CapturePointer(e.Pointer);
        EmitSeek(e.GetCurrentPoint(_canvas).Position.X);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        EmitSeek(e.GetCurrentPoint(_canvas).Position.X);
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_isDragging) return;
        _isDragging = false;
        ((UIElement)sender).ReleasePointerCapture(e.Pointer);
    }

    private void EmitSeek(double x)
    {
        double w = _canvas.ActualWidth;
        if (w <= 8) return;
        double norm = Math.Clamp((x - 4) / (w - 8), 0.0, 1.0);
        SetProgress(norm);
        SeekRequested?.Invoke(norm);
    }
}
