namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// One step of a simple auto white balance: the nearly grey parts of the image should come out grey,
/// so their blue / red ratio is brought to 1 by moving the white balance temperature.
/// </summary>
internal static class WhiteBalanceController
{
    // Less grey than this share of the image isn't a reliable reference
    public const double MinNeutralShare = 0.02;

    // A 3% tint isn't visible, and correcting it would only make the colors wander
    private const double Deadband = 0.03;

    // About how much the temperature moves the blue / red ratio, kept low so it settles without overshooting
    private const double KelvinPerLogRatio = 3000;
    private const int MaxStep = 250;

    /// <summary>
    /// Returns the white balance temperature to write, or null when the current one is fine.
    /// </summary>
    public static int? Next(NeutralColor? neutral, WebcamControl whiteBalance)
    {
        if (neutral is null || neutral.Share < MinNeutralShare)
        {
            return null;
        }

        var error = Math.Log(neutral.BlueToRed);
        if (Math.Abs(error) <= Deadband)
        {
            return null;
        }

        // Too blue: telling the camera the light is bluer (a higher temperature) makes it warm the image up
        var step = Math.Clamp(error * KelvinPerLogRatio, -MaxStep, MaxStep);
        var unit = Math.Max(1, whiteBalance.Step);
        var units = (int) Math.Round(step / unit);
        if (units == 0)
        {
            units = Math.Sign(error);
        }

        var value = Math.Clamp(whiteBalance.Setting.Value + (units * unit), whiteBalance.Min, whiteBalance.Max);
        return value == whiteBalance.Setting.Value ? null : value;
    }
}
