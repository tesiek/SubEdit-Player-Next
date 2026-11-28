namespace SubEdit.Player.WinForms.Playback;

/// <summary>Optional media opening that can wait for a backend without blocking the UI.</summary>
internal interface IAsyncMediaOpen
{
    Task OpenAsync(string mediaPath, CancellationToken cancellationToken, long initialPositionMilliseconds = 0);
}
