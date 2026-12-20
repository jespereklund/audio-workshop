using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace AudioEditor;

public sealed class WaveformView : FrameworkElement
{
    private const int PeakLevelCount = 4;
    private const int BasePeakFrames = 16;
    private const double SampleDetailFramesPerPixel = 2;
    private const int MaxPeaksPerPixel = 4;
    private const int WaveformTileWidth = 256;
    private const int ZoomLevelsPerOctave = 96;
    private const int MaxCachedWaveformTiles = 256;
    private WaveformPeakLevel[] _peakLevels = [];
    private readonly Dictionary<WaveformTileKey, CachedWaveformTile> _waveformTiles = [];
    private float[] _samples = [];
    private int _channels;
    private double _duration;
    private int _sampleRate;
    private double _viewStart;
    private double _viewDuration = 1;
    private double _playhead;
    private double _selectionStart;
    private double _selectionEnd;
    private double _selectionAnchor;
    private bool _hasSelection;
    private bool _selectionDragging;
    private bool _selectionDragMoved;
    private bool _panning;
    private Point _lastMousePosition;
    private DrawingGroup? _viewBackgroundCache;
    private long _tileCacheAccess;

    public event Action<double>? PlayheadMoved;
    public event Action? SelectionChanged;
    public event Action? ViewChanged;

    public bool HasAudio => _duration > 0;
    public double Duration => _duration;
    public double ViewStart => _viewStart;
    public double ViewDuration => _viewDuration;
    public double Playhead => _playhead;
    public bool HasSelection => _hasSelection && _selectionEnd > _selectionStart;
    public double SelectionStart => _selectionStart;
    public double SelectionEnd => _selectionEnd;

    public WaveformView()
    {
        Focusable = true;
        ClipToBounds = true;
        MouseDown += HandleMouseDown;
        MouseMove += HandleMouseMove;
        MouseUp += HandleMouseUp;
        MouseWheel += HandleMouseWheel;
        SizeChanged += (_, _) =>
        {
            _viewBackgroundCache = null;
            InvalidateVisual();
        };
    }

    internal sealed record WaveformPeakLevel(
        int FramesPerPeak,
        float[][] Minimum,
        float[][] Maximum,
        int[][] MinimumFrame,
        int[][] MaximumFrame);

    private readonly record struct WaveformTileKey(long ZoomLevel, long TileIndex, double Height);
    private readonly record struct CachedWaveformTile(DrawingGroup Drawing, long LastAccess);

    public void SetAudio(float[] samples, int sampleRate, int channels)
    {
        SetAudio(samples, sampleRate, channels, CreatePeaks(samples, channels));
    }

    public void SetAudioPreservingView(float[] samples, int sampleRate, int channels)
    {
        var viewStart = _viewStart;
        var viewDuration = _viewDuration;
        SetAudio(samples, sampleRate, channels);
        SetView(viewStart, viewDuration);
    }

    internal void SetAudio(
        float[] samples,
        int sampleRate,
        int channels,
        WaveformPeakLevel[] peaks)
    {
        var hadSelection = HasSelection;
        _samples = samples;
        _channels = channels;
        _sampleRate = sampleRate;
        _duration = (double)samples.Length / channels / sampleRate;
        _peakLevels = peaks;
        _waveformTiles.Clear();
        _viewBackgroundCache = null;
        _playhead = 0;
        _hasSelection = false;
        if (hadSelection)
            SelectionChanged?.Invoke();
        Fit();
    }

    internal static WaveformPeakLevel[] CreatePeaks(
        float[] samples, int channels, Action<double>? reportProgress = null)
    {
        var frames = samples.Length / channels;
        var levels = new WaveformPeakLevel[PeakLevelCount];
        var totalWork = 0L;
        if (reportProgress is not null)
        {
            totalWork = (long)frames * channels;
            for (var levelIndex = 1; levelIndex < PeakLevelCount; levelIndex++)
            {
                var previousFramesPerPeak = BasePeakFrames << ((levelIndex - 1) * 2);
                var previousPeakCount =
                    (frames + previousFramesPerPeak - 1) / previousFramesPerPeak;
                totalWork += (long)previousPeakCount * channels;
            }
        }

        long completedWork = 0;
        var lastReportedPercent = -1;
        for (var levelIndex = 0; levelIndex < levels.Length; levelIndex++)
        {
            var framesPerPeak = BasePeakFrames << (levelIndex * 2);
            var peakCount = (frames + framesPerPeak - 1) / framesPerPeak;
            var minimum = new float[channels][];
            var maximum = new float[channels][];
            var minimumFrame = new int[channels][];
            var maximumFrame = new int[channels][];
            for (var channel = 0; channel < channels; channel++)
            {
                minimum[channel] = new float[peakCount];
                maximum[channel] = new float[peakCount];
                minimumFrame[channel] = new int[peakCount];
                maximumFrame[channel] = new int[peakCount];

                for (var peak = 0; peak < peakCount; peak++)
                {
                    var min = float.PositiveInfinity;
                    var max = float.NegativeInfinity;
                    var minFrame = peak * framesPerPeak;
                    var maxFrame = minFrame;
                    var peakWork = 0;
                    if (levelIndex == 0)
                    {
                        var endFrame = Math.Min(frames, (peak + 1) * framesPerPeak);
                        for (var frame = peak * framesPerPeak; frame < endFrame; frame++)
                        {
                            var value = samples[frame * channels + channel];
                            if (value < min)
                            {
                                min = value;
                                minFrame = frame;
                            }
                            if (value > max)
                            {
                                max = value;
                                maxFrame = frame;
                            }
                        }
                        peakWork = endFrame - peak * framesPerPeak;
                    }
                    else
                    {
                        var previous = levels[levelIndex - 1];
                        var firstChild = peak * 4;
                        var endChild = Math.Min(previous.Minimum[channel].Length, firstChild + 4);
                        for (var child = firstChild; child < endChild; child++)
                        {
                            if (previous.Minimum[channel][child] < min)
                            {
                                min = previous.Minimum[channel][child];
                                minFrame = previous.MinimumFrame[channel][child];
                            }
                            if (previous.Maximum[channel][child] > max)
                            {
                                max = previous.Maximum[channel][child];
                                maxFrame = previous.MaximumFrame[channel][child];
                            }
                        }
                        peakWork = endChild - firstChild;
                    }

                    minimum[channel][peak] = min;
                    maximum[channel][peak] = max;
                    minimumFrame[channel][peak] = minFrame;
                    maximumFrame[channel][peak] = maxFrame;
                    if (reportProgress is not null)
                    {
                        completedWork += peakWork;
                        var percent = (int)(completedWork * 100d / totalWork);
                        if (percent > lastReportedPercent)
                        {
                            lastReportedPercent = percent;
                            reportProgress(percent / 100d);
                        }
                    }
                }
            }

            levels[levelIndex] = new WaveformPeakLevel(
                framesPerPeak, minimum, maximum, minimumFrame, maximumFrame);
        }

        return levels;
    }

    public void SetPlayhead(double time)
    {
        _playhead = Math.Clamp(time, 0, _duration);
        InvalidateVisual();
    }

    public void SetSelection(double start, double end)
    {
        _selectionStart = Math.Clamp(start, 0, _duration);
        _selectionEnd = Math.Clamp(end, _selectionStart, _duration);
        _hasSelection = _selectionEnd > _selectionStart;
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void ClearSelection()
    {
        if (!_hasSelection)
            return;

        _hasSelection = false;
        SelectionChanged?.Invoke();
        InvalidateVisual();
    }

    public void Fit()
    {
        _viewStart = 0;
        _viewDuration = Math.Max(_duration, 0.02);
        _viewBackgroundCache = null;
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    public void ZoomToTime(double time, double seconds)
    {
        SetView(time - seconds / 2, seconds);
    }

    public void ZoomBy(double factor, double anchorTime)
    {
        SetView(anchorTime - (anchorTime - _viewStart) * factor, _viewDuration * factor);
    }

    public void SetViewStart(double start) => SetView(start, _viewDuration);

    private void SetView(double start, double duration)
    {
        _viewDuration = Math.Clamp(duration, Math.Min(0.02, _duration), Math.Max(_duration, 0.02));
        _viewStart = Math.Clamp(start, 0, Math.Max(0, _duration - _viewDuration));
        _viewBackgroundCache = null;
        InvalidateVisual();
        ViewChanged?.Invoke();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var width = ActualWidth;
        var height = ActualHeight;
        if (!HasAudio || width < 1 || height < 1)
        {
            drawingContext.DrawRectangle(new SolidColorBrush(Color.FromRgb(12, 16, 20)), null,
                new Rect(0, 0, width, height));
            DrawText(drawingContext, "Åbn en lydfil for at vise bølgeformen",
                new Point(20, height / 2 - 10), Color.FromRgb(135, 147, 163), 13);
            return;
        }

        if (_viewBackgroundCache is null)
        {
            var background = new DrawingGroup();
            using (var backgroundContext = background.Open())
            {
                backgroundContext.DrawRectangle(new SolidColorBrush(Color.FromRgb(12, 16, 20)), null,
                    new Rect(0, 0, width, height));

                var gridPen = new Pen(new SolidColorBrush(Color.FromRgb(34, 43, 51)), 1);
                for (var i = 0; i <= 10; i++)
                {
                    var x = width * i / 10;
                    backgroundContext.DrawLine(gridPen, new Point(x, 0), new Point(x, height));
                    var time = _viewStart + _viewDuration * i / 10;
                    DrawText(backgroundContext, FormatTime(time), new Point(x + 3, 5),
                        Color.FromRgb(135, 147, 163), 10);
                }

                var laneHeight = height / (double)_channels;
                var lanePen = new Pen(new SolidColorBrush(Color.FromRgb(54, 68, 78)), 1);
                for (var channel = 0; channel < _channels; channel++)
                {
                    var laneTop = laneHeight * channel;
                    var center = laneTop + laneHeight / 2;
                    backgroundContext.DrawLine(lanePen,
                        new Point(0, center), new Point(width, center));
                    if (channel > 0)
                        backgroundContext.DrawLine(lanePen,
                            new Point(0, laneTop), new Point(width, laneTop));
                }
            }

            background.Freeze();
            _viewBackgroundCache = background;
        }

        drawingContext.DrawDrawing(_viewBackgroundCache);

        var frames = _samples.Length / _channels;
        var pixelsPerSecond = width / _viewDuration;
        var zoomLevel = (long)Math.Round(Math.Log2(pixelsPerSecond) * ZoomLevelsPerOctave);
        var tilePixelsPerSecond = Math.Pow(2, zoomLevel / (double)ZoomLevelsPerOctave);
        var tileDuration = WaveformTileWidth / tilePixelsPerSecond;
        var firstTile = (long)Math.Floor(_viewStart / tileDuration);
        var lastTile = Math.Max(firstTile,
            (long)Math.Ceiling((_viewStart + _viewDuration) / tileDuration) - 1);

        for (var tileIndex = firstTile; tileIndex <= lastTile; tileIndex++)
        {
            var tileStart = tileIndex * tileDuration;
            var tile = GetOrCreateWaveformTile(
                zoomLevel, tileIndex, tilePixelsPerSecond, tileStart, tileDuration, height, frames);
            var scale = pixelsPerSecond / tilePixelsPerSecond;
            var offsetX = (tileStart - _viewStart) * pixelsPerSecond;
            var transform = new MatrixTransform(new Matrix(scale, 0, 0, 1, offsetX, 0));
            drawingContext.PushTransform(transform);
            drawingContext.DrawDrawing(tile.Drawing);
            drawingContext.Pop();
        }

        if (_hasSelection)
        {
            var selectionStartX = TimeToX(_selectionStart);
            var selectionEndX = TimeToX(_selectionEnd);
            drawingContext.DrawRectangle(new SolidColorBrush(Color.FromArgb(48, 65, 199, 157)), null,
                new Rect(selectionStartX, 0, Math.Max(0, selectionEndX - selectionStartX), height));

            var startPen = new Pen(new SolidColorBrush(Color.FromRgb(65, 199, 157)), 2);
            var endPen = new Pen(new SolidColorBrush(Color.FromRgb(255, 166, 77)), 2);
            drawingContext.DrawLine(startPen, new Point(TimeToX(_selectionStart), 0),
                new Point(TimeToX(_selectionStart), height));
            drawingContext.DrawLine(endPen, new Point(TimeToX(_selectionEnd), 0),
                new Point(TimeToX(_selectionEnd), height));
        }

        var playheadPen = new Pen(new SolidColorBrush(Color.FromRgb(239, 244, 249)), 1);
        drawingContext.DrawLine(playheadPen, new Point(TimeToX(_playhead), 0),
            new Point(TimeToX(_playhead), height));
    }

    private CachedWaveformTile GetOrCreateWaveformTile(
        long zoomLevel,
        long tileIndex,
        double pixelsPerSecond,
        double tileStart,
        double tileDuration,
        double height,
        int frames)
    {
        var key = new WaveformTileKey(zoomLevel, tileIndex, height);
        if (_waveformTiles.TryGetValue(key, out var cachedTile))
        {
            cachedTile = cachedTile with { LastAccess = ++_tileCacheAccess };
            _waveformTiles[key] = cachedTile;
            return cachedTile;
        }

        var drawing = new DrawingGroup
        {
            ClipGeometry = new RectangleGeometry(
                new Rect(0, 0, WaveformTileWidth, height))
        };
        using (var tileContext = drawing.Open())
        {
            var framesPerPixel = _sampleRate / pixelsPerSecond;
            var laneHeight = height / (double)_channels;
            for (var channel = 0; channel < _channels; channel++)
            {
                var center = laneHeight * channel + laneHeight / 2;
                DrawChannelWaveform(tileContext, channel, center, laneHeight / 2,
                    WaveformTileWidth, frames, WaveformTileWidth, framesPerPixel,
                    tileStart, tileDuration);
            }
        }

        drawing.Freeze();
        TrimWaveformTileCache();
        cachedTile = new CachedWaveformTile(drawing, ++_tileCacheAccess);
        _waveformTiles.Add(key, cachedTile);
        return cachedTile;
    }

    private void TrimWaveformTileCache()
    {
        if (_waveformTiles.Count < MaxCachedWaveformTiles)
            return;

        var oldestKey = default(WaveformTileKey);
        var oldestAccess = long.MaxValue;
        foreach (var entry in _waveformTiles)
        {
            if (entry.Value.LastAccess < oldestAccess)
            {
                oldestKey = entry.Key;
                oldestAccess = entry.Value.LastAccess;
            }
        }

        _waveformTiles.Remove(oldestKey);
    }

    private void DrawChannelWaveform(
        DrawingContext drawingContext,
        int channel,
        double center,
        double amplitude,
        double width,
        int frames,
        int pixelCount,
        double framesPerPixel,
        double viewStart,
        double viewDuration)
    {
        if (framesPerPixel <= SampleDetailFramesPerPixel)
        {
            DrawSampleCurve(drawingContext, channel, center, amplitude,
                width, frames, viewStart, viewDuration);
            return;
        }

        var points = new List<Point>();
        var peakLevel = GetPeakLevel(framesPerPixel);
        if (peakLevel is not null)
        {
            var firstFrame = Math.Clamp((int)Math.Floor(viewStart * _sampleRate), 0, frames - 1);
            var lastFrame = Math.Clamp(
                (int)Math.Ceiling((viewStart + viewDuration) * _sampleRate), firstFrame, frames - 1);
            var firstPeak = firstFrame / peakLevel.FramesPerPeak;
            var lastPeak = lastFrame / peakLevel.FramesPerPeak;
            var peakCount = lastPeak - firstPeak + 1;
            var peakStride = Math.Max(1,
                (int)Math.Ceiling(peakCount / (double)(pixelCount * MaxPeaksPerPixel)));

            for (var peak = firstPeak; peak <= lastPeak; peak += peakStride)
            {
                AppendExtrema(points, peakLevel.MinimumFrame[channel][peak],
                    peakLevel.Minimum[channel][peak],
                    peakLevel.MaximumFrame[channel][peak], peakLevel.Maximum[channel][peak],
                    center, amplitude, width, viewStart, viewDuration);
            }
        }
        else
        {
            for (var pixel = 0; pixel < pixelCount; pixel++)
            {
                var startFrame = (viewStart + pixel / (double)pixelCount * viewDuration) * _sampleRate;
                var endFrame = (viewStart + (pixel + 1d) / pixelCount * viewDuration) * _sampleRate;
                var firstFrame = Math.Clamp((int)Math.Ceiling(startFrame), 0, frames - 1);
                var endFrameExclusive = Math.Clamp((int)Math.Ceiling(endFrame), firstFrame + 1, frames);
                var min = float.PositiveInfinity;
                var max = float.NegativeInfinity;
                var minFrame = firstFrame;
                var maxFrame = firstFrame;
                for (var frame = firstFrame; frame < endFrameExclusive; frame++)
                {
                    var value = _samples[frame * _channels + channel];
                    if (value < min)
                    {
                        min = value;
                        minFrame = frame;
                    }
                    if (value > max)
                    {
                        max = value;
                        maxFrame = frame;
                    }
                }

                AppendExtrema(points, minFrame, min, maxFrame, max,
                    center, amplitude, width, viewStart, viewDuration);
            }
        }

        var waveformPen = new Pen(new SolidColorBrush(Color.FromRgb(54, 194, 160)), 1)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        DrawOpenPath(drawingContext, points, waveformPen);
    }

    private WaveformPeakLevel? GetPeakLevel(double framesPerPixel)
    {
        var maximumBucketSize = framesPerPixel / MaxPeaksPerPixel;
        WaveformPeakLevel? selectedLevel = null;
        foreach (var level in _peakLevels)
        {
            if (level.FramesPerPeak > maximumBucketSize)
                break;

            selectedLevel = level;
        }

        return selectedLevel;
    }

    private void DrawSampleCurve(
        DrawingContext drawingContext,
        int channel,
        double center,
        double amplitude,
        double width,
        int frames,
        double viewStart,
        double viewDuration)
    {
        var firstVisibleFrame = Math.Clamp((int)Math.Floor(viewStart * _sampleRate), 0, frames - 1);
        var lastVisibleFrame = Math.Clamp(
            (int)Math.Ceiling((viewStart + viewDuration) * _sampleRate), firstVisibleFrame, frames - 1);
        var firstFrame = Math.Max(0, firstVisibleFrame - 1);
        var lastFrame = Math.Min(frames - 1, lastVisibleFrame + 1);
        var points = new Point[lastFrame - firstFrame + 1];

        for (var index = 0; index < points.Length; index++)
        {
            var frame = firstFrame + index;
            var sample = _samples[frame * _channels + channel];
            var time = frame / (double)_sampleRate;
            points[index] = new Point((time - viewStart) / viewDuration * width,
                center - sample * amplitude);
        }

        var brush = new SolidColorBrush(Color.FromRgb(54, 194, 160));
        var pen = new Pen(brush, 1.6)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], false, false);
            for (var index = 0; index < points.Length - 1; index++)
            {
                var previous = points[Math.Max(0, index - 1)];
                var current = points[index];
                var next = points[index + 1];
                var following = points[Math.Min(points.Length - 1, index + 2)];
                var control1 = new Point(
                    current.X + (next.X - previous.X) / 6,
                    current.Y + (next.Y - previous.Y) / 6);
                var control2 = new Point(
                    next.X - (following.X - current.X) / 6,
                    next.Y - (following.Y - current.Y) / 6);
                context.BezierTo(control1, control2, next, true, true);
            }
        }
        geometry.Freeze();
        pen.Freeze();
        brush.Freeze();
        drawingContext.DrawGeometry(null, pen, geometry);

        for (var frame = firstVisibleFrame; frame <= lastVisibleFrame; frame++)
        {
            var point = points[frame - firstFrame];
            if (point.X >= 0 && point.X <= width)
                drawingContext.DrawEllipse(brush, null, point, 1.7, 1.7);
        }
    }

    private void AppendExtrema(
        List<Point> points,
        int minFrame,
        float min,
        int maxFrame,
        float max,
        double center,
        double amplitude,
        double width,
        double viewStart,
        double viewDuration)
    {
        if (minFrame <= maxFrame)
        {
            AddPoint(minFrame, min);
            if (maxFrame != minFrame)
                AddPoint(maxFrame, max);
        }
        else
        {
            AddPoint(maxFrame, max);
            AddPoint(minFrame, min);
        }

        void AddPoint(int frame, float value)
        {
            var time = frame / (double)_sampleRate;
            points.Add(new Point((time - viewStart) / viewDuration * width,
                center - value * amplitude));
        }
    }

    private static void DrawOpenPath(DrawingContext drawingContext, IReadOnlyList<Point> points, Pen pen)
    {
        if (points.Count == 0)
            return;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(points[0], false, false);
            for (var index = 1; index < points.Count; index++)
                context.LineTo(points[index], true, true);
        }

        geometry.Freeze();
        drawingContext.DrawGeometry(null, pen, geometry);
    }

    private void DrawText(DrawingContext context, string text, Point point, Color color, double size)
    {
        var formatted = new FormattedText(text, CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight, new Typeface("Segoe UI"), size,
            new SolidColorBrush(color), VisualTreeHelper.GetDpi(this).PixelsPerDip);
        context.DrawText(formatted, point);
    }

    private double TimeToX(double time) => (time - _viewStart) / _viewDuration * ActualWidth;

    private double XToTime(double x) =>
        Math.Clamp(_viewStart + x / Math.Max(ActualWidth, 1) * _viewDuration, 0, _duration);

    private void HandleMouseDown(object sender, MouseButtonEventArgs e)
    {
        Focus();
        _lastMousePosition = e.GetPosition(this);
        if (e.ChangedButton is MouseButton.Right or MouseButton.Middle)
        {
            _panning = true;
            CaptureMouse();
            return;
        }

        if (e.ChangedButton != MouseButton.Left)
            return;

        var time = XToTime(_lastMousePosition.X);
        if (_hasSelection &&
            (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            var trimStart = Math.Abs(TimeToX(_selectionStart) - _lastMousePosition.X) <=
                Math.Abs(TimeToX(_selectionEnd) - _lastMousePosition.X);
            if (trimStart)
                _selectionStart = Math.Min(time, _selectionEnd);
            else
                _selectionEnd = Math.Max(time, _selectionStart);
            SelectionChanged?.Invoke();
            InvalidateVisual();
            e.Handled = true;
            return;
        }

        ClearSelection();
        _selectionAnchor = time;
        _selectionDragging = true;
        _selectionDragMoved = false;
        CaptureMouse();
        _playhead = time;
        PlayheadMoved?.Invoke(time);
        InvalidateVisual();
    }

    private void HandleMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(this);
        if (_panning && IsMouseCaptured)
        {
            var delta = (position.X - _lastMousePosition.X) / Math.Max(ActualWidth, 1) * _viewDuration;
            SetView(_viewStart - delta, _viewDuration);
            _lastMousePosition = position;
            return;
        }

        if (_selectionDragging && IsMouseCaptured && e.LeftButton == MouseButtonState.Pressed)
        {
            var anchorX = TimeToX(_selectionAnchor);
            if (!_selectionDragMoved && Math.Abs(position.X - anchorX) >= 3)
            {
                _selectionDragMoved = true;
                _hasSelection = true;
                SelectionChanged?.Invoke();
            }

            if (_selectionDragMoved)
            {
                var time = XToTime(position.X);
                _selectionStart = Math.Min(_selectionAnchor, time);
                _selectionEnd = Math.Max(_selectionAnchor, time);
                SelectionChanged?.Invoke();
                InvalidateVisual();
            }
            return;
        }

    }

    private void HandleMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && _selectionDragging)
        {
            _selectionDragging = false;
            ReleaseMouseCapture();
        }
        else if (e.ChangedButton is MouseButton.Right or MouseButton.Middle)
        {
            _panning = false;
            ReleaseMouseCapture();
        }
    }

    private void HandleMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!HasAudio)
            return;

        var position = e.GetPosition(this);
        var anchor = XToTime(position.X);
        var factor = e.Delta > 0 ? 0.75 : 4d / 3d;
        var newDuration = Math.Clamp(_viewDuration * factor, Math.Min(0.02, _duration), _duration);
        var anchorRatio = position.X / Math.Max(ActualWidth, 1);
        SetView(anchor - anchorRatio * newDuration, newDuration);
        e.Handled = true;
    }

    private static string FormatTime(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)time.TotalMinutes:00}:{time.Seconds:00}.{time.Milliseconds:000}";
    }

}
