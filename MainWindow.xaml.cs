using Microsoft.Win32;
using CUETools.Codecs.FLAKE;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using PlaybackState = NAudio.Wave.PlaybackState;

namespace AudioEditor;

public partial class MainWindow : Window
{
    private readonly DispatcherTimer _playbackTimer;
    private readonly List<string> _recentFiles = [];
    private readonly string _recentFilesPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AudioEditor", "recent-files.json");
    private float[]? _samples;
    private int _sampleRate;
    private int _channels;
    private string? _filePath;
    private WaveOutEvent? _output;
    private Stopwatch? _playbackClock;
    private double _playbackStart;
    private double _playhead;
    private AudioDocument? _activeDocument;
    private float[]? _clipboardSamples;
    private int _clipboardSampleRate;
    private int _clipboardChannels;
    private bool _fileOperationInProgress;

    public MainWindow()
    {
        InitializeComponent();
        _playbackTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        _playbackTimer.Tick += PlaybackTimer_Tick;
        LoadRecentFiles();
        RefreshRecentFilesMenu();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            switch (e.Key)
            {
                case Key.Z:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        UndoEdit();
                    return;
                case Key.Y:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        RedoEdit();
                    return;
                case Key.X:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        Cut_Click(this, e);
                    return;
                case Key.K:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        Delete_Click(this, e);
                    return;
                case Key.C:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        Copy_Click(this, e);
                    return;
                case Key.V:
                    e.Handled = true;
                    if (!e.IsRepeat)
                        Paste_Click(this, e);
                    return;
            }
        }

        if (e.Key != Key.Space || _samples is not { Length: > 0 })
            return;

        e.Handled = true;
        if (e.IsRepeat)
            return;

        if (_output?.PlaybackState == PlaybackState.Playing)
            Pause_Click(this, e);
        else
            Play_Click(this, e);
    }

    private void Exit_Click(object sender, RoutedEventArgs e) => Close();

    private async void CloseFile_Click(object sender, RoutedEventArgs e)
    {
        if (_activeDocument is null)
            return;

        await CloseDocumentAsync(_activeDocument);
    }

    private async void CloseTab_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (sender is Button { Tag: AudioDocument document })
            await CloseDocumentAsync(document);
    }

    private async Task CloseDocumentAsync(AudioDocument document)
    {
        if (_fileOperationInProgress || document.Tab is null ||
            !DocumentsTabs.Items.Contains(document.Tab))
            return;

        if (document.IsDirty)
        {
            var result = MessageBox.Show(this,
                $"Vil du gemme ændringer i {Path.GetFileName(document.FilePath)} før lukning?",
                "Luk fil", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (result == MessageBoxResult.Cancel)
                return;
            if (result == MessageBoxResult.Yes &&
                !await SaveDocumentAsync(document, document.FilePath))
                return;
        }

        if (ReferenceEquals(_activeDocument, document))
            StopPlayback();
        if (document.Tab is not null)
            DocumentsTabs.Items.Remove(document.Tab);

        if (DocumentsTabs.Items.Count == 0)
        {
            _activeDocument = null;
            _samples = null;
            _sampleRate = 0;
            _channels = 0;
            _filePath = null;
            _playhead = 0;
            UpdateInterface();
        }
    }

    private void About_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(this,
            "Audio Workshop\n\nÅbn WAV-, MP3- og FLAC-filer i faner og afspil eller redigér lydsporet.",
            "Om Audio Workshop", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void DocumentsTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DocumentsTabs.SelectedItem is not TabItem tab || tab.Tag is not AudioDocument document ||
            ReferenceEquals(_activeDocument, document))
            return;

        StopPlayback();
        _activeDocument = document;
        _samples = document.Samples;
        _sampleRate = document.SampleRate;
        _channels = document.Channels;
        _filePath = document.FilePath;
        _playhead = document.Waveform.Playhead;
        UpdateInterface();
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress)
            return;

        var dialog = new OpenFileDialog
        {
            Title = "Åbn lydfil",
            Filter = "Lydfiler|*.wav;*.mp3;*.flac|Alle filer|*.*"
        };
        if (dialog.ShowDialog(this) != true)
            return;

        await OpenAudioFileAsync(dialog.FileName);
    }

    private async void OpenRecent_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string path })
            await OpenAudioFileAsync(path, fromRecent: true);
    }

    private async Task OpenAudioFileAsync(string path, bool fromRecent = false)
    {
        if (_fileOperationInProgress)
            return;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Filstien kunne ikke åbnes.\n\n{exception.Message}",
                "Kunne ikke åbne fil", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (fromRecent)
        {
            try
            {
                _ = File.GetAttributes(fullPath);
            }
            catch (FileNotFoundException)
            {
                ForgetMissingRecentFile(fullPath);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                ForgetMissingRecentFile(fullPath);
                return;
            }
            catch (Exception exception)
            {
                MessageBox.Show(this, $"Filen kunne ikke åbnes.\n\n{exception.Message}",
                    "Kunne ikke åbne fil", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
        }

        var existingTab = DocumentsTabs.Items
            .OfType<TabItem>()
            .FirstOrDefault(tab => ((AudioDocument)tab.Tag).FilePath.Equals(
                fullPath, StringComparison.OrdinalIgnoreCase));
        if (existingTab is not null)
        {
            DocumentsTabs.SelectedItem = existingTab;
            RememberRecentFile(fullPath);
            return;
        }

        try
        {
            BeginLoadOperation(fullPath);
            IProgress<LoadProgressUpdate> progress = new Progress<LoadProgressUpdate>(update =>
            {
                LoadProgressText.Text = update.Message;
                LoadProgressBar.Value = Math.Clamp(update.Percent, 0, 100);
                LoadProgressPercentText.Text = $"{Math.Round(update.Percent):0}%";
            });
            var loaded = await Task.Run(() =>
            {
                var audio = LoadAudio(fullPath,
                    fraction => progress.Report(new LoadProgressUpdate(
                        "Indlæser lydfil...", fraction * 50)));
                progress.Report(new LoadProgressUpdate("Forbereder bølgeform...", 50));
                var peaks = WaveformView.CreatePeaks(audio.Samples, audio.Channels,
                    fraction => progress.Report(new LoadProgressUpdate(
                        "Forbereder bølgeform...", 50 + fraction * 50)));
                return (Audio: audio, Peaks: peaks);
            });
            LoadProgressText.Text = "Færdiggør...";
            LoadProgressBar.Value = 100;
            LoadProgressPercentText.Text = "100%";
            var waveform = new WaveformView();
            waveform.SetAudio(loaded.Audio.Samples, loaded.Audio.SampleRate,
                loaded.Audio.Channels, loaded.Peaks);
            var scrollBar = new ScrollBar
            {
                Orientation = Orientation.Horizontal,
                Style = (Style)FindResource("WaveformScrollBarStyle")
            };
            var waveformContent = new Grid();
            waveformContent.RowDefinitions.Add(
                new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            waveformContent.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(waveform, 0);
            Grid.SetRow(scrollBar, 1);
            waveformContent.Children.Add(waveform);
            waveformContent.Children.Add(scrollBar);
            var document = new AudioDocument(fullPath, loaded.Audio.Samples,
                loaded.Audio.SampleRate, loaded.Audio.Channels, waveform, scrollBar);
            var tab = new TabItem
            {
                Header = CreateTabHeader(document),
                Content = waveformContent,
                Tag = document
            };
            document.Tab = tab;
            scrollBar.ValueChanged += (_, _) =>
            {
                if (!document.IsUpdatingScrollBar)
                    waveform.SetViewStart(scrollBar.Value);
            };
            waveform.ViewChanged += () => UpdateWaveformScrollBar(document);
            UpdateWaveformScrollBar(document);
            waveform.PlayheadMoved += time => HandlePlayheadMoved(document, time);
            waveform.SelectionChanged += () =>
            {
                if (ReferenceEquals(_activeDocument, document))
                    UpdateEditCommandAvailability();
            };
            DocumentsTabs.Items.Add(tab);
            DocumentsTabs.SelectedItem = tab;
            StatusText.Text = $"Indlæst: {Path.GetFileName(fullPath)}";
            RememberRecentFile(fullPath);
        }
        catch (FileNotFoundException) when (fromRecent)
        {
            ForgetMissingRecentFile(fullPath);
        }
        catch (DirectoryNotFoundException) when (fromRecent)
        {
            ForgetMissingRecentFile(fullPath);
        }
        catch (Exception exception)
        {
            if (fromRecent && !File.Exists(fullPath))
            {
                ForgetMissingRecentFile(fullPath);
                return;
            }

            StatusText.Text = $"Kunne ikke åbne: {Path.GetFileName(fullPath)}";
            MessageBox.Show(this, $"Filen kunne ikke åbnes.\n\n{exception.Message}",
                "Kunne ikke åbne fil", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndFileOperation();
        }
    }

    private void LoadRecentFiles()
    {
        if (!File.Exists(_recentFilesPath))
            return;

        try
        {
            var paths = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(_recentFilesPath)) ?? [];
            foreach (var path in paths)
            {
                if (string.IsNullOrWhiteSpace(path))
                    continue;

                var fullPath = Path.GetFullPath(path);
                if (!_recentFiles.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
                    _recentFiles.Add(fullPath);
                if (_recentFiles.Count == 10)
                    break;
            }
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Kunne ikke indlæse seneste filer: {exception.Message}";
        }
    }

    private void RememberRecentFile(string path)
    {
        _recentFiles.RemoveAll(recentPath =>
            recentPath.Equals(path, StringComparison.OrdinalIgnoreCase));
        _recentFiles.Insert(0, path);
        if (_recentFiles.Count > 10)
            _recentFiles.RemoveRange(10, _recentFiles.Count - 10);

        RefreshRecentFilesMenu();
        var persistenceError = PersistRecentFiles();
        if (persistenceError is not null)
            StatusText.Text = $"Filen blev åbnet, men listen over seneste filer kunne ikke gemmes: {persistenceError.Message}";
    }

    private void ForgetMissingRecentFile(string path)
    {
        _recentFiles.RemoveAll(recentPath =>
            recentPath.Equals(path, StringComparison.OrdinalIgnoreCase));
        RefreshRecentFilesMenu();

        var persistenceError = PersistRecentFiles();
        StatusText.Text = persistenceError is null
            ? $"Filen findes ikke længere og er fjernet fra Open recent: {Path.GetFileName(path)}"
            : $"Filen findes ikke længere og er fjernet fra listen, men ændringen kunne ikke gemmes: {persistenceError.Message}";
        var message = $"Filen findes ikke længere:\n{path}\n\nDen er fjernet fra Open recent.";
        if (persistenceError is not null)
            message += $"\n\nListen over seneste filer kunne ikke gemmes: {persistenceError.Message}";
        MessageBox.Show(this, message, "Filen findes ikke længere",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private Exception? PersistRecentFiles()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_recentFilesPath)!);
            File.WriteAllText(_recentFilesPath, JsonSerializer.Serialize(_recentFiles));
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private void RefreshRecentFilesMenu()
    {
        OpenRecentMenuItem.Items.Clear();
        var itemStyle = (Style)FindResource("SubmenuItemStyle");
        if (_recentFiles.Count == 0)
        {
            OpenRecentMenuItem.Items.Add(new MenuItem
            {
                Header = "Ingen nylige filer",
                IsEnabled = false,
                Style = itemStyle
            });
            return;
        }

        foreach (var path in _recentFiles)
        {
            var item = new MenuItem
            {
                Header = Path.GetFileName(path).Replace("&", "&&"),
                Tag = path,
                ToolTip = path,
                Style = itemStyle
            };
            item.Click += OpenRecent_Click;
            OpenRecentMenuItem.Items.Add(item);
        }
    }

    private (float[] Samples, int SampleRate, int Channels) LoadAudio(
        string path, Action<double>? reportProgress = null)
    {
        if (Path.GetExtension(path).Equals(".flac", StringComparison.OrdinalIgnoreCase))
            return LoadFlac(path, reportProgress);

        using var reader = new AudioFileReader(path);
        var sampleRate = reader.WaveFormat.SampleRate;
        var channels = reader.WaveFormat.Channels;
        ISampleProvider provider = reader;

        var data = new List<float>();
        var buffer = new float[8192 * channels];
        var totalSamples = reader.Length / sizeof(float);
        long loadedSamples = 0;
        var lastReportedPercent = -1;
        int read;
        while ((read = provider.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
                data.Add(buffer[i]);

            loadedSamples += read;
            ReportProgress();
        }

        var samples = data.ToArray();
        if (samples.Length == 0)
            throw new InvalidDataException("Filen indeholder ingen lyddata.");
        reportProgress?.Invoke(1);
        return (samples, sampleRate, channels);

        void ReportProgress()
        {
            if (reportProgress is null || totalSamples <= 0)
                return;

            var percent = (int)Math.Clamp(loadedSamples * 100d / totalSamples, 0, 100);
            if (percent <= lastReportedPercent)
                return;

            lastReportedPercent = percent;
            reportProgress(percent / 100d);
        }
    }

    private (float[] Samples, int SampleRate, int Channels) LoadFlac(
        string path, Action<double>? reportProgress = null)
    {
        var decoder = new FlakeReader(path, null);
        try
        {
            var pcm = decoder.PCM;
            var channels = pcm.ChannelCount;
            var scale = Math.Pow(2, pcm.BitsPerSample - 1);
            var data = new List<float>();
            var buffer = new AudioBuffer(pcm, 4096);
            var totalFrames = decoder.Length;
            long loadedFrames = 0;
            var lastReportedPercent = -1;
            int read;
            while ((read = decoder.Read(buffer, 4096)) > 0)
            {
                var samples = buffer.Samples;
                for (var frame = 0; frame < read; frame++)
                {
                    for (var channel = 0; channel < channels; channel++)
                        data.Add((float)(samples[frame, channel] / scale));
                }

                loadedFrames += read;
                ReportProgress();
            }

            var decodedSamples = data.ToArray();
            if (decodedSamples.Length == 0)
                throw new InvalidDataException("Filen indeholder ingen lyddata.");
            reportProgress?.Invoke(1);
            return (decodedSamples, pcm.SampleRate, channels);

            void ReportProgress()
            {
                if (reportProgress is null || totalFrames <= 0)
                    return;

                var percent = (int)Math.Clamp(loadedFrames * 100d / totalFrames, 0, 100);
                if (percent <= lastReportedPercent)
                    return;

                lastReportedPercent = percent;
                reportProgress(percent / 100d);
            }
        }
        finally
        {
            decoder.Close();
        }
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_samples is not { Length: > 0 })
            return;

        if (_output?.PlaybackState == PlaybackState.Paused)
        {
            _output.Play();
            _playbackClock?.Start();
            PauseButton.IsEnabled = true;
            StopButton.IsEnabled = true;
            return;
        }

        if (_output?.PlaybackState == PlaybackState.Playing)
            return;

        StopPlayback();
        var startSample = Math.Clamp((int)(_playhead * _sampleRate * _channels), 0, _samples.Length);
        var provider = new ArraySampleProvider(_samples, startSample, _sampleRate, _channels);
        _output = new WaveOutEvent();
        _output.Init(new SampleToWaveProvider16(provider));
        _output.Play();
        _playbackStart = _playhead;
        _playbackClock = Stopwatch.StartNew();
        _playbackTimer.Start();
        PauseButton.IsEnabled = true;
        StopButton.IsEnabled = true;
    }

    private void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (_output?.PlaybackState != PlaybackState.Playing)
            return;

        _output.Pause();
        _playbackClock?.Stop();
        PauseButton.IsEnabled = false;
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        StopPlayback();
        _playhead = 0;
        _activeDocument?.Waveform.SetPlayhead(_playhead);
        PositionText.Text = FormatTime(_playhead);
    }

    private void StopPlayback()
    {
        _playbackTimer.Stop();
        _playbackClock?.Stop();
        _playbackClock = null;
        _output?.Stop();
        _output?.Dispose();
        _output = null;
        PauseButton.IsEnabled = false;
        StopButton.IsEnabled = false;
    }

    private void PlaybackTimer_Tick(object? sender, EventArgs e)
    {
        if (_samples is null || _playbackClock is null)
            return;

        _playhead = Math.Min(_samples.Length / (double)_channels / _sampleRate,
            _playbackStart + _playbackClock.Elapsed.TotalSeconds);
        _activeDocument?.Waveform.SetPlayhead(_playhead);
        PositionText.Text = FormatTime(_playhead);
        if (_output?.PlaybackState == PlaybackState.Stopped)
            StopPlayback();
    }

    private void HandlePlayheadMoved(AudioDocument document, double time)
    {
        if (!ReferenceEquals(_activeDocument, document))
            return;

        _playhead = time;
        PositionText.Text = FormatTime(_playhead);
    }

    private void Cut_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || !TryGetSelectionFrames(out var startFrame, out var endFrame))
            return;

        CopySelection(startFrame, endFrame);
        DeleteSelection(startFrame, endFrame);
    }

    private void Undo_Click(object sender, RoutedEventArgs e) => UndoEdit();

    private void Redo_Click(object sender, RoutedEventArgs e) => RedoEdit();

    private void UndoEdit()
    {
        if (_fileOperationInProgress || _activeDocument is not { UndoHistory.Count: > 0 } document)
            return;

        StopPlayback();
        document.RedoHistory.Push(CaptureEditState(document));
        RestoreEditState(document, document.UndoHistory.Pop());
        StatusText.Text = $"Fortryd: {Path.GetFileName(document.FilePath)}";
    }

    private void RedoEdit()
    {
        if (_fileOperationInProgress || _activeDocument is not { RedoHistory.Count: > 0 } document)
            return;

        StopPlayback();
        document.UndoHistory.Push(CaptureEditState(document));
        RestoreEditState(document, document.RedoHistory.Pop());
        StatusText.Text = $"Gentag: {Path.GetFileName(document.FilePath)}";
    }

    private void RecordEdit(AudioDocument document)
    {
        document.UndoHistory.Push(CaptureEditState(document));
        document.RedoHistory.Clear();
    }

    private static AudioEditState CaptureEditState(AudioDocument document) =>
        new(document.Samples, document.Waveform.Playhead, document.Waveform.HasSelection,
            document.Waveform.SelectionStart, document.Waveform.SelectionEnd);

    private void RestoreEditState(AudioDocument document, AudioEditState state)
    {
        document.Samples = state.Samples;
        document.IsDirty = !ReferenceEquals(state.Samples, document.SavedSamples);
        document.Waveform.SetAudioPreservingView(
            state.Samples, document.SampleRate, document.Channels);
        document.Waveform.SetPlayhead(state.Playhead);
        if (state.HasSelection)
            document.Waveform.SetSelection(state.SelectionStart, state.SelectionEnd);
        else
            document.Waveform.ClearSelection();

        _samples = state.Samples;
        _sampleRate = document.SampleRate;
        _channels = document.Channels;
        _filePath = document.FilePath;
        _playhead = state.Playhead;
        UpdateTabHeader(document);
        UpdateInterface();
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || !TryGetSelectionFrames(out var startFrame, out var endFrame))
            return;

        DeleteSelection(startFrame, endFrame);
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || !TryGetSelectionFrames(out var startFrame, out var endFrame))
            return;

        CopySelection(startFrame, endFrame);
        UpdateEditCommandAvailability();
    }

    private void Normalize_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || _activeDocument is null ||
            _samples is not { Length: > 0 })
            return;

        var waveform = _activeDocument.Waveform;
        var hasSelection = waveform.HasSelection;
        int startFrame;
        int endFrame;
        if (hasSelection)
        {
            if (!TryGetSelectionFrames(out startFrame, out endFrame))
            {
                StatusText.Text = "Markeringen indeholder ingen lydsamples.";
                return;
            }
        }
        else
        {
            startFrame = 0;
            endFrame = _samples.Length / _channels;
        }

        var dialog = new NormalizeDialog { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        var startSample = startFrame * _channels;
        var endSample = endFrame * _channels;
        var channelPeaks = new double[_channels];
        for (var index = startSample; index < endSample; index++)
        {
            var channel = index % _channels;
            channelPeaks[channel] = Math.Max(channelPeaks[channel], Math.Abs(_samples[index]));
        }

        var hasSignal = false;
        var overallPeak = 0d;
        for (var channel = 0; channel < _channels; channel++)
        {
            if (channelPeaks[channel] > 0)
                hasSignal = true;
            overallPeak = Math.Max(overallPeak, channelPeaks[channel]);
        }

        if (!hasSignal)
        {
            StatusText.Text = "Lyden er lydløs og kan ikke normaliseres.";
            return;
        }

        var targetPeak = dialog.VolumePercent / 100d;
        var gains = new double[_channels];
        var needsNormalization = false;
        if (dialog.NormalizeChannelsTogether)
        {
            var gain = targetPeak / overallPeak;
            for (var channel = 0; channel < _channels; channel++)
            {
                gains[channel] = gain;
            }
            needsNormalization = gain != 1d;
        }
        else
        {
            for (var channel = 0; channel < _channels; channel++)
            {
                gains[channel] = channelPeaks[channel] == 0
                    ? 1
                    : targetPeak / channelPeaks[channel];
                needsNormalization |= gains[channel] != 1d;
            }
        }

        if (!needsNormalization)
        {
            StatusText.Text = "Lyden er allerede normaliseret.";
            return;
        }

        var normalizedSamples = (float[])_samples.Clone();
        for (var index = startSample; index < endSample; index++)
        {
            var channel = index % _channels;
            normalizedSamples[index] =
                (float)Math.Clamp(_samples[index] * gains[channel], -1d, 1d);
        }

        StopPlayback();
        var document = _activeDocument;
        var playhead = waveform.Playhead;
        var selectionStart = waveform.SelectionStart;
        var selectionEnd = waveform.SelectionEnd;
        RecordEdit(document);
        document.Samples = normalizedSamples;
        document.IsDirty = true;
        _samples = normalizedSamples;
        waveform.SetAudioPreservingView(normalizedSamples, _sampleRate, _channels);
        waveform.SetPlayhead(playhead);
        if (hasSelection)
            waveform.SetSelection(selectionStart, selectionEnd);

        UpdateTabHeader(document);
        UpdateInterface();
        StatusText.Text = hasSelection
            ? "Markeret udsnit er normaliseret."
            : "Lydsporet er normaliseret.";
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || _activeDocument is null || _samples is null ||
            _clipboardSamples is not { Length: > 0 })
            return;

        try
        {
            StopPlayback();
            var insertedSamples = ConvertClipboard(
                _clipboardSamples, _clipboardSampleRate, _clipboardChannels,
                _sampleRate, _channels);
            if (insertedSamples.Length == 0)
                return;

            var frameCount = _samples.Length / _channels;
            var hasSelection = TryGetSelectionFrames(out var startFrame, out var endFrame);
            if (!hasSelection)
            {
                startFrame = Math.Clamp((int)Math.Round(_playhead * _sampleRate), 0, frameCount);
                endFrame = startFrame;
            }

            var startSample = startFrame * _channels;
            var endSample = endFrame * _channels;
            var combined = new float[_samples.Length - (endSample - startSample) + insertedSamples.Length];
            Array.Copy(_samples, 0, combined, 0, startSample);
            Array.Copy(insertedSamples, 0, combined, startSample, insertedSamples.Length);
            Array.Copy(_samples, endSample, combined, startSample + insertedSamples.Length,
                _samples.Length - endSample);

            var document = _activeDocument;
            RecordEdit(document);
            document.Samples = combined;
            document.IsDirty = true;
            _samples = combined;
            _playhead = (double)startFrame / _sampleRate +
                (double)insertedSamples.Length / _channels / _sampleRate;
            document.Waveform.SetAudioPreservingView(combined, _sampleRate, _channels);
            document.Waveform.SetPlayhead(_playhead);
            document.Waveform.SetSelection(
                (double)startFrame / _sampleRate, _playhead);
            UpdateTabHeader(document);
            UpdateInterface();
            StatusText.Text = $"Indsat lyd: {Path.GetFileName(document.FilePath)}";
        }
        catch (Exception exception)
        {
            MessageBox.Show(this, $"Lyden kunne ikke indsættes.\n\n{exception.Message}",
                "Paste-fejl", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private bool TryGetSelectionFrames(out int startFrame, out int endFrame)
    {
        startFrame = 0;
        endFrame = 0;
        if (_activeDocument is null || _samples is null ||
            !_activeDocument.Waveform.HasSelection)
            return false;

        var frameCount = _samples.Length / _channels;
        startFrame = Math.Clamp(
            (int)Math.Floor(_activeDocument.Waveform.SelectionStart * _sampleRate), 0, frameCount);
        endFrame = Math.Clamp(
            (int)Math.Ceiling(_activeDocument.Waveform.SelectionEnd * _sampleRate),
            startFrame, frameCount);
        return endFrame > startFrame;
    }

    private void CopySelection(int startFrame, int endFrame)
    {
        var startSample = startFrame * _channels;
        var sampleCount = (endFrame - startFrame) * _channels;
        _clipboardSamples = new float[sampleCount];
        Array.Copy(_samples!, startSample, _clipboardSamples, 0, sampleCount);
        _clipboardSampleRate = _sampleRate;
        _clipboardChannels = _channels;
        StatusText.Text = $"Kopieret udsnit: {FormatTime((double)(endFrame - startFrame) / _sampleRate)}";
    }

    private void DeleteSelection(int startFrame, int endFrame)
    {
        StopPlayback();
        var startSample = startFrame * _channels;
        var endSample = endFrame * _channels;
        var remaining = new float[_samples!.Length - (endSample - startSample)];
        Array.Copy(_samples, 0, remaining, 0, startSample);
        Array.Copy(_samples, endSample, remaining, startSample, _samples.Length - endSample);

        var document = _activeDocument!;
        RecordEdit(document);
        document.Samples = remaining;
        document.IsDirty = true;
        _samples = remaining;
        _playhead = (double)startFrame / _sampleRate;
        document.Waveform.SetAudioPreservingView(remaining, _sampleRate, _channels);
        document.Waveform.SetPlayhead(_playhead);
        document.Waveform.ClearSelection();
        UpdateTabHeader(document);
        UpdateInterface();
        StatusText.Text = $"Slettet udsnit: {Path.GetFileName(document.FilePath)}";
    }

    private static float[] ConvertClipboard(
        float[] samples, int sourceRate, int sourceChannels, int targetRate, int targetChannels)
    {
        var sourceFrames = samples.Length / sourceChannels;
        var mappedSamples = new float[sourceFrames * targetChannels];
        for (var frame = 0; frame < sourceFrames; frame++)
        {
            for (var targetChannel = 0; targetChannel < targetChannels; targetChannel++)
            {
                if (sourceChannels == targetChannels || sourceChannels == 1)
                {
                    var sourceChannel = sourceChannels == 1 ? 0 : targetChannel;
                    mappedSamples[frame * targetChannels + targetChannel] =
                        samples[frame * sourceChannels + sourceChannel];
                }
                else if (targetChannels == 1)
                {
                    var sum = 0f;
                    for (var sourceChannel = 0; sourceChannel < sourceChannels; sourceChannel++)
                        sum += samples[frame * sourceChannels + sourceChannel];
                    mappedSamples[frame] = sum / sourceChannels;
                }
                else if (sourceChannels > targetChannels)
                {
                    var sum = 0f;
                    var count = 0;
                    for (var sourceChannel = targetChannel;
                         sourceChannel < sourceChannels;
                         sourceChannel += targetChannels)
                    {
                        sum += samples[frame * sourceChannels + sourceChannel];
                        count++;
                    }

                    mappedSamples[frame * targetChannels + targetChannel] = sum / count;
                }
                else
                {
                    mappedSamples[frame * targetChannels + targetChannel] =
                        targetChannel < sourceChannels
                            ? samples[frame * sourceChannels + targetChannel]
                            : 0;
                }
            }
        }

        if (sourceRate == targetRate)
            return mappedSamples;

        var sourceProvider = new ArraySampleProvider(mappedSamples, 0, sourceRate, targetChannels);
        var resampler = new WdlResamplingSampleProvider(sourceProvider, targetRate);
        var converted = new List<float>();
        var buffer = new float[8192 * targetChannels];
        int read;
        while ((read = resampler.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var index = 0; index < read; index++)
                converted.Add(buffer[index]);
        }

        return converted.ToArray();
    }

    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || _activeDocument is null || !_activeDocument.IsDirty)
            return;

        var document = _activeDocument;
        var confirm = MessageBox.Show(this,
            $"Dette overskriver den eksisterende fil:\n{document.FilePath}\n\nVil du fortsætte?",
            "Bekræft overskrivning", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            await SaveDocumentAsync(document, document.FilePath);
    }

    private async void SaveAs_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || _activeDocument is null)
            return;

        var document = _activeDocument;
        var dialog = new SaveFileDialog
        {
            Title = "Gem lydspor som",
            FileName = Path.GetFileNameWithoutExtension(document.FilePath),
            Filter = "WAV (tabsfri)|*.wav|MP3|*.mp3|FLAC (tabsfri)|*.flac",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) == true)
            await SaveDocumentAsync(document, Path.GetFullPath(dialog.FileName));
    }

    private async void SaveSelectionAs_Click(object sender, RoutedEventArgs e)
    {
        if (_fileOperationInProgress || _activeDocument is null ||
            !TryGetSelectionFrames(out var startFrame, out var endFrame))
            return;

        var document = _activeDocument;
        var sampleStart = startFrame * document.Channels;
        var sampleEnd = endFrame * document.Channels;
        var sourceExtension = Path.GetExtension(document.FilePath);
        var filterIndex = sourceExtension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) ? 2 :
            sourceExtension.Equals(".flac", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
        var dialog = new SaveFileDialog
        {
            Title = "Gem markering som",
            FileName = $"{Path.GetFileNameWithoutExtension(document.FilePath)}-selection",
            Filter = "WAV (tabsfri)|*.wav|MP3|*.mp3|FLAC (tabsfri)|*.flac",
            FilterIndex = filterIndex,
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        var path = Path.GetFullPath(dialog.FileName);
        BeginFileOperation($"Gemmer markering: {Path.GetFileName(path)}");
        try
        {
            var samples = document.Samples;
            var sampleRate = document.SampleRate;
            var channels = document.Channels;
            await Task.Run(() => WriteAudioFile(path, samples, sampleRate, channels,
                sampleStart, sampleEnd));
            StatusText.Text = $"Gemt markering: {Path.GetFileName(path)}";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Kunne ikke gemme markering: {Path.GetFileName(path)}";
            MessageBox.Show(this, $"Markeringen kunne ikke gemmes.\n\n{exception.Message}",
                "Gem-fejl", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            EndFileOperation();
        }
    }

    private async Task<bool> SaveDocumentAsync(AudioDocument document, string path)
    {
        if (_fileOperationInProgress)
            return false;

        BeginFileOperation($"Gemmer: {Path.GetFileName(path)}");
        try
        {
            var samples = document.Samples;
            var sampleRate = document.SampleRate;
            var channels = document.Channels;
            await Task.Run(() => WriteAudioFile(path, samples, sampleRate, channels,
                0, samples.Length));
            document.FilePath = path;
            document.SavedSamples = samples;
            document.IsDirty = false;
            UpdateTabHeader(document);
            if (ReferenceEquals(_activeDocument, document))
            {
                _filePath = path;
                SaveMenuItem.IsEnabled = false;
            }
            StatusText.Text = $"Gemt: {Path.GetFileName(path)}";
            return true;
        }
        catch (Exception exception)
        {
            StatusText.Text = $"Kunne ikke gemme: {Path.GetFileName(path)}";
            MessageBox.Show(this, $"Filen kunne ikke gemmes.\n\n{exception.Message}",
                "Gem-fejl", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
        finally
        {
            EndFileOperation();
        }
    }

    private void BeginFileOperation(string status)
    {
        _fileOperationInProgress = true;
        StatusText.Text = status;
        OperationProgress.Visibility = Visibility.Visible;
        MainMenu.IsEnabled = false;
        DocumentsTabs.IsEnabled = false;
    }

    private void BeginLoadOperation(string path)
    {
        BeginFileOperation($"Åbner: {Path.GetFileName(path)}");
        OperationProgress.Visibility = Visibility.Collapsed;
        LoadProgressText.Text = "Indlæser lydfil...";
        LoadProgressBar.Value = 0;
        LoadProgressPercentText.Text = "0%";
        LoadProgressPopup.Visibility = Visibility.Visible;
    }

    private void EndFileOperation()
    {
        OperationProgress.Visibility = Visibility.Collapsed;
        LoadProgressPopup.Visibility = Visibility.Collapsed;
        MainMenu.IsEnabled = true;
        DocumentsTabs.IsEnabled = true;
        _fileOperationInProgress = false;
    }

    private static void UpdateWaveformScrollBar(AudioDocument document)
    {
        var waveform = document.Waveform;
        var scrollBar = document.ScrollBar;
        var extent = Math.Max(waveform.Duration, 0.02);
        var viewport = Math.Clamp(waveform.ViewDuration, 0, extent);
        var maximum = extent - viewport;

        document.IsUpdatingScrollBar = true;
        try
        {
            scrollBar.Minimum = 0;
            scrollBar.Maximum = maximum;
            scrollBar.ViewportSize = viewport;
            scrollBar.SmallChange = Math.Max(viewport / 10, 0.001);
            scrollBar.LargeChange = Math.Max(viewport * 0.9, 0.001);
            scrollBar.Value = Math.Clamp(waveform.ViewStart, 0, maximum);
            scrollBar.IsEnabled = waveform.HasAudio && waveform.Duration > waveform.ViewDuration;
        }
        finally
        {
            document.IsUpdatingScrollBar = false;
        }
    }

    private static void WriteAudioFile(
        string path, float[] samples, int sampleRate, int channels, int start, int end)
    {
        var extension = Path.GetExtension(path);
        if (extension.Equals(".flac", StringComparison.OrdinalIgnoreCase))
        {
            WriteFlacFile(path, samples, sampleRate, channels, start, end);
            return;
        }

        var provider = new ArraySampleProvider(samples, start, sampleRate, channels, end);
        var waveProvider = new SampleToWaveProvider16(provider);
        if (extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            MediaFoundationEncoder.EncodeToMp3(waveProvider, path, 192000);
        else if (extension.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            WaveFileWriter.CreateWaveFile(path, waveProvider);
        else
            throw new NotSupportedException($"Filformatet '{extension}' understøttes ikke.");
    }

    private static void WriteFlacFile(
        string path, float[] sourceSamples, int sampleRate, int channels, int start, int end)
    {
        var frames = (end - start) / channels;
        var pcm = new AudioPCMConfig(16, channels, sampleRate,
            AudioPCMConfig.GetDefaultChannelMask(channels));
        var settings = new FlakeWriterSettings { PCM = pcm, DoMD5 = true, EncoderMode = "7" };
        var writer = new FlakeWriter(path, settings);
        writer.FinalSampleCount = frames;

        try
        {
            const int bufferFrames = 4096;
            var position = start;
            while (position < end)
            {
                var frameCount = Math.Min(bufferFrames, (end - position) / channels);
                var samples = new int[frameCount, channels];
                for (var frame = 0; frame < frameCount; frame++)
                {
                    for (var channel = 0; channel < channels; channel++)
                    {
                        var sample = Math.Clamp(sourceSamples[position++], -1f, 1f);
                        samples[frame, channel] = (int)Math.Round(sample * 32767);
                    }
                }

                writer.Write(new AudioBuffer(pcm, samples, frameCount));
            }

            writer.Close();
        }
        catch
        {
            writer.Delete();
            throw;
        }
    }

    private void UpdateInterface()
    {
        var hasAudio = _samples is { Length: > 0 };
        FormatText.Text = hasAudio ? $"{_sampleRate:N0} Hz  ·  {_channels} kanal(er)" : "";
        PlayButton.IsEnabled = hasAudio;
        PauseButton.IsEnabled = false;
        StopButton.IsEnabled = false;
        SaveMenuItem.IsEnabled = _activeDocument?.IsDirty == true;
        SaveAsMenuItem.IsEnabled = _activeDocument is not null;
        SaveSelectionAsMenuItem.IsEnabled = false;
        CloseMenuItem.IsEnabled = _activeDocument is not null;
        PositionText.Text = FormatTime(_playhead);
        UpdateEditCommandAvailability();
    }

    private void UpdateEditCommandAvailability()
    {
        var waveform = _activeDocument?.Waveform;
        var hasSelection = waveform?.HasSelection == true &&
            TryGetSelectionFrames(out _, out _);
        UndoMenuItem.IsEnabled = _activeDocument?.UndoHistory.Count > 0;
        RedoMenuItem.IsEnabled = _activeDocument?.RedoHistory.Count > 0;
        CutMenuItem.IsEnabled = hasSelection;
        DeleteMenuItem.IsEnabled = hasSelection;
        CopyMenuItem.IsEnabled = hasSelection;
        SaveSelectionAsMenuItem.IsEnabled = hasSelection;
        PasteMenuItem.IsEnabled = _activeDocument is not null &&
            _clipboardSamples is { Length: > 0 };
        NormalizeMenuItem.IsEnabled = _samples is { Length: > 0 };

        if (waveform?.HasSelection == true)
        {
            SelectionInfoText.Text =
                $"Start {FormatTime(waveform.SelectionStart)}  Stop {FormatTime(waveform.SelectionEnd)}" +
                $"  Længde {FormatTime(waveform.SelectionEnd - waveform.SelectionStart)}";
            SelectionInfoText.Visibility = Visibility.Visible;
        }
        else
        {
            SelectionInfoText.Visibility = Visibility.Collapsed;
        }
    }

    private static void UpdateTabHeader(AudioDocument document)
    {
        if (document.Tab is not null)
            document.TabTitle.Text =
                Path.GetFileName(document.FilePath) + (document.IsDirty ? " *" : "");
    }

    private UIElement CreateTabHeader(AudioDocument document)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        document.TabTitle = new TextBlock
        {
            Text = Path.GetFileName(document.FilePath),
            VerticalAlignment = VerticalAlignment.Center
        };
        header.Children.Add(document.TabTitle);

        var closeButton = new Button
        {
            Content = "×",
            Tag = document,
            ToolTip = "Luk fane",
            Style = (Style)FindResource("TabCloseButtonStyle")
        };
        closeButton.Click += CloseTab_Click;
        header.Children.Add(closeButton);
        return header;
    }

    private static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
    }

    private sealed class AudioDocument
    {
        public AudioDocument(string filePath, float[] samples, int sampleRate, int channels,
            WaveformView waveform, ScrollBar scrollBar)
        {
            FilePath = filePath;
            Samples = samples;
            SavedSamples = samples;
            SampleRate = sampleRate;
            Channels = channels;
            Waveform = waveform;
            ScrollBar = scrollBar;
        }

        public string FilePath { get; set; }
        public float[] Samples { get; set; }
        public float[] SavedSamples { get; set; }
        public int SampleRate { get; }
        public int Channels { get; }
        public WaveformView Waveform { get; }
        public ScrollBar ScrollBar { get; }
        public Stack<AudioEditState> UndoHistory { get; } = new();
        public Stack<AudioEditState> RedoHistory { get; } = new();
        public bool IsDirty { get; set; }
        public bool IsUpdatingScrollBar { get; set; }
        public TabItem? Tab { get; set; }
        public TextBlock TabTitle { get; set; } = new();
    }

    private sealed record LoadProgressUpdate(string Message, double Percent);

    private sealed record AudioEditState(
        float[] Samples,
        double Playhead,
        bool HasSelection,
        double SelectionStart,
        double SelectionEnd);

    protected override void OnClosed(EventArgs e)
    {
        StopPlayback();
        base.OnClosed(e);
    }
}

internal sealed class ArraySampleProvider : ISampleProvider
{
    private readonly float[] _samples;
    private readonly int _end;
    private int _position;

    public ArraySampleProvider(float[] samples, int start, int sampleRate, int channels, int? end = null)
    {
        _samples = samples;
        _position = start;
        _end = Math.Clamp(end ?? samples.Length, start, samples.Length);
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buffer, int offset, int count)
    {
        var samplesToCopy = Math.Min(count, _end - _position);
        Array.Copy(_samples, _position, buffer, offset, samplesToCopy);
        _position += samplesToCopy;
        return samplesToCopy;
    }
}
