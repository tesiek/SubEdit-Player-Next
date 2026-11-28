namespace SubEdit.Player.WinForms.Playback.MPV;

/// <summary>
/// Kontrolka WinForms udostępniająca natywny uchwyt okna (<c>HWND</c>) dla swapchaina Direct3D 11 silnika <c>libmpv</c> (<c>--wid</c>).
/// Przekazuje zdarzenia przeciągania i upuszczania plików (Drag &amp; Drop) do warstwy <see cref="MpvVideoHost"/>.
/// </summary>
internal sealed class SubEditMpvHost : Control
{
    public event DragEventHandler? FileDragEnter;
    public event DragEventHandler? FileDragDrop;

    public SubEditMpvHost()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.StandardClick |
            ControlStyles.StandardDoubleClick,
            true);
        BackColor = Color.Black;
        AllowDrop = true;
        TabStop = false;
    }

    protected override void OnPaintBackground(PaintEventArgs pevent)
    {
        // Pomijamy domyślne czyszczenie tła GDI, aby uniknąć migotania podczas renderowania D3D11 przez libmpv.
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (!DesignMode)
        {
            e.Graphics.Clear(Color.Black);
        }

        base.OnPaint(e);
    }

    protected override void OnDragEnter(DragEventArgs drgevent)
    {
        FileDragEnter?.Invoke(this, drgevent);
    }

    protected override void OnDragDrop(DragEventArgs drgevent)
    {
        FileDragDrop?.Invoke(this, drgevent);
    }
}
