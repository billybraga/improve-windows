namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// Brightness and Contrast, which the face exposure drives along with Exposure and Gain so a bad manual setting
/// can't wash out the image (Brightness lifts the blacks to grey) or flatten it.
/// Brightness stays at the camera's default (no offset) and only moves when Exposure and Gain are both at the end of
/// their range. Contrast is raised above its default until the darkest part of the frame is close to black.
/// </summary>
internal static class ToneController
{
    // Good C615 values (its defaults), written as soon as face exposure turns on so a badly set camera doesn't take
    // many seconds to recover step by step. Contrast then rises from there if the blacks look grey.
    public const int StartingBrightness = 128;
    public const int StartingContrast = 32;

    // Back to the default in a few seconds from the end of the range
    private const int BrightnessStepsInRange = 16;

    // Past the end of Exposure and Gain, smaller steps: Brightness is a crude offset
    private const int BrightnessEndStepsInRange = 32;

    // Darkest 2% of the frame: above this, blacks look grey; below this, shadows are crushed. The gap keeps it still.
    private const double MaxShadows = 28;
    private const double MinShadows = 8;

    // Brightest 2% of the frame: no more contrast once highlights get close to clipping, less once they clip
    private const double MaxHighlightsToRaise = 245;
    private const double ClippedHighlights = 252;

    private const int ContrastStepsInRange = 128;

    // Up to this share of the range above the default: more looks harsh
    private const double MaxContrastAboveDefault = 0.25;

    /// <summary>
    /// Returns the brightness to write, or null when it's fine.
    /// </summary>
    /// <param name="error">Target minus metered brightness, null while there's nothing to meter.</param>
    /// <param name="exposureValue">The exposure after this step.</param>
    /// <param name="gainValue">The gain after this step.</param>
    public static int? NextBrightness(double? error, WebcamControl brightness, WebcamControl exposure, int exposureValue, WebcamControl gain, int gainValue)
    {
        var value = brightness.Setting.Value;
        var atDarkEnd = exposureValue + exposure.Step > ExposureController.LongestExposure(exposure) && gainValue >= gain.Max;
        var atBrightEnd = exposureValue - exposure.Step < exposure.Min && gainValue <= gain.Min;
        var range = brightness.Max - brightness.Min;
        var endStep = Math.Max(brightness.Step, range / BrightnessEndStepsInRange);
        var restoreStep = Math.Max(brightness.Step, range / BrightnessStepsInRange);

        int next;
        if (error > ExposureController.Deadband && atDarkEnd)
        {
            next = value + endStep;
        }
        else if (error < -ExposureController.Deadband && atBrightEnd)
        {
            next = value - endStep;
        }
        // Back toward the default only while Exposure and Gain can make up for it, so it doesn't swing back and forth
        else if ((value > brightness.Default && !atDarkEnd) || (value < brightness.Default && !atBrightEnd))
        {
            next = value > brightness.Default
                ? Math.Max(brightness.Default, value - restoreStep)
                : Math.Min(brightness.Default, value + restoreStep);
        }
        else
        {
            return null;
        }

        next = Math.Clamp(next, brightness.Min, brightness.Max);
        return next == value ? null : next;
    }

    /// <summary>
    /// Returns the contrast to write, or null when it's fine.
    /// </summary>
    public static int? NextContrast(FrameTones tones, WebcamControl contrast)
    {
        var value = contrast.Setting.Value;
        var range = contrast.Max - contrast.Min;
        var step = Math.Max(contrast.Step, range / ContrastStepsInRange);
        var highest = Math.Min(contrast.Max, contrast.Default + (int) (range * MaxContrastAboveDefault));

        int next;
        if (value < contrast.Default)
        {
            next = Math.Min(contrast.Default, value + step);
        }
        else if (value > highest)
        {
            next = highest;
        }
        else if (tones.Shadows > MaxShadows && tones.Highlights < MaxHighlightsToRaise)
        {
            next = Math.Min(highest, value + step);
        }
        else if ((tones.Shadows < MinShadows || tones.Highlights >= ClippedHighlights) && value > contrast.Default)
        {
            next = Math.Max(contrast.Default, value - step);
        }
        else
        {
            return null;
        }

        return next == value ? null : next;
    }
}
