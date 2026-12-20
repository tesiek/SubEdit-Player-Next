using SubEdit.Player.Core.Playback;

namespace SubEdit.Player.WinForms;

internal enum SeekBarInteractionState
{
    Idle,
    Pressed,
    Dragging
}

internal sealed class ChapterSeekBar : Control
{
    private int TrackHeight => PlaybackSliderStyle.TrackHeight(DeviceDpi);
    private const int HorizontalInset = 9;
    private int ThumbWidth => PlaybackSliderStyle.ThumbWidth(DeviceDpi);
    private int ThumbHeight => PlaybackSliderStyle.ThumbHeight(DeviceDpi);
    private const int DragSeekIntervalMilliseconds = 200;
    private int _minimum;
    private int _maximum = 100;
    private int _value;
    private long _durationMilliseconds;
    private SeekBarHoverCard? _hoverCard;
    private bool _showHoverPreview;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool ShowHoverPreview
    {
        get => _showHoverPreview;
        set
        {
            _showHoverPreview = value;
            if (!value) _hoverCard?.Hide();
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool HoverPreviewFullScreen { get; set; }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal IReadOnlyList<PlaybackChapter> HoverChapters { get; set; } = [];
    private IReadOnlyList<long> _chapterMarkers = Array.Empty<long>();
    private SeekBarInteractionState _interactionState = SeekBarInteractionState.Idle;
    private Rectangle _dragBox;
    private int? _intendedValue;
    private double? _intendedTrackRatio;
    private bool _hasPreviewSeek;
    private int? _lastPreviewSeekValue;
    private int? _lastDispatchedPreviewValue;
    private bool _isCommitting;
    private bool _isCancelled;
    private readonly System.Windows.Forms.Timer _dragSeekTimer = new() { Interval = DragSeekIntervalMilliseconds };

    public ChapterSeekBar()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.UserPaint,
            true);
        SetStyle(ControlStyles.Selectable, false);
        TabStop = false;
        AutoSize = false;
        Height = 22;
        BackColor = Color.FromArgb(212, 212, 212);
        _dragSeekTimer.Tick += (_, _) => RequestDragSeek();
    }

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Action<int>? WheelStep { get; set; }

    internal event EventHandler? InteractionStarted;
    internal event EventHandler? DragStarted;
    internal event EventHandler? InteractionCancelled;

    internal event EventHandler? PreviewSeekRequested;

    internal event EventHandler? SeekCommitted;

    internal event EventHandler? ValueChanged;

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal SeekBarInteractionState InteractionState => _interactionState;

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool IsInteracting => _interactionState != SeekBarInteractionState.Idle;

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal bool IsDragging => _interactionState == SeekBarInteractionState.Dragging;

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal int? IntendedValue => _intendedValue;

    internal bool IsFinalTargetAlreadyPreviewed =>
        _lastDispatchedPreviewValue.HasValue && _lastDispatchedPreviewValue == _intendedValue;

    internal void MarkPreviewSeekDispatched() => _lastDispatchedPreviewValue = _lastPreviewSeekValue;

    internal long? GetIntendedPositionMilliseconds(long duration) =>
        _intendedTrackRatio is { } ratio ? PositionFromTrackRatio(ratio, duration) : null;

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal Size DragSize { get; set; } = SystemInformation.DragSize;

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal int Minimum
    {
        get => _minimum;
        set
        {
            if (_minimum == value)
            {
                return;
            }

            _minimum = value;
            if (_maximum < _minimum)
            {
                _maximum = _minimum;
            }

            Value = _value;
            Invalidate();
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal int Maximum
    {
        get => _maximum;
        set
        {
            if (_maximum == value)
            {
                return;
            }

            _maximum = Math.Max(_minimum, value);
            Value = _value;
            Invalidate();
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal int Value
    {
        get => _value;
        set
        {
            var boundedValue = Math.Clamp(value, _minimum, _maximum);
            if (_value == boundedValue)
            {
                return;
            }

            _value = boundedValue;
            Invalidate();
            ValueChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal long DurationMilliseconds
    {
        get => _durationMilliseconds;
        set
        {
            var boundedValue = Math.Max(0, value);
            if (boundedValue == 0)
            {
                _hoverCard?.Hide();
                HoverChapters = [];
            }
            if (_durationMilliseconds == boundedValue)
            {
                return;
            }

            _durationMilliseconds = boundedValue;
            Invalidate();
        }
    }

    [System.ComponentModel.DesignerSerializationVisibility(
        System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    internal IReadOnlyList<long> ChapterMarkers
    {
        get => _chapterMarkers;
        set
        {
            _chapterMarkers = value ?? Array.Empty<long>();
            Invalidate();
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left)
        {
            _isCancelled = false;
            _isCommitting = false;
            _hasPreviewSeek = false;
            _lastPreviewSeekValue = null;
            _lastDispatchedPreviewValue = null;
            var dragSize = DragSize;
            _dragBox = new Rectangle(
                e.X - (dragSize.Width / 2),
                e.Y - (dragSize.Height / 2),
                dragSize.Width,
                dragSize.Height);
            _interactionState = SeekBarInteractionState.Pressed;
            Capture = true;
            SetValueFromX(e.X);
            _intendedValue = _value;
            InteractionStarted?.Invoke(this, EventArgs.Empty);
            SeekCommitted?.Invoke(this, EventArgs.Empty);
            return;
        }

        base.OnMouseDown(e);
    }

    internal event EventHandler? HoverPreviewShown;

    internal IntPtr VisibleHoverCardHandle =>
        _hoverCard is { Visible: true, IsHandleCreated: true } card ? card.Handle : IntPtr.Zero;

    internal void HideHoverPreview() => _hoverCard?.Hide();

    protected override void OnMouseLeave(EventArgs e)
    {
        _hoverCard?.Hide();
        base.OnMouseLeave(e);
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        if (!Visible) _hoverCard?.Hide();
        base.OnVisibleChanged(e);
    }

    protected override void OnParentChanged(EventArgs e)
    {
        _hoverCard?.Hide();
        base.OnParentChanged(e);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (_showHoverPreview) UpdateHoverPreview(e.Location);

        if (_interactionState == SeekBarInteractionState.Pressed)
        {
            if (!_dragBox.Contains(e.Location))
            {
                _interactionState = SeekBarInteractionState.Dragging;
                DragStarted?.Invoke(this, EventArgs.Empty);
                if (_interactionState != SeekBarInteractionState.Dragging)
                {
                    return;
                }

                SetValueFromX(e.X);
                _intendedValue = _value;
                StartPreviewSeekTimerIfNeeded();
            }

            return;
        }

        if (_interactionState == SeekBarInteractionState.Dragging)
        {
            SetValueFromX(e.X);
            _intendedValue = _value;
            StartPreviewSeekTimerIfNeeded();
            return;
        }

        base.OnMouseMove(e);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left && _interactionState != SeekBarInteractionState.Idle && !_isCancelled)
        {
            if (_interactionState == SeekBarInteractionState.Dragging)
            {
                SetValueFromX(e.X);
                _intendedValue = _value;
            }

            FinishInteraction();
            return;
        }

        base.OnMouseUp(e);
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);

        if (!Capture && _interactionState != SeekBarInteractionState.Idle && !_isCancelled && !_isCommitting)
        {
            FinishInteraction();
        }
    }

    internal void CancelInteraction()
    {
        _hoverCard?.Hide();
        InteractionCancelled?.Invoke(this, EventArgs.Empty);
        if (_interactionState == SeekBarInteractionState.Idle && !_isCancelled)
        {
            return;
        }

        _isCancelled = true;
        _dragSeekTimer.Stop();
        _interactionState = SeekBarInteractionState.Idle;
        _intendedValue = null;
        _intendedTrackRatio = null;
        _hasPreviewSeek = false;
        _lastPreviewSeekValue = null;
        _lastDispatchedPreviewValue = null;

        if (Capture)
        {
            Capture = false;
        }
    }

    private void FinishInteraction()
    {
        if (_interactionState == SeekBarInteractionState.Idle || _isCancelled || _isCommitting)
        {
            return;
        }

        var wasDragging = _interactionState == SeekBarInteractionState.Dragging;
        _isCommitting = true;
        try
        {
            _dragSeekTimer.Stop();
            _interactionState = SeekBarInteractionState.Idle;

            if (Capture)
            {
                Capture = false;
            }

            if (wasDragging)
            {
                SeekCommitted?.Invoke(this, EventArgs.Empty);
            }
        }
        finally
        {
            _intendedValue = null;
            _intendedTrackRatio = null;
            _hasPreviewSeek = false;
            _lastPreviewSeekValue = null;
            _lastDispatchedPreviewValue = null;
            _isCommitting = false;
            _isCancelled = false;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _hoverCard?.Dispose();
            _dragSeekTimer.Dispose();
        }

        base.Dispose(disposing);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        WheelStep?.Invoke(e.Delta);
    }

    // DrawRectangle includes the far border pixel. Expose existing geometry without
    // changing painting, values or interaction, so the adjacent group can align to it.
    internal int MaximumThumbRightPixel => Math.Min(ClientSize.Width - 1, GetPositionX(_maximum) + ThumbWidth / 2);

    private int ScaleMetric(int baseline) =>
        PlaybackSliderStyle.Scale(baseline, DeviceDpi);

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        _hoverCard?.Hide();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);

        var graphics = e.Graphics;
        graphics.Clear(BackColor);
        var track = GetTrackRectangle();
        using var trackFill = new SolidBrush(PlaybackSliderStyle.TrackFill);
        using var trackBorder = new Pen(PlaybackSliderStyle.TrackBorder);
        graphics.FillRectangle(trackFill, track);
        graphics.DrawRectangle(trackBorder, track);

        var thumbValue = _intendedValue ?? _value;
        var thumbX = GetPositionX(thumbValue);
        var filledWidth = Math.Clamp(thumbX - track.Left, 0, track.Width);
        if (filledWidth > 0)
        {
            using var progress = new SolidBrush(PlaybackSliderStyle.SeekProgress);
            graphics.FillRectangle(progress, track.Left + 1, track.Top + 1, filledWidth, track.Height - 1);
        }

        DrawChapterMarkers(graphics, track);
        DrawThumb(graphics, thumbX);
    }

    private void DrawChapterMarkers(Graphics graphics, Rectangle track)
    {
        if (_durationMilliseconds <= 0 || _chapterMarkers.Count == 0)
        {
            return;
        }

        using var markerPen = new Pen(Color.FromArgb(115, 115, 115));
        foreach (var marker in _chapterMarkers)
        {
            if (marker <= 0 || marker >= _durationMilliseconds)
            {
                continue;
            }

            var markerX = track.Left + (int)Math.Round(
                marker / (double)_durationMilliseconds * track.Width);
            graphics.DrawLine(markerPen, markerX, track.Top - ScaleMetric(3), markerX, track.Bottom + ScaleMetric(3));
        }
    }

    private void DrawThumb(Graphics graphics, int centerX)
    {
        var thumb = new Rectangle(
            centerX - ThumbWidth / 2,
            Math.Max(0, (Height - ThumbHeight) / 2),
            ThumbWidth,
            ThumbHeight);
        thumb = Rectangle.Intersect(thumb, ClientRectangle);
        using var thumbFill = new SolidBrush(PlaybackSliderStyle.ThumbFill);
        using var thumbBorder = new Pen(PlaybackSliderStyle.ThumbBorder);
        graphics.FillRectangle(thumbFill, thumb);
        graphics.DrawRectangle(thumbBorder, thumb);
    }

    private Rectangle GetTrackRectangle()
    {
        var width = Math.Max(1, ClientSize.Width - 2 * HorizontalInset);
        var top = Math.Max(0, (ClientSize.Height - TrackHeight) / 2);
        return new Rectangle(HorizontalInset, top, width, TrackHeight);
    }

    private int GetPositionX(int value)
    {
        var track = GetTrackRectangle();
        var range = _maximum - _minimum;
        var ratio = range == 0 ? 0d : (value - _minimum) / (double)range;
        return track.Left + (int)Math.Round(Math.Clamp(ratio, 0d, 1d) * track.Width);
    }

    private double GetTrackRatio(int x)
    {
        var track = GetTrackRectangle();
        return Math.Clamp((x - track.Left) / (double)track.Width, 0d, 1d);
    }

    private void UpdateHoverPreview(Point location)
    {
        if (_durationMilliseconds <= 0 || !Visible || !ClientRectangle.Contains(location) ||
            FindForm() is not { Visible: true, WindowState: not FormWindowState.Minimized } owner)
        {
            _hoverCard?.Hide();
            return;
        }

        var position = PositionFromTrackRatio(GetTrackRatio(location.X), _durationMilliseconds);
        var pointer = PointToScreen(location);
        var bar = RectangleToScreen(ClientRectangle);
        var screen = Screen.FromPoint(pointer);
        var area = Rectangle.Intersect(owner.RectangleToScreen(owner.ClientRectangle),
            HoverPreviewFullScreen ? screen.Bounds : screen.WorkingArea);
        var below = HoverPreviewFullScreen && Parent is { } transport
            ? transport.RectangleToScreen(transport.ClientRectangle).Bottom
            : bar.Bottom;
        _hoverCard ??= new SeekBarHoverCard();
        var wasVisible = _hoverCard.Visible;
        _hoverCard.UpdatePreview(owner, SeekBarHoverCard.FormatCaption(position, HoverChapters),
            pointer.X, bar.Top, below, area, DeviceDpi);
        if (!wasVisible && _hoverCard.Visible) HoverPreviewShown?.Invoke(this, EventArgs.Empty);
    }

    private static long PositionFromTrackRatio(double ratio, long duration) =>
        (long)Math.Round(ratio * duration);

    private void SetValueFromX(int x)
    {
        var ratio = GetTrackRatio(x);
        var calculatedValue = _minimum + (int)Math.Round((_maximum - _minimum) * ratio);
        _intendedTrackRatio = ratio;
        _intendedValue = calculatedValue;
        Value = calculatedValue;
    }

    private void RequestDragSeek()
    {
        if (_interactionState != SeekBarInteractionState.Dragging)
        {
            _dragSeekTimer.Stop();
            return;
        }

        var targetValue = _intendedValue ?? _value;
        if (_hasPreviewSeek && _lastPreviewSeekValue == targetValue)
        {
            _dragSeekTimer.Stop();
            return;
        }

        _lastPreviewSeekValue = targetValue;
        _hasPreviewSeek = true;
        PreviewSeekRequested?.Invoke(this, EventArgs.Empty);
    }

    private void StartPreviewSeekTimerIfNeeded()
    {
        var targetValue = _intendedValue ?? _value;
        if (!_dragSeekTimer.Enabled && (!_hasPreviewSeek || _lastPreviewSeekValue != targetValue))
        {
            _dragSeekTimer.Start();
        }
    }

    internal void SimulateMouseDown(int x, int y, MouseButtons button = MouseButtons.Left) =>
        OnMouseDown(new MouseEventArgs(button, 1, x, y, 0));

    internal void SimulateMouseMove(int x, int y) =>
        OnMouseMove(new MouseEventArgs(MouseButtons.Left, 0, x, y, 0));

    internal void SimulateMouseUp(int x, int y, MouseButtons button = MouseButtons.Left) =>
        OnMouseUp(new MouseEventArgs(button, 1, x, y, 0));

    internal void SimulateDragSeekTimerTick() =>
        RequestDragSeek();

    internal void SimulateCaptureLoss()
    {
        if (Capture)
        {
            Capture = false;
        }
        else
        {
            OnMouseCaptureChanged(EventArgs.Empty);
        }
    }
}
