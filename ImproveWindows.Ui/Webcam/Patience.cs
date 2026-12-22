namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// Keeps a setting still while the image is close enough, so it isn't nudged every second by noise or by someone moving:
/// once at rest, a small error must be wider than <see cref="Wake"/> for <see cref="Ticks"/> measurements in a row
/// (in the same direction) before it is corrected, then the correction goes on until the error is back within
/// <see cref="Settle"/>. An error of at least <see cref="Immediate"/> is corrected right away.
/// </summary>
internal sealed class Patience(double settle, double wake, double immediate, int ticks)
{
    public double Settle { get; } = settle;
    public double Wake { get; } = wake;
    public double Immediate { get; } = immediate;
    public int Ticks { get; } = ticks;

    private bool _isCorrecting;
    private int _count;
    private int _direction;

    public bool IsCorrecting => _isCorrecting;

    /// <summary>
    /// Whether to correct <paramref name="error"/> now.
    /// </summary>
    public bool ShouldCorrect(double error)
    {
        var size = Math.Abs(error);
        if (size >= Immediate)
        {
            Start();
            return true;
        }

        if (_isCorrecting)
        {
            if (size > Settle)
            {
                return true;
            }

            Reset();
            return false;
        }

        if (size <= Wake)
        {
            _count = 0;
            return false;
        }

        var direction = Math.Sign(error);
        _count = direction == _direction ? _count + 1 : 1;
        _direction = direction;
        if (_count < Ticks)
        {
            return false;
        }

        Start();
        return true;
    }

    /// <summary>
    /// Whether to move in <paramref name="direction"/> (-1, 0 or 1) now: only once it was wanted <see cref="Ticks"/>
    /// measurements in a row, for settings that move by fixed steps from thresholds rather than from an error.
    /// </summary>
    public bool Confirm(int direction)
    {
        if (direction == 0)
        {
            Reset();
            return false;
        }

        _count = direction == _direction ? _count + 1 : 1;
        _direction = direction;
        return _count >= Ticks;
    }

    public void Reset()
    {
        _isCorrecting = false;
        _count = 0;
        _direction = 0;
    }

    private void Start()
    {
        _isCorrecting = true;
        _count = 0;
    }
}
