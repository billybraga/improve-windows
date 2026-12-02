namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// One step of a simple auto exposure: Exposure (log2 seconds, each step doubles the light) is the coarse control and
/// Gain the fine one. Longer exposure is preferred over gain (less noise), but never longer than what keeps 30 fps.
/// </summary>
internal static class ExposureController
{
    // Brightness difference (0-255) that isn't worth correcting, so the image doesn't flicker around the target
    public const int Deadband = 8;

    // -5 is 1/32 s: anything longer makes the camera drop below 30 fps
    private const int LongestExposureAt30Fps = -5;

    // Above this share of its range, gain is traded for a longer exposure
    private const double HighGainShare = 0.75;

    // Gain units per brightness unit off target, as a share of the gain range
    private const double GainPerBrightness = 0.4 / 255;
    private const double MaxGainStepShare = 0.1;

    // When the brightest 5% of the face goes above this, it looks overexposed (shine, washed out skin)
    public const double HighlightLimit = 225;

    /// <summary>
    /// The brightness to compare with the target: the face's average, but raised when its highlights would blow out,
    /// so a face that's both bright enough and shiny gets darker instead of staying overexposed.
    /// </summary>
    public static double MeteredBrightness(Measurement measurement, int target)
    {
        // Without a face, the frame's highlights are usually a window or a lamp: not worth darkening the room for
        return measurement.Face is null
            ? measurement.Brightness
            : Math.Max(measurement.Brightness, measurement.Highlights * target / HighlightLimit);
    }

    /// <summary>
    /// Returns the exposure and gain to write, or null when the current ones are fine.
    /// </summary>
    public static (int Exposure, int Gain)? Next(double brightness, int target, WebcamControl exposure, WebcamControl gain)
    {
        var error = target - brightness;
        if (Math.Abs(error) <= Deadband)
        {
            return null;
        }

        var exposureValue = exposure.Setting.Value;
        var gainValue = gain.Setting.Value;
        var gainRange = gain.Max - gain.Min;
        var longestExposure = Math.Min(exposure.Max, LongestExposureAt30Fps);

        // Too dark with a high gain: double the exposure and halve the gain above its minimum, keeping about the same brightness
        if (error > 0 && gainValue >= gain.Min + (gainRange * HighGainShare) && exposureValue + exposure.Step <= longestExposure)
        {
            return (exposureValue + exposure.Step, SnapGain(gain.Min + ((gainValue - gain.Min) / 2.0), gain));
        }

        // Too bright with no gain left to remove: halve the exposure, gain then catches up
        if (error < 0 && gainValue <= gain.Min && exposureValue - exposure.Step >= exposure.Min)
        {
            return (exposureValue - exposure.Step, gainValue);
        }

        var maxStep = Math.Max(gain.Step, gainRange * MaxGainStepShare);
        var step = Math.Clamp(error * gainRange * GainPerBrightness, -maxStep, maxStep);
        var newGain = SnapGain(gainValue + step, gain);

        // Also covers a step smaller than the gain resolution
        if (newGain == gainValue)
        {
            newGain = Math.Clamp(gainValue + (Math.Sign(error) * gain.Step), gain.Min, gain.Max);
        }

        // At the end of both ranges there's nothing left to do
        return newGain == gainValue ? null : (exposureValue, newGain);
    }

    private static int SnapGain(double value, WebcamControl gain)
    {
        var step = Math.Max(1, gain.Step);
        var snapped = gain.Min + ((int) Math.Round((value - gain.Min) / step) * step);
        return Math.Clamp(snapped, gain.Min, gain.Max);
    }
}
