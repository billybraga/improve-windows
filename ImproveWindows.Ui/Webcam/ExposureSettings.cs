namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// What the webcam service drives itself from the image instead of using fixed camera settings.
/// </summary>
/// <param name="Enabled">Exposure, Gain, Brightness and Contrast, to keep the face at <paramref name="TargetBrightness"/> (0-255) without blowing out its highlights.</param>
/// <param name="WhiteBalance">White balance, so the nearly grey parts of the image come out grey.</param>
/// <param name="Focus">Focus, on the face.</param>
/// <param name="Tint">With <paramref name="WhiteBalance"/>, how much warmer (positive) or cooler (negative) than grey the grey parts come out, in percent of their blue / red ratio.</param>
internal sealed record ExposureSettings(bool Enabled, int TargetBrightness, bool WhiteBalance = false, bool Focus = false, int Tint = 0)
{
    public static readonly ExposureSettings Default = new(false, 125);

    public bool IsAnyEnabled => Enabled || WhiteBalance || Focus;

    /// <summary>
    /// Whether the service sets this camera setting itself, so the saved value doesn't apply.
    /// </summary>
    public bool Drives(WebcamSetting setting)
    {
        return setting.Property switch
        {
            "Exposure" or "Gain" or "Brightness" or "Contrast" => Enabled,
            "WhiteBalance" => WhiteBalance,
            "Focus" => Focus,
            _ => false,
        };
    }
}

/// <summary>
/// The latest step of the service's image adjustments, shown live in the settings window.
/// </summary>
internal sealed record ExposureReading(
    Measurement Measurement,
    int Target,
    int Exposure,
    int Gain,
    int Brightness,
    int Contrast,
    string State,
    int? WhiteBalance,
    int? Focus,
    string FocusState,
    string Map,
    DateTime At
);
