namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// The settings that bring the face to the target in one step, from how far off it is and what the
/// <see cref="ExposureMap"/> learned, instead of nudging the gain a little every second.
/// The light wanted is then split between Exposure (log2 seconds, each step doubles the light) and Gain: longer exposure
/// is preferred over gain (less noise), but never longer than what keeps 30 fps.
/// </summary>
internal static class ExposureController
{
    // Brightness difference (0-255) that isn't worth correcting, so the image doesn't flicker around the target
    public const int Deadband = 8;

    // -5 is 1/32 s: anything longer makes the camera drop below 30 fps
    private const int LongestExposureAt30Fps = -5;

    // Above this many stops of gain, one stop is traded for a longer exposure (less noise, same brightness).
    // Well above the one stop left after a shorter exposure, so the two trades don't undo each other even if the gain curve is off.
    private const double GainStopsBeforeLongerExposure = 1.75;

    // When the brightest 5% of the face goes above this, it looks overexposed (shine, washed out skin)
    public const double HighlightLimit = 225;

    // Short of the full correction, so a response learned a bit low doesn't overshoot and swing back
    private const double Damping = 0.85;

    // Near black or white the brightness no longer says how far off it is, only in which direction
    private const double MinMeasurable = 20;
    private const double MaxMeasurable = 235;

    // At most this much in one step: a frame taken before the last change shouldn't send the exposure across the range
    private const double MaxJumpStops = 4;

    // Clipped without a map, how far to go is unknown: far enough to cross the range in a few steps
    private const double ClippedStepStops = 3;

    // Without a face, the map's settings aren't worth changing for less than this (the frame's own noise)
    private const double MapDeadbandStops = 0.4;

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
    /// Whether the brightness says how far off it is, not only in which direction.
    /// </summary>
    public static bool IsMeasurable(double brightness)
    {
        return brightness is >= MinMeasurable and <= MaxMeasurable;
    }

    /// <summary>
    /// Returns the exposure and gain to write, or null when the current ones are fine.
    /// </summary>
    /// <param name="brightness">The metered brightness.</param>
    /// <param name="predicted">The stops the map expects to put the face on target in this scene, null before it learned any.</param>
    public static ExposureStep? Next(double brightness, int target, ExposureMap map, double? predicted, WebcamControl exposure, WebcamControl gain)
    {
        var error = target - brightness;
        var stops = ExposureMap.Stops(exposure.Setting.Value, gain.Setting.Value, gain);

        double wanted;
        var how = "measured";
        if (Math.Abs(error) <= Deadband)
        {
            // On target: only trading gain for exposure when the gain does too much of the work
            wanted = stops;
            how = "rebalancing";
        }
        else
        {
            wanted = stops + (map.StopsToTarget(brightness, target) * Damping);

            // Clipped, the measurement underestimates how far to go: the map may know better, otherwise a big step
            if (!IsMeasurable(brightness))
            {
                var atLeast = stops + (Math.Sign(error) * ClippedStepStops);
                wanted = error > 0 ? Math.Max(wanted, atLeast) : Math.Min(wanted, atLeast);

                if (predicted is { } fromMap
                    && Math.Sign(fromMap - stops) == Math.Sign(error)
                    && Math.Abs(fromMap - stops) > Math.Abs(wanted - stops))
                {
                    wanted = fromMap;
                    how = "map";
                }
            }

            wanted = Math.Clamp(wanted, stops - MaxJumpStops, stops + MaxJumpStops);
        }

        var (exposureValue, gainValue) = Split(wanted, exposure, gain);

        // A correction smaller than the gain resolution still moves by one step
        if (Math.Abs(error) > Deadband && exposureValue == exposure.Setting.Value && gainValue == gain.Setting.Value)
        {
            gainValue = Math.Clamp(gainValue + (Math.Sign(error) * Math.Max(1, gain.Step)), gain.Min, gain.Max);
        }

        // At the end of both ranges there's nothing left to do
        return exposureValue == exposure.Setting.Value && gainValue == gain.Setting.Value
            ? null
            : new ExposureStep(exposureValue, gainValue, how);
    }

    /// <summary>
    /// Without a face to measure, goes to what the map learned puts the face on target in a scene this bright, so the face
    /// comes out right (and can be found) when it shows up. Null when it's already close or nothing was learned.
    /// </summary>
    public static ExposureStep? FromMap(double? predicted, WebcamControl exposure, WebcamControl gain)
    {
        var stops = ExposureMap.Stops(exposure.Setting.Value, gain.Setting.Value, gain);
        if (predicted is not { } wanted || Math.Abs(wanted - stops) < MapDeadbandStops)
        {
            return null;
        }

        var (exposureValue, gainValue) = Split(Math.Clamp(wanted, stops - MaxJumpStops, stops + MaxJumpStops), exposure, gain);
        return exposureValue == exposure.Setting.Value && gainValue == gain.Setting.Value
            ? null
            : new ExposureStep(exposureValue, gainValue, "map");
    }

    /// <summary>
    /// The longest exposure that keeps 30 fps.
    /// </summary>
    public static int LongestExposure(WebcamControl exposure)
    {
        return Math.Min(exposure.Max, LongestExposureAt30Fps);
    }

    /// <summary>
    /// The exposure and gain that let in <paramref name="stops"/>: the current exposure while the gain can make up for it
    /// without too much noise (so the exposure doesn't flip back and forth), otherwise the longest one that needs no
    /// more than a stop of gain.
    /// </summary>
    public static (int Exposure, int Gain) Split(double stops, WebcamControl exposure, WebcamControl gain)
    {
        var longest = LongestExposure(exposure);
        var current = exposure.Setting.Value;
        var gainStops = stops - current;

        var keepsCurrent = current >= exposure.Min
            && current <= longest
            && (gainStops is >= 0 and <= GainStopsBeforeLongerExposure
                || (current == longest && gainStops >= 0)
                || (current == exposure.Min && gainStops < 0));

        int exposureValue;
        if (keepsCurrent)
        {
            exposureValue = current;
        }
        else
        {
            var step = Math.Max(1, exposure.Step);
            exposureValue = Math.Clamp(exposure.Min + ((int) Math.Floor((stops - exposure.Min) / step) * step), exposure.Min, longest);
        }

        var gainValue = gain.Min + ((stops - exposureValue) / ExposureMap.GainStopsInRange * (gain.Max - gain.Min));
        return (exposureValue, SnapGain(gainValue, gain));
    }

    private static int SnapGain(double value, WebcamControl gain)
    {
        var step = Math.Max(1, gain.Step);
        var snapped = gain.Min + ((int) Math.Round((Math.Clamp(value, gain.Min, gain.Max) - gain.Min) / step) * step);
        return Math.Clamp(snapped, gain.Min, gain.Max);
    }
}

/// <param name="How">What the step comes from, for the status: measured, map or rebalancing.</param>
internal readonly record struct ExposureStep(int Exposure, int Gain, string How);
