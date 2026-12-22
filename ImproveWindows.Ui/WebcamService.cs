using System.IO;
using ImproveWindows.Core.Services;
using ImproveWindows.Ui.Webcam;
using Microsoft.Win32;

namespace ImproveWindows.Ui;

/// <summary>
/// The C615 forgets its image settings (white balance, brightness, ...) whenever it resets
/// (reconnect, sleep, reboot, sometimes when an app opens it), so the saved settings are re-applied whenever they drift.
/// Optionally drives exposure, white balance and focus itself from the face (the camera's own auto modes aren't good)
/// while an app uses the camera.
/// </summary>
internal sealed class WebcamService : AppService
{
    public const string CameraNameMatch = "C615";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);

    // The camera can take a few seconds to come back after resume / unlock
    private static readonly TimeSpan DelayAfterSystemEvent = TimeSpan.FromSeconds(3);

    // Long enough for a written exposure to show in the next measured frame
    private static readonly TimeSpan ExposureInterval = TimeSpan.FromSeconds(1);
    private const int ExposureLogEvery = 60;

    // Right after a jump, the next step comes as soon as the camera shows it, so a big change settles in a second or two
    private static readonly TimeSpan SettlingInterval = TimeSpan.FromMilliseconds(500);
    private const double SettlingStops = 0.25;

    private static readonly TimeSpan MapSaveInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan NoFaceHold = TimeSpan.FromSeconds(10);

    // Long enough for the lens to move and a frame to come at the new position
    private static readonly TimeSpan FocusInterval = TimeSpan.FromMilliseconds(400);

    private readonly WebcamSettingsStore _store = new();
    private readonly SemaphoreSlim _checkNow = new(0);
    private bool? _wasConnected;
    private volatile bool _isEditing;
    private volatile bool _isPreviewRunning;
    private volatile ExposureSettings _exposure = ExposureSettings.Default;
    private volatile ExposureSettings? _exposureWhileEditing;

    private readonly Lock _statusLock = new();
    private string _settingsStatus = "Starting";
    private bool _settingsStatusIsError;
    private string? _exposureStatus;

    // Only used by the image loop
    private readonly FocusController _focus = new();
    private BrightnessMeter? _meter;
    private UvcCamera? _camera;
    private DateTime _lastFaceAt = DateTime.MinValue;
    private int _ticks;

    // What the exposure learned about the camera and the room, kept between runs
    private ExposureMap _map = new();
    private DateTime _mapSavedAt = DateTime.UtcNow;
    private string _mapState = "";

    // Set when the last step moved the light enough to look again soon
    private bool _isExposureSettling;

    // The face's brightness and the light just before the last step, to learn the camera's response from its result
    private (double Stops, double Brightness)? _beforeStep;

    // Reset when face exposure turns off, so turning it on (or starting the app with it on) starts from good values
    private bool _startingTonesWritten;

    // Small drifts must last a few seconds before they're corrected, and once corrected the setting rests until the image
    // is clearly off again, so the picture doesn't shift a little every second when someone moves or the light flickers
    private readonly Patience _exposurePatience = new(settle: ExposureController.Deadband, wake: 14, immediate: 40, ticks: 3);
    private readonly Patience _whiteBalancePatience = new(settle: 0.03, wake: 0.06, immediate: 0.2, ticks: 4);
    private readonly Patience _contrastPatience = new(settle: 0, wake: 0, immediate: double.MaxValue, ticks: 5);

    /// <summary>
    /// The exposure settings in effect: while the settings window is open, the ones being edited, live.
    /// </summary>
    public ExposureSettings Exposure => _exposureWhileEditing ?? _exposure;

    /// <summary>
    /// Null while the service isn't measuring.
    /// </summary>
    public ExposureReading? LastReading { get; private set; }

    protected override async Task StartAsync(CancellationToken cancellationToken)
    {
        SystemEvents.SessionSwitch += OnSessionSwitch;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        _exposure = _store.LoadExposure();
        _map = _store.LoadExposureMap();
        // Off the UI thread: frames are copied and averaged every second
        var exposureTask = Task.Run(() => RunExposureAsync(cancellationToken), cancellationToken);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await Task.Run(EnsureSettings, cancellationToken);
                }
                // ERROR_OPERATION_ABORTED: the camera was resetting (often right after an app released it), try again soon
                catch (System.Runtime.InteropServices.COMException e) when (e.HResult == unchecked((int) 0x800703E3))
                {
                    LogInfo("Camera busy resetting, checking again in a few seconds");
                    await Task.Delay(DelayAfterSystemEvent, cancellationToken);
                    continue;
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    SetSettingsStatus("Error", true);
                    LogError(e);
                }

                if (await _checkNow.WaitAsync(CheckInterval, cancellationToken))
                {
                    await Task.Delay(DelayAfterSystemEvent, cancellationToken);
                }
            }
        }
        finally
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _wasConnected = null;

            try
            {
                await exposureTask;
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    public void BeginEditing()
    {
        _exposureWhileEditing = _exposure;
        _isEditing = true;
        SetSettingsStatus("Editing settings");
    }

    /// <summary>
    /// Applied live while editing, until saved or canceled.
    /// </summary>
    public void EditExposure(ExposureSettings settings)
    {
        _exposureWhileEditing = settings;
    }

    /// <summary>
    /// While the settings window's preview streams, the face is measured from it too.
    /// </summary>
    public void SetPreviewRunning(bool isRunning)
    {
        _isPreviewRunning = isRunning;
    }

    public void EndEditing()
    {
        _isEditing = false;
        _isPreviewRunning = false;
        _exposureWhileEditing = null;
        _ = _checkNow.Release();
    }

    public void SaveSettings(string cameraName, IReadOnlyCollection<WebcamSetting> settings, ExposureSettings exposure)
    {
        _store.Save(settings);
        _store.SaveExposure(exposure);
        _exposure = exposure;

        LogInfo($"Saved {settings.Count} settings from {cameraName} to {_store.FilePath}");
        foreach (var setting in settings)
        {
            LogInfo($"  {Describe(setting)}");
        }

        LogInfo(
            $"Driven by this service: exposure {(exposure.Enabled ? $"on, target brightness {exposure.TargetBrightness}" : "off")}, "
            + $"white balance {(exposure.WhiteBalance ? $"on, tint {exposure.Tint:+0;-0;0}%" : "off")}, focus {(exposure.Focus ? "on" : "off")}"
        );
    }

    private void EnsureSettings()
    {
        if (_isEditing)
        {
            return;
        }

        var saved = _store.Load();
        if (saved is null)
        {
            SetSettingsStatus("No saved settings, set them with ⚙");
            return;
        }

        var current = UvcCamera.Read(CameraNameMatch);
        if (current is null)
        {
            if (_wasConnected != false)
            {
                LogInfo($"No camera matching {CameraNameMatch}");
            }

            _wasConnected = false;
            SetSettingsStatus("Camera not connected");
            return;
        }

        if (_wasConnected != true)
        {
            LogInfo($"Camera connected: {current.Value.CameraName}");
        }

        _wasConnected = true;

        var driven = Exposure;
        var drifted = saved
            .Where(s => !s.IsDrivenByCamera(saved))
            .Where(s => !driven.Drives(s))
            .Where(s => current.Value.Settings.FirstOrDefault(c => c.Kind == s.Kind && c.Property == s.Property) is not { } c || !s.Matches(c))
            .ToArray();

        if (drifted.Length == 0)
        {
            SetSettingsStatus("Settings ok");
            return;
        }

        var results = UvcCamera.Write(CameraNameMatch, drifted);
        if (results is null)
        {
            SetSettingsStatus("Camera not connected");
            return;
        }

        var failures = results.Where(r => r.Result != 0).ToArray();
        foreach (var (setting, result) in failures)
        {
            LogInfo($"Setting {setting.Property} failed: 0x{result:X8}");
        }

        LogInfo($"Re-applied {string.Join(", ", drifted.Select(Describe))}");
        SetSettingsStatus($"Re-applied {drifted.Length} settings at {DateTime.Now:HH:mm}", failures.Length > 0);
    }

    /// <summary>
    /// Only measures while another app streams, so the camera (and its light) never turns on just for this.
    /// </summary>
    private async Task RunExposureAsync(CancellationToken cancellationToken)
    {
        using var activity = new CameraActivity(CameraNameMatch);

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Faster while focusing: each lens position needs a frame
                await Task.Delay(
                    _focus.IsBusy ? FocusInterval : _isExposureSettling ? SettlingInterval : ExposureInterval,
                    cancellationToken
                );

                try
                {
                    var settings = Exposure;
                    if (!settings.Enabled)
                    {
                        _startingTonesWritten = false;
                    }

                    // The settings window's preview is this app's own stream, so it's told directly
                    if (!settings.IsAnyEnabled || !(_isPreviewRunning || activity.IsUsedByOtherApp))
                    {
                        await StopMeasuringAsync();
                        SetExposureStatus(settings.IsAnyEnabled ? "image idle" : null);
                        continue;
                    }

                    await AdjustImageAsync(settings);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    LogError(e);
                    SetExposureStatus("image error");
                    await StopMeasuringAsync();
                }
            }
        }
        finally
        {
            await StopMeasuringAsync();
            SetExposureStatus(null);
        }
    }

    private async Task AdjustImageAsync(ExposureSettings settings)
    {
        if (_meter is null)
        {
            _meter = await BrightnessMeter.StartAsync(CameraNameMatch);
            _camera = UvcCamera.Open(CameraNameMatch);
            if (_meter is null || _camera is null)
            {
                await StopMeasuringAsync();
                SetExposureStatus("image: camera not found");
                return;
            }

            LogInfo($"Image: camera in use, measuring {_meter.Format}");
        }

        var measurement = await _meter.MeasureAsync();
        if (measurement is null)
        {
            LastReading = null;
            SetExposureStatus($"image: waiting for frames ({_meter.WaitingReason})");
            return;
        }

        var controls = _camera!.GetControls().ToDictionary(x => x.Setting.Property);
        if (measurement.Face is not null)
        {
            _lastFaceAt = DateTime.UtcNow;
        }

        // Exposure and white balance wait while the lens searches, so the sharpness only changes with the focus
        var focus = settings.Focus ? AdjustFocus(measurement, controls) : null;
        var (state, exposure, gain, brightness, contrast) = settings.Enabled && !_focus.IsBusy
            ? AdjustExposure(measurement, settings.TargetBrightness, controls)
            : ("exposure off", Value(controls, "Exposure"), Value(controls, "Gain"), Value(controls, "Brightness"), Value(controls, "Contrast"));
        var whiteBalance = settings.WhiteBalance && !_focus.IsBusy ? AdjustWhiteBalance(measurement, settings.Tint, controls) : null;

        LastReading = new ExposureReading(
            measurement,
            settings.TargetBrightness,
            exposure,
            gain,
            brightness,
            contrast,
            state,
            whiteBalance,
            focus,
            settings.Focus ? _focus.State : "focus off",
            settings.Enabled ? _mapState : "",
            DateTime.UtcNow
        );

        var parts = new List<string>();
        if (settings.Enabled)
        {
            parts.Add($"{state}: brightness {ExposureController.MeteredBrightness(measurement, settings.TargetBrightness):0}/{settings.TargetBrightness}, exposure {exposure}, gain {gain}, brightness {brightness}, contrast {contrast}");
        }

        if (whiteBalance is not null)
        {
            parts.Add($"white balance {whiteBalance}K");
        }

        if (focus is not null)
        {
            parts.Add($"{_focus.State} {focus}");
        }

        SetExposureStatus(string.Join(", ", parts));

        if (++_ticks % ExposureLogEvery == 0)
        {
            LogInfo($"Image: {string.Join(", ", parts)}");
        }

        SaveMap();
    }

    /// <returns>The state shown, and the exposure, gain, brightness and contrast now set.</returns>
    private (string State, int Exposure, int Gain, int Brightness, int Contrast) AdjustExposure(
        Measurement measurement,
        int target,
        Dictionary<string, WebcamControl> controls
    )
    {
        if (!controls.TryGetValue("Exposure", out var exposure) || !controls.TryGetValue("Gain", out var gain))
        {
            return ("no exposure or gain control", 0, 0, Value(controls, "Brightness"), Value(controls, "Contrast"));
        }

        var isStarting = false;
        if (!_startingTonesWritten)
        {
            _startingTonesWritten = true;
            var starting = WriteStartingTones(controls);
            if (starting.Length > 0)
            {
                LogInfo($"Image: starting from {string.Join(", ", starting)}");
                isStarting = true;
            }
        }

        var (state, exposureValue, gainValue) = AdjustExposureAndGain(measurement, target, exposure, gain, isStarting, out var isHolding);

        // This frame was measured before the new tones, the next one shows them
        if (isStarting)
        {
            return ("starting", exposureValue, gainValue, Value(controls, "Brightness"), Value(controls, "Contrast"));
        }
        var changed = exposureValue != exposure.Setting.Value || gainValue != gain.Setting.Value;

        var brightnessValue = Value(controls, "Brightness");
        if (controls.TryGetValue("Brightness", out var brightness))
        {
            var error = isHolding ? (double?) null : target - ExposureController.MeteredBrightness(measurement, target);
            var next = ToneController.NextBrightness(error, brightness, exposure, exposureValue, gain, gainValue);
            if (next is null && brightness.Setting.Auto)
            {
                next = brightness.Setting.Value;
            }

            if (next is { } value)
            {
                Write(brightness, value);
                brightnessValue = value;
                changed = true;
            }
        }

        // One change at a time: contrast also moves the face's brightness, which Exposure and Gain then follow
        var contrastValue = Value(controls, "Contrast");
        if (controls.TryGetValue("Contrast", out var contrast))
        {
            var next = changed || isHolding ? null : ToneController.NextContrast(measurement.Tones, contrast);
            if (!_contrastPatience.Confirm(next is { } wanted ? Math.Sign(wanted - contrast.Setting.Value) : 0))
            {
                next = null;
            }
            if (next is null && contrast.Setting.Auto)
            {
                next = contrast.Setting.Value;
            }

            if (next is { } value)
            {
                Write(contrast, value);
                contrastValue = value;
            }
        }

        return (state, exposureValue, gainValue, brightnessValue, contrastValue);
    }

    /// <summary>
    /// Writes the starting Brightness and Contrast where they differ, and updates <paramref name="controls"/> to match.
    /// </summary>
    /// <returns>What was written, for the log.</returns>
    private string[] WriteStartingTones(Dictionary<string, WebcamControl> controls)
    {
        var written = new List<string>();
        foreach (var (property, value) in new[] { ("Brightness", ToneController.StartingBrightness), ("Contrast", ToneController.StartingContrast) })
        {
            if (!controls.TryGetValue(property, out var control))
            {
                continue;
            }

            var clamped = Math.Clamp(value, control.Min, control.Max);
            if (control.Setting.Value == clamped && !control.Setting.Auto)
            {
                continue;
            }

            Write(control, clamped);
            controls[property] = control with { Setting = control.Setting with { Value = clamped, Auto = false } };
            written.Add($"{property} {control.Setting.Value} → {clamped}");
        }

        return written.ToArray();
    }

    /// <returns>The state shown, and the exposure and gain now set.</returns>
    private (string State, int Exposure, int Gain) AdjustExposureAndGain(
        Measurement measurement,
        int target,
        WebcamControl exposure,
        WebcamControl gain,
        bool isStarting,
        out bool isHolding
    )
    {
        var now = DateTime.UtcNow;
        var brightness = ExposureController.MeteredBrightness(measurement, target);
        var stops = ExposureMap.Stops(exposure.Setting.Value, gain.Setting.Value, gain);
        var sceneLight = ExposureMap.SceneLight(measurement.Tones.Mean, stops);
        var wasSettled = !_isExposureSettling;
        var hasFace = measurement.Face is not null;
        var isMeasurable = hasFace && ExposureController.IsMeasurable(brightness);

        // What the last step did to the face says how strongly the camera responds to each stop
        if (_beforeStep is { } before && isMeasurable)
        {
            _ = _map.LearnResponse(before.Brightness, before.Stops, brightness, stops);
        }

        _beforeStep = null;
        var predicted = _map.Predict(sceneLight, target);

        // Looking away or leaning out of frame for a moment shouldn't change the exposure for the room
        isHolding = !hasFace && now - _lastFaceAt < NoFaceHold;
        var state = hasFace ? "face" : isHolding ? "no face, holding" : "no face, whole frame";

        // The face can't be measured yet (this frame has the old tones, or it's too dark or bright to find it):
        // what the map learned for a scene this bright is the best guess, then the whole frame if it learned nothing
        ExposureStep? next;
        if (isHolding)
        {
            next = null;
        }
        else if (isStarting)
        {
            next = ExposureController.FromMap(predicted, exposure, gain);
        }
        else if (!hasFace && predicted is not null)
        {
            next = ExposureController.FromMap(predicted, exposure, gain);
            state = "no face, from map";
        }
        else
        {
            next = PatientStep(brightness, target, predicted, exposure, gain, ref state);
        }

        // On target and steady: this is the right exposure for a scene this bright
        if (next is null && hasFace && wasSettled && !isStarting && Math.Abs(target - brightness) <= ExposureController.Deadband)
        {
            _map.LearnScene(sceneLight, stops + _map.StopsToTarget(brightness, target), target, now);
        }

        _mapState = DescribeMap(predicted, exposure, gain);

        // The camera may have switched back to its own auto exposure when it reset
        if (next is null && (exposure.Setting.Auto || gain.Setting.Auto))
        {
            next = new ExposureStep(exposure.Setting.Value, gain.Setting.Value, "manual again");
        }

        if (next is not { } values)
        {
            _isExposureSettling = false;
            return (state, exposure.Setting.Value, gain.Setting.Value);
        }

        Write(exposure, values.Exposure);
        Write(gain, values.Gain);

        var newStops = ExposureMap.Stops(values.Exposure, values.Gain, gain);
        _isExposureSettling = Math.Abs(newStops - stops) >= SettlingStops;
        if (isMeasurable && !isStarting)
        {
            _beforeStep = (stops, brightness);
        }

        // Gain moves a little every second: only the exposure steps and jumps are worth logging
        if (values.Exposure != exposure.Setting.Value || _isExposureSettling)
        {
            LogInfo(
                $"Exposure: {state}, {values.How}, brightness {brightness:0} for target {target}: "
                + $"exposure {exposure.Setting.Value} → {values.Exposure}, gain {gain.Setting.Value} → {values.Gain} "
                + $"({newStops - stops:+0.0;-0.0} stops, response {_map.Response:0.00})"
            );
        }

        return ($"{state}, {values.How}", values.Exposure, values.Gain);
    }

    /// <summary>
    /// The measured step, once <see cref="_exposurePatience"/> says the error is worth correcting.
    /// </summary>
    private ExposureStep? PatientStep(double brightness, int target, double? predicted, WebcamControl exposure, WebcamControl gain, ref string state)
    {
        // Clipped, how far off it is can't be told: always worth fixing right away. On target, Next only rebalances.
        var error = target - brightness;
        var isOnTarget = Math.Abs(error) <= ExposureController.Deadband;
        var shouldCorrect = _exposurePatience.ShouldCorrect(error) || !ExposureController.IsMeasurable(brightness);
        if (!shouldCorrect && !isOnTarget)
        {
            state += ", waiting";
            return null;
        }

        return ExposureController.Next(brightness, target, _map, predicted, exposure, gain);
    }

    private string DescribeMap(double? predicted, WebcamControl exposure, WebcamControl gain)
    {
        var learned = $"{_map.SceneCount} light levels learned, response {_map.Response:0.00}";
        if (predicted is not { } stops)
        {
            return $"{learned}, nothing to predict from yet";
        }

        var (exposureValue, gainValue) = ExposureController.Split(stops, exposure, gain);
        return $"{learned}, expects exposure {exposureValue} · gain {gainValue} here";
    }

    /// <summary>
    /// Saves what the exposure learned, at most every <see cref="MapSaveInterval"/> unless <paramref name="now"/> is set.
    /// </summary>
    private void SaveMap(bool now = false)
    {
        if (!_map.IsDirty || (!now && DateTime.UtcNow - _mapSavedAt < MapSaveInterval))
        {
            return;
        }

        _mapSavedAt = DateTime.UtcNow;
        try
        {
            _store.SaveExposureMap(_map);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogError(e);
        }
    }

    /// <returns>The white balance now set, null without the control.</returns>
    private int? AdjustWhiteBalance(Measurement measurement, int tint, Dictionary<string, WebcamControl> controls)
    {
        if (!controls.TryGetValue("WhiteBalance", out var whiteBalance))
        {
            return null;
        }

        var next = measurement.Neutral is { Share: >= WhiteBalanceController.MinNeutralShare } neutral
            && _whiteBalancePatience.ShouldCorrect(WhiteBalanceController.Error(neutral, tint))
                ? WhiteBalanceController.Next(neutral, whiteBalance, tint)
                : null;
        if (next is null && whiteBalance.Setting.Auto)
        {
            next = whiteBalance.Setting.Value;
        }

        if (next is not { } value)
        {
            return whiteBalance.Setting.Value;
        }

        Write(whiteBalance, value);
        return value;
    }

    /// <returns>The focus now set, null without the control.</returns>
    private int? AdjustFocus(Measurement measurement, Dictionary<string, WebcamControl> controls)
    {
        if (!controls.TryGetValue("Focus", out var focus))
        {
            return null;
        }

        // Without a face there's nothing to focus on: keep the lens where it is
        if (measurement is not { Sharpness: { } sharpness, Face: { } face })
        {
            if (focus.Setting.Auto)
            {
                Write(focus, focus.Setting.Value);
            }

            return focus.Setting.Value;
        }

        var wasBusy = _focus.IsBusy;
        var next = _focus.Next(sharpness, face.Width, focus);
        if (!wasBusy && _focus.IsBusy)
        {
            LogInfo($"Focus: {_focus.State} from {focus.Setting.Value}, sharpness {sharpness:0.0}");
        }

        if (next is not { } value)
        {
            return focus.Setting.Value;
        }

        Write(focus, value);
        if (_focus.State == "in focus")
        {
            LogInfo($"Focus: settled at {value}");
        }

        return value;
    }

    private static int Value(Dictionary<string, WebcamControl> controls, string property)
    {
        return controls.TryGetValue(property, out var control) ? control.Setting.Value : 0;
    }

    private void Write(WebcamControl control, int value)
    {
        var result = _camera!.Set(control.Setting with { Value = value, Auto = false });
        if (result != 0)
        {
            LogInfo($"Image: writing {control.Setting.Property} {value} failed: 0x{result:X8}");
        }
    }

    private async Task StopMeasuringAsync()
    {
        LastReading = null;
        _focus.Reset();
        _isExposureSettling = false;
        _beforeStep = null;
        _exposurePatience.Reset();
        _whiteBalancePatience.Reset();
        _contrastPatience.Reset();

        _camera?.Dispose();
        _camera = null;

        if (_meter is not null)
        {
            var stopping = _meter;
            _meter = null;
            LogInfo($"Image: stopped measuring, exposure map: {_map.SceneCount} light levels learned, response {_map.Response:0.00}");
            SaveMap(now: true);
            await stopping.DisposeAsync();
        }
    }

    private void SetSettingsStatus(string status, bool isError = false)
    {
        lock (_statusLock)
        {
            _settingsStatus = status;
            _settingsStatusIsError = isError;
            UpdateStatus();
        }
    }

    private void SetExposureStatus(string? status)
    {
        lock (_statusLock)
        {
            if (status == _exposureStatus)
            {
                return;
            }

            _exposureStatus = status;
            UpdateStatus();
        }
    }

    private void UpdateStatus()
    {
        // Keyed on the settings status only, so the changing brightness numbers don't flood the log
        var message = _exposureStatus is null ? _settingsStatus : $"{_settingsStatus} · {_exposureStatus}";
        SetStatusKey(_settingsStatus, message, _settingsStatusIsError);
    }

    private static string Describe(WebcamSetting setting)
    {
        return setting.Auto ? $"{setting.Property} auto" : $"{setting.Property} {setting.Value}";
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.SessionLogon or SessionSwitchReason.ConsoleConnect)
        {
            LogInfo($"Checking after {e.Reason}");
            _ = _checkNow.Release();
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume)
        {
            LogInfo("Checking after resume");
            _ = _checkNow.Release();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _checkNow.Dispose();

            // Normally already released when the image loop stops
            _camera?.Dispose();
        }

        base.Dispose(disposing);
    }
}
