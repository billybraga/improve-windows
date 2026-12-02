namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// Contrast autofocus on the face: moves the lens step by step while the face gets sharper, tries the other way when it
/// gets blurrier, then smaller steps, and holds the sharpest position. It searches again only when the face changes size
/// (moved closer or further) or gets clearly blurrier, so the lens doesn't hunt during a meeting.
/// </summary>
internal sealed class FocusController
{
    // A smaller difference is measurement noise
    private const double BetterRatio = 1.03;

    private const double FaceSizeChange = 0.15;
    private const double BlurredRatio = 0.7;

    private bool _isSearching;
    private bool _isSettling;
    private int _step;
    private int _direction;
    private bool _triedOtherDirection;
    private int _best;
    private double _bestSharpness;
    private double? _focusedSharpness;
    private double _focusedFaceWidth;

    /// <summary>
    /// While searching, frames are measured faster and exposure and white balance wait, so they don't change the sharpness.
    /// </summary>
    public bool IsBusy => _isSearching || _isSettling;

    public string State { get; private set; } = "waiting for a face";

    /// <summary>
    /// Starts over, like after the camera reset or another app took it.
    /// </summary>
    public void Reset()
    {
        _isSearching = _isSettling = false;
        _focusedSharpness = null;
        State = "waiting for a face";
    }

    /// <summary>
    /// Returns the focus to write, or null to keep the current one.
    /// </summary>
    public int? Next(double sharpness, double faceWidth, WebcamControl focus)
    {
        var current = focus.Setting.Value;

        if (_isSettling)
        {
            // Measured at the sharpest position: what later frames are compared with
            _isSettling = false;
            _focusedSharpness = sharpness;
            _focusedFaceWidth = faceWidth;
            State = "in focus";
            return null;
        }

        if (!_isSearching)
        {
            var hasMoved = _focusedSharpness is null || Math.Abs((faceWidth / _focusedFaceWidth) - 1) > FaceSizeChange;
            var isBlurred = _focusedSharpness is { } focused && sharpness < focused * BlurredRatio;
            if (!hasMoved && !isBlurred && !focus.Setting.Auto)
            {
                return null;
            }

            _isSearching = true;
            _best = current;
            _bestSharpness = sharpness;
            _step = CoarseStep(focus);
            _direction = 1;
            _triedOtherDirection = false;
            State = hasMoved ? "focusing (face moved)" : "focusing (face blurred)";
            return NextCandidate(focus) ?? Finish();
        }

        if (sharpness > _bestSharpness * BetterRatio)
        {
            // Keep going the same way; the other way is the previous best, already known to be worse
            _best = current;
            _bestSharpness = sharpness;
            _triedOtherDirection = true;
        }
        else if (!Advance(focus))
        {
            return Finish();
        }

        return NextCandidate(focus) ?? Finish();
    }

    /// <summary>
    /// Goes back to the sharpest position, measured once more on the next frame.
    /// </summary>
    private int? Finish()
    {
        _isSearching = false;
        _isSettling = true;
        State = "in focus";
        return _best;
    }

    /// <summary>
    /// The next position to try from the best one, in range; null when there's nothing left to try.
    /// </summary>
    private int? NextCandidate(WebcamControl focus)
    {
        while (true)
        {
            var candidate = _best + (_direction * _step);
            if (candidate >= focus.Min && candidate <= focus.Max)
            {
                return candidate;
            }

            if (!Advance(focus))
            {
                return null;
            }
        }
    }

    /// <summary>
    /// After a worse position: the other way, then smaller steps. False when even the smallest step didn't help.
    /// </summary>
    private bool Advance(WebcamControl focus)
    {
        if (!_triedOtherDirection)
        {
            _triedOtherDirection = true;
            _direction = -_direction;
            return true;
        }

        var fine = FineStep(focus);
        if (_step > fine)
        {
            _step = Snap(Math.Max(fine, _step / 2), focus);
            _triedOtherDirection = false;
            return true;
        }

        return false;
    }

    private static int CoarseStep(WebcamControl focus)
    {
        return Snap((focus.Max - focus.Min) / 5, focus);
    }

    private static int FineStep(WebcamControl focus)
    {
        return Snap((focus.Max - focus.Min) / 50, focus);
    }

    private static int Snap(int value, WebcamControl focus)
    {
        var unit = Math.Max(1, focus.Step);
        return Math.Max(unit, value / unit * unit);
    }
}
