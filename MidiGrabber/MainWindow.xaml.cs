using Microsoft.UI.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MidiGrabber.Controls;
using MidiGrabber.Core.Models;
using MidiGrabber.Core.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;
using WinRT.Interop;

namespace MidiGrabber;

public sealed partial class MainWindow : Window
{
    private const string DefaultOrpheusSf2 = @"C:\Users\jonjo\OneDrive\Desktop\bassmidi\Orpheus Free\Orpheus_Free_2.61.sf2";
    private static readonly HashSet<string> SupportedAudioExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".flac", ".ogg", ".m4a"
    };

    private static readonly SolidColorBrush BgRowBrush = new(Color.FromArgb(255, 30, 32, 37));
    private static readonly SolidColorBrush BgSubRowBrush = new(Color.FromArgb(255, 24, 26, 30));
    private static readonly SolidColorBrush DividerBrush = new(Color.FromArgb(255, 46, 50, 57));
    private static readonly SolidColorBrush IvoryBrush = new(Color.FromArgb(255, 242, 239, 233));
    private static readonly SolidColorBrush MutedBrush = new(Color.FromArgb(255, 154, 158, 159));
    private static readonly SolidColorBrush AmberBrush = new(Color.FromArgb(255, 229, 154, 56));
    private static readonly SolidColorBrush AmberBgActiveBrush = new(Color.FromArgb(255, 204, 126, 28));
    private static readonly SolidColorBrush DarkTextBrush = new(Color.FromArgb(255, 26, 28, 32));
    private static readonly SolidColorBrush ButtonDarkBrush = new(Color.FromArgb(255, 40, 43, 49));
    private static readonly SolidColorBrush ButtonBorderBrush = new(Color.FromArgb(255, 74, 79, 87));

    private readonly DettatoWorkerClient _worker = new();
    private readonly SynchronizedAudioEngine _audio = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly List<TrackRowHandles> _rowHandles = [];

    private static readonly SolidColorBrush TealBrush = new(Color.FromArgb(255, 63, 212, 195));
    private CancellationTokenSource? _jobCts;
    private CancellationTokenSource? _gpuInstallCts;
    private string? _detectedNvidiaGpu;
    private bool _isInstallingGpu;
    private TranscriptionResult? _currentResult;
    private string? _lastAudioPath;
    private double _bpm = 120.0;
    private bool _hidePreviewColumn;
    private bool _initializingOutputDevices;

    private sealed class TrackRowHandles
    {
        public required MidiTrackModel Track { get; init; }
        public required Image ArtworkImage { get; init; }
        public required LevelMeterControl Meter { get; init; }
        public required MidiPreviewControl Preview { get; init; }
        public required Button MuteButton { get; init; }
        public required Button SoloButton { get; init; }
    }

    public MainWindow()
    {
        InitializeComponent();

        // Size nicely to match vintage studio mixer proportions
        AppWindow.Resize(new SizeInt32(1280, 820));

        WaveformView.SeekRequested += norm =>
        {
            if (_audio.DurationSeconds > 0)
            {
                _audio.Seek(norm * _audio.DurationSeconds);
                UpdateTimeReadout();
            }
        };

        RootGrid.SizeChanged += (_, e) =>
        {
            bool shouldHide = e.NewSize.Width < 960;
            if (shouldHide != _hidePreviewColumn)
            {
                _hidePreviewColumn = shouldHide;
                foreach (var h in _rowHandles)
                    h.Preview.Visibility = _hidePreviewColumn ? Visibility.Collapsed : Visibility.Visible;
            }
        };

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        Closed += (_, _) =>
        {
            _uiTimer.Stop();
            _jobCts?.Cancel();
            _gpuInstallCts?.Cancel();
            _audio.Dispose();
        };

        PopulateOutputDevices();
        UpdateSourceToggleVisuals();
        _ = TryAutoLoadSoundFontAsync();
        _ = RefreshEngineStatusAsync();
    }

    private void PopulateOutputDevices()
    {
        _initializingOutputDevices = true;
        try
        {
            var devices = SynchronizedAudioEngine.GetOutputDevices();
            OutputDeviceComboBox.ItemsSource = devices;
            OutputDeviceComboBox.DisplayMemberPath = nameof(AudioOutputDeviceInfo.DisplayName);
            if (devices.Count > 0)
                OutputDeviceComboBox.SelectedIndex = 0;
        }
        finally
        {
            _initializingOutputDevices = false;
        }
    }

    private async void OutputDeviceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_initializingOutputDevices) return;
        if (OutputDeviceComboBox.SelectedItem is not AudioOutputDeviceInfo chosen) return;

        OutputDeviceComboBox.IsEnabled = false;
        try
        {
            await Task.Run(() => _audio.SetOutputDevice(chosen.DeviceId));
            StatusTextBlock.Text = $"Audio output: {chosen.DisplayName} ({_audio.SampleRate} Hz)";
            StatusTextBlock.Foreground = MutedBrush;
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Output switch error: {ex.Message}";
            StatusTextBlock.Foreground = AmberBrush;
        }
        finally
        {
            OutputDeviceComboBox.IsEnabled = true;
        }
    }

    private void InitPicker(object picker)
    {
        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        InitializeWithWindow.Initialize(picker, hwnd);
    }

    private static string? ResolveDefaultSoundFontPath()
    {
        string bundledPrimary = Path.Combine(AppContext.BaseDirectory, "Assets", "SoundFonts", "GeneralUser-GS.sf2");
        if (File.Exists(bundledPrimary))
            return bundledPrimary;

        string bundledDir = Path.Combine(AppContext.BaseDirectory, "Assets", "SoundFonts");
        if (Directory.Exists(bundledDir))
        {
            string? anyBundled = Directory.EnumerateFiles(bundledDir, "*.sf2").FirstOrDefault();
            if (!string.IsNullOrEmpty(anyBundled))
                return anyBundled;
        }

        if (File.Exists(DefaultOrpheusSf2))
            return DefaultOrpheusSf2;

        return null;
    }

    private async Task TryAutoLoadSoundFontAsync()
    {
        string? sf2Path = ResolveDefaultSoundFontPath();
        if (!string.IsNullOrEmpty(sf2Path))
        {
            string fileName = Path.GetFileName(sf2Path);
            SoundFontStatusText.Text = $"Loading {fileName}...";
            try
            {
                await Task.Run(() => _audio.LoadSoundFont(sf2Path));
                SoundFontStatusText.Text = fileName;
                SoundFontStatusText.Foreground = IvoryBrush;
            }
            catch (Exception ex)
            {
                SoundFontStatusText.Text = $"SF2 error: {ex.Message}";
                SoundFontStatusText.Foreground = AmberBrush;
            }
        }
        else
        {
            SoundFontStatusText.Text = "None (MIDI export still works)";
            SoundFontStatusText.Foreground = AmberBrush;
        }
    }

    private async void BrowseSf2Button_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".sf2");
        InitPicker(picker);
        var file = await picker.PickSingleFileAsync();
        if (file == null) return;

        SoundFontStatusText.Text = $"Loading {file.Name}...";
        try
        {
            await Task.Run(() => _audio.LoadSoundFont(file.Path));
            SoundFontStatusText.Text = file.Name;
            SoundFontStatusText.Foreground = IvoryBrush;
        }
        catch (Exception ex)
        {
            SoundFontStatusText.Text = "Failed to load .sf2";
            SoundFontStatusText.Foreground = AmberBrush;
            await ShowInfoDialogAsync("SoundFont Error", $"Could not load SoundFont: {ex.Message}");
        }
    }

    private async void BrowseAudioButton_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        foreach (var ext in SupportedAudioExts)
            picker.FileTypeFilter.Add(ext);
        InitPicker(picker);

        var file = await picker.PickSingleFileAsync();
        if (file != null)
            await StartTranscriptionAsync(file.Path);
    }

    private void RootGrid_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems))
            e.AcceptedOperation = DataPackageOperation.Copy;
    }

    private async void RootGrid_Drop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var items = await e.DataView.GetStorageItemsAsync();
        foreach (var item in items)
        {
            if (item is StorageFile sf && SupportedAudioExts.Contains(Path.GetExtension(sf.Path)))
            {
                await StartTranscriptionAsync(sf.Path);
                return;
            }
        }
    }

    private async void RetryJobButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_lastAudioPath))
            await StartTranscriptionAsync(_lastAudioPath);
    }

    private async Task RefreshEngineStatusAsync()
    {
        string? gpuName = await GpuAccelerationService.DetectNvidiaGpuAsync();
        _detectedNvidiaGpu = gpuName;
        var runtime = GpuAccelerationService.ResolveRuntime();
        string shortGpu = GpuAccelerationService.FormatShortGpuName(gpuName);

        if (runtime.Kind == ActiveRuntimeKind.GpuAddon)
        {
            EngineBadgeText.Text = $"GPU ({shortGpu})";
            EngineBadgeText.Foreground = TealBrush;
            EngineBadgeBorder.BorderBrush = TealBrush;
            ToolTipService.SetToolTip(EngineBadgeBorder, $"NVIDIA CUDA acceleration active ({gpuName ?? "CUDA"})");
            EnableGpuButton.Visibility = Visibility.Collapsed;
        }
        else if (runtime.Kind == ActiveRuntimeKind.DevFallback && !string.IsNullOrWhiteSpace(gpuName))
        {
            EngineBadgeText.Text = $"GPU ({shortGpu})";
            EngineBadgeText.Foreground = TealBrush;
            EngineBadgeBorder.BorderBrush = TealBrush;
            ToolTipService.SetToolTip(EngineBadgeBorder, $"Local CUDA environment active ({gpuName})");
            EnableGpuButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            EngineBadgeText.Text = "CPU";
            EngineBadgeText.Foreground = MutedBrush;
            EngineBadgeBorder.BorderBrush = DividerBrush;
            ToolTipService.SetToolTip(EngineBadgeBorder, "Running on built-in CPU engine");
            EnableGpuButton.Visibility = (!string.IsNullOrWhiteSpace(gpuName) && runtime.Kind == ActiveRuntimeKind.BundledCpu)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private async void EnableGpuButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstallingGpu) return;
        string gpuDisplay = string.IsNullOrWhiteSpace(_detectedNvidiaGpu) ? "NVIDIA GPU" : _detectedNvidiaGpu;
        string targetDir = GpuAccelerationService.DefaultGpuRuntimeRoot;

        var dialog = new ContentDialog
        {
            Title = "Enable NVIDIA GPU Acceleration",
            Content = $"Detected GPU: {gpuDisplay}\n\n" +
                      "This will download the optional PyTorch CUDA (cu128) add-on (~2.8 GB) from download.pytorch.org into:\n" +
                      $"{targetDir}\n\n" +
                      "Your built-in CPU engine stays intact as an automatic fallback if GPU memory runs out.",
            PrimaryButtonText = "Download & Enable",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot
        };

        var choice = await dialog.ShowAsync();
        if (choice != ContentDialogResult.Primary) return;

        _isInstallingGpu = true;
        EnableGpuButton.IsEnabled = false;
        BrowseAudioButton.IsEnabled = false;
        _gpuInstallCts?.Cancel();
        _gpuInstallCts = new CancellationTokenSource();

        RetryJobButton.Visibility = Visibility.Collapsed;
        CancelJobButton.Visibility = Visibility.Visible;
        StageProgressBar.Visibility = Visibility.Visible;
        StageProgressBar.IsIndeterminate = true;
        StatusTextBlock.Text = "Preparing NVIDIA GPU acceleration...";
        StatusTextBlock.Foreground = IvoryBrush;

        var progress = new Progress<GpuInstallProgress>(ev =>
        {
            StatusTextBlock.Text = ev.Message;
            if (ev.Progress.HasValue)
            {
                StageProgressBar.IsIndeterminate = false;
                StageProgressBar.Value = Math.Clamp(ev.Progress.Value * 100.0, 0, 100);
            }
            else
            {
                StageProgressBar.IsIndeterminate = true;
            }
        });

        try
        {
            string enabledGpu = await GpuAccelerationService.InstallGpuRuntimeAsync(
                AppContext.BaseDirectory,
                progress,
                _gpuInstallCts.Token);
            await RefreshEngineStatusAsync();
            StatusTextBlock.Text = $"GPU acceleration enabled ({GpuAccelerationService.FormatShortGpuName(enabledGpu)}) â€” ready!";
            StatusTextBlock.Foreground = TealBrush;
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "GPU download cancelled (CPU engine untouched).";
            StatusTextBlock.Foreground = MutedBrush;
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"GPU setup failed: {ex.Message}";
            StatusTextBlock.Foreground = AmberBrush;
        }
        finally
        {
            _isInstallingGpu = false;
            EnableGpuButton.IsEnabled = true;
            BrowseAudioButton.IsEnabled = true;
            CancelJobButton.Visibility = Visibility.Collapsed;
            StageProgressBar.Visibility = Visibility.Collapsed;
            StageProgressBar.IsIndeterminate = false;
        }
    }

    private void CancelJobButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isInstallingGpu)
        {
            _gpuInstallCts?.Cancel();
            StatusTextBlock.Text = "Cancelling GPU download...";
            return;
        }
        _jobCts?.Cancel();
        StatusTextBlock.Text = "Cancelling transcription...";
    }

    private async Task StartTranscriptionAsync(string audioPath)
    {
        _jobCts?.Cancel();
        _jobCts = new CancellationTokenSource();
        _lastAudioPath = audioPath;

        _audio.Stop();
        RetryJobButton.Visibility = Visibility.Collapsed;
        CancelJobButton.Visibility = Visibility.Visible;
        StageProgressBar.Visibility = Visibility.Visible;
        StageProgressBar.IsIndeterminate = true;
        StatusTextBlock.Text = $"Starting Dettato on {Path.GetFileName(audioPath)}...";
        StatusTextBlock.Foreground = IvoryBrush;

        var progress = new Progress<WorkerProgressEvent>(ev =>
        {
            StatusTextBlock.Text = ev.Message;
            if (ev.Progress.HasValue)
            {
                StageProgressBar.IsIndeterminate = false;
                StageProgressBar.Value = Math.Clamp(ev.Progress.Value * 100.0, 0, 100);
            }
            else
            {
                StageProgressBar.IsIndeterminate = true;
            }
        });

        try
        {
            var result = await _worker.TranscribeAsync(audioPath, "auto", progress, _jobCts.Token);
            _currentResult = result;
            _bpm = result.EstimatedBpm;
            BpmTextBox.Text = _bpm.ToString("0.0");
            AutoBpmLabel.Text = $"(auto: {result.EstimatedBpm:0.0})";

            await Task.Run(() => _audio.LoadProject(result.SourcePath, result.Tracks, result.DurationSec));

            WaveformView.SetPeaks(result.WaveformPeaks);
            WaveformView.SetProgress(0);
            BuildTrackRows(result);

            PlayPauseButton.IsEnabled = true;
            StopButton.IsEnabled = true;
            EmptyDropZone.Visibility = Visibility.Collapsed;
            TracksScrollViewer.Visibility = Visibility.Visible;

            string cpuNote = result.FellBackToCpu ? " (CPU fallback)" : $" ({result.DeviceUsed.ToUpperInvariant()})";
            StatusTextBlock.Text = $"Extracted {result.Tracks.Count} Estimated MIDI parts{cpuNote}";
            StatusTextBlock.Foreground = MutedBrush;
            UpdateTimeReadout();
            UpdateSelectionSummary();
        }
        catch (OperationCanceledException)
        {
            StatusTextBlock.Text = "Transcription cancelled.";
            StatusTextBlock.Foreground = MutedBrush;
            RetryJobButton.Visibility = Visibility.Visible;
        }
        catch (DettatoWorkerException ex)
        {
            StatusTextBlock.Text = ex.Message;
            StatusTextBlock.Foreground = AmberBrush;
            RetryJobButton.Visibility = ex.Retryable ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            StatusTextBlock.Text = $"Error: {ex.Message}";
            StatusTextBlock.Foreground = AmberBrush;
            RetryJobButton.Visibility = Visibility.Visible;
        }
        finally
        {
            CancelJobButton.Visibility = Visibility.Collapsed;
            StageProgressBar.Visibility = Visibility.Collapsed;
            StageProgressBar.IsIndeterminate = false;
        }
    }

    private void BuildTrackRows(TranscriptionResult result)
    {
        TracksStackPanel.Children.Clear();
        _rowHandles.Clear();

        foreach (var track in result.Tracks)
        {
            var container = new StackPanel();

            var rowBorder = new Border
            {
                Background = BgRowBrush,
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(20, 10, 20, 10)
            };

            // Columns in exact approved mockup order:
            // 0: Export checkbox | 1: Artwork (~25%) | 2: Track Name & Preset | 3: M & S | 4: Volume & Meter | 5: MIDI Preview | 6: Export MIDI
            var grid = new Grid { ColumnSpacing = 14 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.4, GridUnitType.Star), MinWidth = 150 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.0, GridUnitType.Star), MinWidth = 165 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star), MinWidth = 116 });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.8, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // Col 0: Export Checkbox (strictly independent of Mute/Solo/Volume)
            var exportCheck = new CheckBox
            {
                IsChecked = track.IsSelectedForExport,
                MinWidth = 24,
                VerticalAlignment = VerticalAlignment.Center
            };
            ToolTipService.SetToolTip(exportCheck, "Include this track in batch MIDI export (independent of Mute/Solo)");
            exportCheck.Checked += (_, _) => { track.IsSelectedForExport = true; UpdateSelectionSummary(); };
            exportCheck.Unchecked += (_, _) => { track.IsSelectedForExport = false; UpdateSelectionSummary(); };
            Grid.SetColumn(exportCheck, 0);
            grid.Children.Add(exportCheck);

            // Col 1: Instrument Artwork (~25% of row width, floating transparently on dark console)
            var artImage = new Image
            {
                Height = 96,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Source = LoadInstrumentBitmap(track.ArtworkFileName)
            };
            Grid.SetColumn(artImage, 1);
            grid.Children.Add(artImage);

            // Col 2: Track Name + Preset Dropdown + Detected Details (+ Expand Kit for Drums)
            var infoPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            nameRow.Children.Add(new TextBlock
            {
                Text = track.DisplayName,
                Foreground = IvoryBrush,
                FontSize = 18,
                FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            StackPanel? drumSubLanesPanel = null;
            if (track.IsDrum && track.DrumLanes.Count > 0)
            {
                var expandBtn = new Button
                {
                    Content = "Expand kit ▾",
                    FontSize = 11,
                    Padding = new Thickness(7, 2, 7, 2),
                    Background = ButtonDarkBrush,
                    BorderBrush = DividerBrush,
                    Foreground = MutedBrush,
                    CornerRadius = new CornerRadius(4),
                    VerticalAlignment = VerticalAlignment.Center
                };
                expandBtn.Click += (_, _) =>
                {
                    track.IsExpanded = !track.IsExpanded;
                    expandBtn.Content = track.IsExpanded ? "Hide kit ▴" : "Expand kit ▾";
                    if (drumSubLanesPanel != null)
                        drumSubLanesPanel.Visibility = track.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
                };
                nameRow.Children.Add(expandBtn);
            }
            infoPanel.Children.Add(nameRow);

            var presetCombo = new ComboBox
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = 12.5,
                Background = new SolidColorBrush(Color.FromArgb(255, 24, 26, 30)),
                BorderBrush = ButtonBorderBrush,
                Foreground = IvoryBrush,
                ItemsSource = track.IsDrum
                    ? new[] { InstrumentCatalog.DrumKitPreset }
                    : InstrumentCatalog.MelodicPresets,
                DisplayMemberPath = nameof(InstrumentPreset.ComboLabel),
                SelectedItem = InstrumentCatalog.FindPreset(track.PreviewProgram, track.IsDrum),
                IsEnabled = !track.IsDrum
            };
            ToolTipService.SetToolTip(presetCombo, "Choose a preview sound (changing this updates playback & artwork; detected instrument stays preserved)");
            infoPanel.Children.Add(presetCombo);

            infoPanel.Children.Add(new TextBlock
            {
                Text = track.DetectedDetailsText,
                Foreground = MutedBrush,
                FontSize = 11,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(infoPanel, 2);
            grid.Children.Add(infoPanel);

            // Col 3: Mute & Solo Buttons (start with NO solo active)
            var msPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                VerticalAlignment = VerticalAlignment.Center
            };
            var muteBtn = CreateConsoleToggleButton("M", "Mute this track during playback");
            var soloBtn = CreateConsoleToggleButton("S", "Solo this track during playback");
            muteBtn.Click += (_, _) =>
            {
                track.IsMuted = !track.IsMuted;
                StyleConsoleToggle(muteBtn, track.IsMuted);
            };
            soloBtn.Click += (_, _) =>
            {
                track.IsSoloed = !track.IsSoloed;
                StyleConsoleToggle(soloBtn, track.IsSoloed);
            };
            msPanel.Children.Add(muteBtn);
            msPanel.Children.Add(soloBtn);
            Grid.SetColumn(msPanel, 3);
            grid.Children.Add(msPanel);

            // Col 4: Volume Slider + 16-segment Teal LED Level Meter stacked underneath
            var volPanel = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
            var volSlider = new Slider
            {
                Minimum = 0,
                Maximum = 1,
                StepFrequency = 0.01,
                Value = track.Volume,
                IsThumbToolTipEnabled = false
            };
            ToolTipService.SetToolTip(volSlider, "Monitor volume for MIDI preview (does not affect exported MIDI velocities)");
            volSlider.ValueChanged += (_, args) => track.Volume = (float)args.NewValue;
            var meter = new LevelMeterControl();
            volPanel.Children.Add(volSlider);
            volPanel.Children.Add(meter);
            Grid.SetColumn(volPanel, 4);
            grid.Children.Add(volPanel);

            // Col 5: Color-coded MIDI Note Preview (collapses first on narrow widths)
            var preview = new MidiPreviewControl
            {
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = _hidePreviewColumn ? Visibility.Collapsed : Visibility.Visible
            };
            preview.SetData(track.Notes, result.DurationSec, track.PreviewColorHex);
            Grid.SetColumn(preview, 5);
            grid.Children.Add(preview);

            // Wire preset dropdown to update artwork, preview color, and live synth program
            presetCombo.SelectionChanged += (_, _) =>
            {
                if (presetCombo.SelectedItem is InstrumentPreset chosen && !track.IsDrum)
                {
                    track.PreviewProgram = chosen.Program;
                    artImage.Source = LoadInstrumentBitmap(track.ArtworkFileName);
                    preview.SetColor(track.PreviewColorHex);
                    _audio.NotifyTrackProgramChanged(track.TrackId);
                }
            };

            // Col 6: Per-track Export MIDI Button (click to Save, or drag directly into a DAW!)
            var exportBtn = new Button
            {
                Content = "Export MIDI",
                Background = ButtonDarkBrush,
                BorderBrush = ButtonBorderBrush,
                BorderThickness = new Thickness(1),
                Foreground = IvoryBrush,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(14, 8, 14, 8),
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center,
                CanDrag = true
            };
            ToolTipService.SetToolTip(exportBtn, "Click to save this track as .mid, or drag onto your DAW (Maschine / REAPER)");
            exportBtn.Click += async (_, _) => await ExportSingleTrackAsync(track);
            exportBtn.DragStarting += async (_, args) => await HandleTrackDragStartingAsync(track, args);
            Grid.SetColumn(exportBtn, 6);
            grid.Children.Add(exportBtn);

            rowBorder.Child = grid;
            container.Children.Add(rowBorder);

            // Optional expandable Drum Kit sub-lanes (Kick / Snare / Hats / Other)
            if (track.IsDrum && track.DrumLanes.Count > 0)
            {
                drumSubLanesPanel = BuildDrumSubLanesPanel(track, result.DurationSec);
                drumSubLanesPanel.Visibility = Visibility.Collapsed;
                container.Children.Add(drumSubLanesPanel);
            }

            TracksStackPanel.Children.Add(container);
            _rowHandles.Add(new TrackRowHandles
            {
                Track = track,
                ArtworkImage = artImage,
                Meter = meter,
                Preview = preview,
                MuteButton = muteBtn,
                SoloButton = soloBtn
            });
        }
    }

    private StackPanel BuildDrumSubLanesPanel(MidiTrackModel drumTrack, double durationSec)
    {
        var panel = new StackPanel { Background = BgSubRowBrush };
        foreach (var lane in drumTrack.DrumLanes)
        {
            var laneBorder = new Border
            {
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(56, 6, 20, 6)
            };

            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cb = new CheckBox { IsChecked = lane.IsSelectedForExport, MinWidth = 24, VerticalAlignment = VerticalAlignment.Center };
            cb.Checked += (_, _) => lane.IsSelectedForExport = true;
            cb.Unchecked += (_, _) => lane.IsSelectedForExport = false;
            Grid.SetColumn(cb, 0);
            g.Children.Add(cb);

            var lbl = new TextBlock
            {
                Text = $"{lane.Name} ({lane.Notes.Count} hits)",
                Foreground = IvoryBrush,
                FontSize = 13,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(lbl, 1);
            g.Children.Add(lbl);

            var miniPreview = new MidiPreviewControl { Height = 32, VerticalAlignment = VerticalAlignment.Center };
            miniPreview.SetData(lane.Notes, durationSec, "#E59A38");
            Grid.SetColumn(miniPreview, 2);
            g.Children.Add(miniPreview);

            var laneExport = new Button
            {
                Content = $"Export {lane.Name}",
                FontSize = 11.5,
                Padding = new Thickness(10, 4, 10, 4),
                Background = ButtonDarkBrush,
                BorderBrush = DividerBrush,
                Foreground = IvoryBrush,
                CornerRadius = new CornerRadius(5),
                IsEnabled = lane.Notes.Count > 0
            };
            laneExport.Click += async (_, _) => await ExportDrumLaneAsync(drumTrack, lane);
            Grid.SetColumn(laneExport, 3);
            g.Children.Add(laneExport);

            laneBorder.Child = g;
            panel.Children.Add(laneBorder);
        }
        return panel;
    }

    private static Button CreateConsoleToggleButton(string text, string tooltip)
    {
        var btn = new Button
        {
            Content = text,
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            Background = ButtonDarkBrush,
            BorderBrush = ButtonBorderBrush,
            BorderThickness = new Thickness(1),
            Foreground = IvoryBrush,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            CornerRadius = new CornerRadius(6)
        };
        ToolTipService.SetToolTip(btn, tooltip);
        return btn;
    }

    private static void StyleConsoleToggle(Button btn, bool active)
    {
        if (active)
        {
            btn.Background = AmberBgActiveBrush;
            btn.BorderBrush = AmberBrush;
            btn.Foreground = IvoryBrush;
        }
        else
        {
            btn.Background = ButtonDarkBrush;
            btn.BorderBrush = ButtonBorderBrush;
            btn.Foreground = IvoryBrush;
        }
    }

    private static BitmapImage? LoadInstrumentBitmap(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "Assets", "Instruments", fileName);
        if (!File.Exists(path)) return null;
        return new BitmapImage(new Uri(path));
    }

    private void UiTimer_Tick(object? sender, object e)
    {
        if (_currentResult == null) return;

        UpdateTimeReadout();
        double norm = _audio.DurationSeconds > 0 ? _audio.PositionSeconds / _audio.DurationSeconds : 0.0;
        WaveformView.SetProgress(norm);

        PlayPauseIcon.Glyph = _audio.IsPlaying ? "" : "";

        _audio.FlushMetersToModels();
        foreach (var h in _rowHandles)
        {
            h.Meter.SetLevel(h.Track.PeakLevel);
            h.Preview.SetProgress(norm);
        }
    }

    private void UpdateTimeReadout()
    {
        CurrentTimeText.Text = FormatTime(_audio.PositionSeconds);
        TotalTimeText.Text = FormatTime(_audio.DurationSeconds);
    }

    private static string FormatTime(double sec)
    {
        if (sec < 0 || double.IsNaN(sec)) sec = 0;
        var ts = TimeSpan.FromSeconds(sec);
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:00}";
    }

    private void PlayPauseButton_Click(object sender, RoutedEventArgs e)
    {
        if (_audio.IsPlaying)
            _audio.Pause();
        else
            _audio.Play();
        PlayPauseIcon.Glyph = _audio.IsPlaying ? "" : "";
    }

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        _audio.Stop();
        WaveformView.SetProgress(0);
        UpdateTimeReadout();
        PlayPauseIcon.Glyph = "";
    }

    private void OriginalModeButton_Click(object sender, RoutedEventArgs e)
    {
        _audio.ActiveSource = PlaybackSource.Original;
        UpdateSourceToggleVisuals();
    }

    private void MidiModeButton_Click(object sender, RoutedEventArgs e)
    {
        _audio.ActiveSource = PlaybackSource.Midi;
        UpdateSourceToggleVisuals();
    }

    private void UpdateSourceToggleVisuals()
    {
        bool isMidi = _audio.ActiveSource == PlaybackSource.Midi;
        MidiModeButton.Background = isMidi ? AmberBrush : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0));
        MidiModeButton.Foreground = isMidi ? DarkTextBrush : IvoryBrush;
        OriginalModeButton.Background = isMidi ? new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)) : AmberBrush;
        OriginalModeButton.Foreground = isMidi ? IvoryBrush : DarkTextBrush;
    }

    private void BpmTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (double.TryParse(BpmTextBox.Text, out double parsed) && parsed >= 20 && parsed <= 300)
            _bpm = parsed;
        else
            BpmTextBox.Text = _bpm.ToString("0.0");
    }

    private MidiExportOptions GetCurrentExportOptions()
    {
        double bpm = double.TryParse(BpmTextBox.Text, out double b) ? Math.Clamp(b, 20.0, 300.0) : _bpm;
        double offset = double.TryParse(FirstBeatOffsetBox.Text, out double o) ? Math.Max(0.0, o) : 0.0;
        bool writePreview = WritePreviewChoicesCheckBox.IsChecked == true;
        string songName = _currentResult != null
            ? Path.GetFileNameWithoutExtension(_currentResult.SourcePath)
            : "MIDI Grabber";
        return new MidiExportOptions(bpm, offset, writePreview, TimingConverter.DefaultPpq, songName);
    }

    private void UpdateSelectionSummary()
    {
        int selected = _currentResult?.Tracks.Count(t => t.IsSelectedForExport) ?? 0;
        SelectionCountText.Text = selected == 1 ? "1 track selected" : $"{selected} tracks selected";
        bool canExport = selected > 0;
        ExportSelectedTopButton.IsEnabled = canExport;
        ExportSeparateButton.IsEnabled = canExport;
    }

    private async Task ExportSingleTrackAsync(MidiTrackModel track)
    {
        if (_currentResult == null) return;
        string song = Path.GetFileNameWithoutExtension(_currentResult.SourcePath);
        var picker = new FileSavePicker
        {
            SuggestedFileName = FileNameHelper.Sanitize($"{song} - {track.DisplayName}")
        };
        picker.FileTypeChoices.Add("Standard MIDI File", [".mid"]);
        InitPicker(picker);

        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        var bytes = SmfMidiWriter.BuildSingleTrackBytes(track, GetCurrentExportOptions());
        await File.WriteAllBytesAsync(file.Path, bytes);
        StatusTextBlock.Text = $"Exported {file.Name}";
    }

    private async Task ExportDrumLaneAsync(MidiTrackModel drumTrack, DrumLaneModel lane)
    {
        if (_currentResult == null) return;
        string song = Path.GetFileNameWithoutExtension(_currentResult.SourcePath);
        var picker = new FileSavePicker
        {
            SuggestedFileName = FileNameHelper.Sanitize($"{song} - Drums - {lane.Name}")
        };
        picker.FileTypeChoices.Add("Standard MIDI File", [".mid"]);
        InitPicker(picker);

        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        var bytes = SmfMidiWriter.BuildDrumLaneBytes(drumTrack, lane, GetCurrentExportOptions());
        await File.WriteAllBytesAsync(file.Path, bytes);
        StatusTextBlock.Text = $"Exported {file.Name}";
    }

    private async void ExportSelectedCombined_Click(object sender, RoutedEventArgs e)
    {
        if (_currentResult == null) return;
        var selected = _currentResult.Tracks.Where(t => t.IsSelectedForExport).ToList();
        if (selected.Count == 0) return;

        var assignment = SmfMidiWriter.AssignChannels(selected);
        if (assignment.ExceededMelodicChannelLimit)
        {
            var dlg = new ContentDialog
            {
                Title = "More than 15 melodic tracks selected",
                Content = assignment.WarningMessage,
                PrimaryButtonText = "Export Separate Files",
                SecondaryButtonText = "Combine Anyway",
                CloseButtonText = "Cancel",
                XamlRoot = RootGrid.XamlRoot
            };
            var choice = await dlg.ShowAsync();
            if (choice == ContentDialogResult.None) return;
            if (choice == ContentDialogResult.Primary)
            {
                await ExportSeparateTracksCoreAsync(selected);
                return;
            }
        }

        string song = Path.GetFileNameWithoutExtension(_currentResult.SourcePath);
        var picker = new FileSavePicker
        {
            SuggestedFileName = FileNameHelper.Sanitize($"{song} (MIDI Grabber)")
        };
        picker.FileTypeChoices.Add("Standard MIDI File", [".mid"]);
        InitPicker(picker);

        var file = await picker.PickSaveFileAsync();
        if (file == null) return;

        SmfMidiWriter.ExportCombined(file.Path, selected, GetCurrentExportOptions());
        StatusTextBlock.Text = $"Exported combined SMF Type 1: {file.Name}";
    }

    private async void ExportSeparate_Click(object sender, RoutedEventArgs e)
    {
        if (_currentResult == null) return;
        var selected = _currentResult.Tracks.Where(t => t.IsSelectedForExport).ToList();
        if (selected.Count == 0) return;
        await ExportSeparateTracksCoreAsync(selected);
    }

    private async Task ExportSeparateTracksCoreAsync(IReadOnlyList<MidiTrackModel> selected)
    {
        if (_currentResult == null) return;
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        InitPicker(picker);

        var folder = await picker.PickSingleFolderAsync();
        if (folder == null) return;

        string song = Path.GetFileNameWithoutExtension(_currentResult.SourcePath);
        var written = SmfMidiWriter.ExportSeparate(folder.Path, song, selected, GetCurrentExportOptions());
        StatusTextBlock.Text = $"Exported {written.Count} separate aligned .mid files to {folder.Name}";
    }

    private async Task HandleTrackDragStartingAsync(MidiTrackModel track, DragStartingEventArgs args)
    {
        if (_currentResult == null) return;
        var deferral = args.GetDeferral();
        try
        {
            string dragDir = Path.Combine(Path.GetTempPath(), "MidiGrabberDrag");
            Directory.CreateDirectory(dragDir);
            string song = Path.GetFileNameWithoutExtension(_currentResult.SourcePath);
            string fileName = FileNameHelper.Sanitize($"{song} - {track.DisplayName}") + ".mid";
            string tempPath = Path.Combine(dragDir, fileName);

            var bytes = SmfMidiWriter.BuildSingleTrackBytes(track, GetCurrentExportOptions());
            await File.WriteAllBytesAsync(tempPath, bytes);

            var storageFile = await StorageFile.GetFileFromPathAsync(tempPath);
            args.Data.SetStorageItems([storageFile]);
            args.Data.RequestedOperation = DataPackageOperation.Copy;
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task ShowInfoDialogAsync(string title, string message)
    {
        var dlg = new ContentDialog
        {
            Title = title,
            Content = message,
            CloseButtonText = "OK",
            XamlRoot = RootGrid.XamlRoot
        };
        await dlg.ShowAsync();
    }
}
