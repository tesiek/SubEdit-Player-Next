namespace SubEdit.Player.WinForms.Playback;

internal interface ISeekBarPlayback
{
    bool TrySeek(long positionMilliseconds, bool forward);

    // Completing a seek is distinct from accepting the request. The callback runs on the UI dispatcher.
    void SeekPrecise(long positionMilliseconds, CancellationToken cancellationToken, Action completed);
}
