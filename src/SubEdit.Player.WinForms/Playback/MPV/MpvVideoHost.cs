namespace SubEdit.Player.WinForms.Playback.MPV;

/// <summary>
/// Implementacja <see cref="IVideoHost"/> dla silnika <c>libmpv</c>.
/// Zarządza osadzeniem <see cref="SubEditMpvHost"/> w panelu wideo, transformacjami obrazu (zoom, przesunięcie poziome/pionowe),
/// menu kontekstowym oraz obsługą Drag &amp; Drop.
/// </summary>
internal sealed class MpvVideoHost : IVideoHost
{
    private readonly Panel _container;
    private readonly SubEditMpvHost _mpvHost;
    private readonly MpvPlaybackEngine _playbackEngine;
    private readonly ContextMenuStrip _contextMenu;
    private DragEventHandler? _fileDragEnterHandler;
    private DragEventHandler? _fileDragDropHandler;
    private int _horizontalOffset;
    private int _verticalElevation;
    private int _zoomPercent = 100;
    private bool _disposed;

    public MpvVideoHost(
        Panel container,
        MpvPlaybackEngine playbackEngine,
        ContextMenuStrip contextMenu)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(playbackEngine);
        ArgumentNullException.ThrowIfNull(contextMenu);

        _container = container;
        _playbackEngine = playbackEngine;
        _contextMenu = contextMenu;

        _mpvHost = new SubEditMpvHost
        {
            Dock = DockStyle.Fill,
            BackColor = Color.Black,
            ContextMenuStrip = contextMenu
        };

        _mpvHost.HandleCreated += OnMpvHostHandleCreated;
        _mpvHost.Resize += OnMpvHostResize;

        _container.Controls.Add(_mpvHost);
        _mpvHost.BringToFront();

        if (_mpvHost.IsHandleCreated)
        {
            _playbackEngine.AttachWindowHandle(_mpvHost.Handle);
        }
    }

    public event EventHandler? VideoResized;

    public Control HostControl => _mpvHost;

    public void ApplyVerticalOffset(int elevation)
    {
        if (_disposed)
        {
            return;
        }

        _verticalElevation = elevation;
        UpdatePanYOffset();
    }

    public void ApplyHorizontalOffset(int offset)
    {
        if (_disposed)
        {
            return;
        }

        _horizontalOffset = offset;
        UpdatePanXOffset();
    }

    public void ApplyZoom(int zoomPercent)
    {
        if (_disposed)
        {
            return;
        }

        _zoomPercent = Math.Max(10, zoomPercent);
        UpdateZoom();
    }

    public void ShowContextMenuCentered()
    {
        if (_disposed || _mpvHost.ContextMenuStrip is not { } menu)
        {
            return;
        }

        menu.Show(
            _mpvHost,
            new Point(_mpvHost.ClientSize.Width / 2, _mpvHost.ClientSize.Height / 2));
    }

    public void Focus() => _mpvHost.Focus();

    public void RegisterFileDrop(DragEventHandler dragEnter, DragEventHandler dragDrop)
    {
        ArgumentNullException.ThrowIfNull(dragEnter);
        ArgumentNullException.ThrowIfNull(dragDrop);

        if (_disposed)
        {
            return;
        }

        if (_fileDragEnterHandler is not null)
        {
            _mpvHost.FileDragEnter -= _fileDragEnterHandler;
        }

        if (_fileDragDropHandler is not null)
        {
            _mpvHost.FileDragDrop -= _fileDragDropHandler;
        }

        _fileDragEnterHandler = dragEnter;
        _fileDragDropHandler = dragDrop;

        _mpvHost.FileDragEnter += _fileDragEnterHandler;
        _mpvHost.FileDragDrop += _fileDragDropHandler;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _mpvHost.HandleCreated -= OnMpvHostHandleCreated;
        _mpvHost.Resize -= OnMpvHostResize;

        if (_fileDragEnterHandler is not null)
        {
            _mpvHost.FileDragEnter -= _fileDragEnterHandler;
            _fileDragEnterHandler = null;
        }

        if (_fileDragDropHandler is not null)
        {
            _mpvHost.FileDragDrop -= _fileDragDropHandler;
            _fileDragDropHandler = null;
        }

        _playbackEngine.SetVideoPanX(0);
        _playbackEngine.SetVideoPanY(0);
        _playbackEngine.SetVideoZoom(0);

        _mpvHost.ContextMenuStrip = null;
        _container.Controls.Remove(_mpvHost);
        _mpvHost.Dispose();
        _contextMenu.Dispose();
        VideoResized = null;
    }

    private void OnMpvHostHandleCreated(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _playbackEngine.AttachWindowHandle(_mpvHost.Handle);
        UpdatePanXOffset();
        UpdatePanYOffset();
        UpdateZoom();
    }

    private void OnMpvHostResize(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        UpdatePanXOffset();
        UpdatePanYOffset();
        VideoResized?.Invoke(this, e);
    }

    private void UpdatePanXOffset()
    {
        if (_disposed)
        {
            return;
        }

        var width = _mpvHost.ClientSize.Width > 0 ? _mpvHost.ClientSize.Width : _container.ClientSize.Width;
        var panX = width > 0 && _horizontalOffset != 0 ? (double)_horizontalOffset / width : 0.0;
        _playbackEngine.SetVideoPanX(panX);
    }

    private void UpdatePanYOffset()
    {
        if (_disposed)
        {
            return;
        }

        var height = _mpvHost.ClientSize.Height > 0 ? _mpvHost.ClientSize.Height : _container.ClientSize.Height;
        var panY = height > 0 && _verticalElevation != 0 ? (double)(-_verticalElevation) / height : 0.0;
        _playbackEngine.SetVideoPanY(panY);
    }

    private void UpdateZoom()
    {
        if (_disposed)
        {
            return;
        }

        var logZoom = _zoomPercent == 100 ? 0.0 : Math.Log2(Math.Max(0.1, _zoomPercent / 100.0));
        _playbackEngine.SetVideoZoom(logZoom);
    }
}
