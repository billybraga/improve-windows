namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// One step of a simple auto white balance: the nearly grey parts of the image should come out grey,
/// so their blue / red ratio is brought to 1 by moving the white balance temperature. A tint makes them come out
/// a bit warmer or cooler than grey instead.
/// </summary>
internal static class WhiteBalanceController
{
    // Less grey than this share of the image isn't a reliable reference
    public const double MinNeutralShare = 0.02;

    // Tint in percent, positive is warmer
    public const int MinTint = -20;
    public const int MaxTint = 20;

    // A 3% tint isn't visible, and correcting it would only make the colors wander
    private const double Deadband = 0.03;

    // About how much the temperature moves the blue / red ratio, kept low so it settles without overshooting
    private const double KelvinPerLogRatio = 3000;
    private const int MaxStep = 150;

    /// <summary>
    /// The log of the blue / red ratio the grey parts should have: below 0 (less blue) when warmer.
    /// </summary>
    public static double TargetLogRatio(int tint)
    {
        return -Math.Clamp(tint, MinTint, MaxTint) / 100.0;
    }

    /// <summary>
    /// How far the grey parts are from the tinted target, in log of their blue / red ratio: above 0 is too blue.
    /// </summary>
    public static double Error(NeutralColor neutral, int tint)
    {
        return Math.Log(neutral.BlueToRed) - TargetLogRatio(tint);
    }

    public static bool IsOnTarget(NeutralColor neutral, int tint)
    {
        return Math.Abs(Error(neutral, tint)) <= Deadband;
    }

    /// <summary>
    /// Returns the white balance temperature to write, or null when the current one is fine.
    /// </summary>
    public static int? Next(NeutralColor? neutral, WebcamControl whiteBalance, int tint = 0)
    {
        if (neutral is null || neutral.Share < MinNeutralShare)
        {
            return null;
        }

        var error = Error(neutral, tint);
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
