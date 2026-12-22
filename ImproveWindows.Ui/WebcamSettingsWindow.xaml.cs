using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ImproveWindows.Ui.Webcam;

namespace ImproveWindows.Ui;

/// <summary>
/// Sliders writing straight to the camera, so the change is visible live in any app using it.
/// The webcam service stops enforcing the saved settings while this is open.
/// </summary>
internal sealed partial class WebcamSettingsWindow
{
    private readonly WebcamService _service;
    private readonly UvcCamera _camera;
    private readonly List<Row> _rows = [];
    private readonly DispatcherTimer _refreshTimer;
    private bool _isRefreshing;
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(3);

    private WebcamPreview? _preview;
    private bool _isClosed;

    // The XAML sets the slider range before the constructor has the service
    private bool _isReady;

    // Readings older than this mean the service stopped measuring
    private static readonly TimeSpan ReadingMaxAge = TimeSpan.FromSeconds(3);

    private ExposureSettings Exposure => new(
        ExposureEnabled.IsChecked == true,
        (int) Math.Round(ExposureTarget.Value),
        WhiteBalanceEnabled.IsChecked == true,
        FocusEnabled.IsChecked == true,
        (int) Math.Round(Tint.Value)
    );

    private sealed record Row(WebcamControl Control, Slider Slider, Button Minus, Button Plus, Label Value, CheckBox? Auto)
    {
        public bool IsEnabled
        {
            get => Slider.IsEnabled;
            set => Slider.IsEnabled = Minus.IsEnabled = Plus.IsEnabled = value;
        }

        public WebcamSetting Setting => Control.Setting with
        {
            Value = (int) Math.Round(Slider.Value),
            Auto = Auto?.IsChecked == true,
        };
    }

    public WebcamSettingsWindow(WebcamService service, UvcCamera camera)
    {
        InitializeComponent();

        _service = service;
        _camera = camera;
        CameraName.Content = camera.Name;

        foreach (var control in camera.GetControls())
        {
            AddRow(control);
        }

        ExposureEnabled.IsChecked = service.Exposure.Enabled;
        WhiteBalanceEnabled.IsChecked = service.Exposure.WhiteBalance;
        FocusEnabled.IsChecked = service.Exposure.Focus;
        ExposureTarget.Value = service.Exposure.TargetBrightness;
        ExposureTargetValue.Content = service.Exposure.TargetBrightness;
        Tint.Value = service.Exposure.Tint;
        TintValue.Content = DescribeTint(service.Exposure.Tint);
        _isReady = true;

        UpdateEnabledStates();
        ShowExposureReading();

        // Shows the values the camera (or the service, for exposure) picks itself, and what the service measures
        _refreshTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(500),
            DispatcherPriority.Background,
            (_, _) =>
            {
                RefreshCameraDrivenValues();
                ShowExposureReading();
            },
            Dispatcher
        );
        _refreshTimer.Start();

        _service.BeginEditing();

        Loaded += async (_, _) => await StartPreviewAsync();
    }

    private async Task StartPreviewAsync()
    {
        try
        {
            // Frames at the box's size in physical pixels, so nothing larger than what's shown is copied
            var dpi = VisualTreeHelper.GetDpi(PreviewBox);
            var preview = await WebcamPreview.StartAsync(
                WebcamService.CameraNameMatch,
                (uint) Math.Round(PreviewBox.Width * dpi.DpiScaleX),
                (uint) Math.Round(PreviewBox.Height * dpi.DpiScaleY),
                Dispatcher,
                bitmap =>
                {
                    Preview.Source = bitmap;
                    PreviewStatus.Visibility = Visibility.Collapsed;
                    _service.SetPreviewRunning(true);
                }
            );

            if (_isClosed)
            {
                if (preview is not null)
                {
                    await preview.DisposeAsync();
                }

                return;
            }

            _preview = preview;
            if (preview is null)
            {
                PreviewStatus.Text = "Camera not found for preview";
                return;
            }

            // While another app (Teams) streams, taking control succeeds but no frame ever comes:
            // give the camera back instead of holding it
            await Task.Delay(FirstFrameTimeout);
            if (Preview.Source is null && _preview == preview)
            {
                _preview = null;
                await preview.DisposeAsync();
                PreviewStatus.Text = "No preview, the camera is probably used by another app";
            }
        }
        catch (Exception e)
        {
            PreviewStatus.Text = $"No preview, the camera is probably used by another app\n{e.Message}";
        }
    }

    private void AddRow(WebcamControl control)
    {
        var rowIndex = ControlsGrid.RowDefinitions.Count;
        ControlsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var name = new Label { Content = control.Setting.Property, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider
        {
            Minimum = control.Min,
            Maximum = control.Max,
            Value = control.Setting.Value,
            SmallChange = control.Step,
            LargeChange = Math.Max(control.Step, (control.Max - control.Min) / 10),
            TickFrequency = control.Step,
            IsSnapToTickEnabled = true,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var minus = new Button { Content = "−", Width = 24, Margin = new Thickness(4, 2, 4, 2), VerticalAlignment = VerticalAlignment.Center };
        var plus = new Button { Content = "+", Width = 24, Margin = new Thickness(4, 2, 4, 2), VerticalAlignment = VerticalAlignment.Center };
        var value = new Label { Content = control.Setting.Value, VerticalAlignment = VerticalAlignment.Center };
        var auto = control.AutoSupported
            ? new CheckBox { Content = "Auto", IsChecked = control.Setting.Auto, VerticalAlignment = VerticalAlignment.Center }
            : null;

        var row = new Row(control, slider, minus, plus, value, auto);
        _rows.Add(row);

        // The slider clamps to its range and the ValueChanged handler applies it
        minus.Click += (_, _) => slider.Value -= control.Step;
        plus.Click += (_, _) => slider.Value += control.Step;

        slider.ValueChanged += (_, _) =>
        {
            value.Content = (int) Math.Round(slider.Value);
            if (!_isRefreshing)
            {
                Apply(row);
            }
        };

        if (auto is not null)
        {
            auto.Click += (_, _) =>
            {
                Apply(row);
                UpdateEnabledStates();
            };
        }

        UIElement?[] cells = [name, minus, slider, plus, value, auto];
        for (var column = 0; column < cells.Length; column++)
        {
            if (cells[column] is not { } cell)
            {
                continue;
            }

            Grid.SetRow(cell, rowIndex);
            Grid.SetColumn(cell, column);
            _ = ControlsGrid.Children.Add(cell);
        }
    }

    private void ExposureEnabledClick(object sender, RoutedEventArgs e)
    {
        _service.EditExposure(Exposure);
        UpdateEnabledStates();
        ShowExposureReading();
    }

    private void ExposureTargetChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady)
        {
            return;
        }

        ExposureTargetValue.Content = (int) Math.Round(ExposureTarget.Value);
        _service.EditExposure(Exposure);
    }

    private void TintChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady)
        {
            return;
        }

        TintValue.Content = DescribeTint((int) Math.Round(Tint.Value));
        _service.EditExposure(Exposure);
    }

    private static string DescribeTint(int tint)
    {
        return tint.ToString("+0;-0;0", CultureInfo.CurrentCulture) + "%";
    }

    /// <summary>
    /// The face box and numbers the service works from, so what it does can be checked against the preview.
    /// </summary>
    private void ShowExposureReading()
    {
        ExposureTargetRow.IsEnabled = ExposureEnabled.IsChecked == true;
        TintRow.IsEnabled = WhiteBalanceEnabled.IsChecked == true;

        var settings = Exposure;
        var reading = _service.LastReading;
        if (reading is not null && DateTime.UtcNow - reading.At > ReadingMaxAge)
        {
            reading = null;
        }

        const string notMeasuring = "Not measuring: waiting for an app to use the camera (the preview counts).";
        const string off = "Off: the camera setting below is used as it is.";

        WhiteBalanceLive.Text = !settings.WhiteBalance ? off
            : reading is null ? notMeasuring
            : DescribeWhiteBalance(reading, settings.Tint);

        FocusLive.Text = !settings.Focus ? off
            : reading is null ? notMeasuring
            : $"{FirstUpper(reading.FocusState)} · sharpness {reading.Measurement.Sharpness?.ToString("0.0", CultureInfo.CurrentCulture) ?? "-"} · focus {reading.Focus}";

        ShowFace(settings.IsAnyEnabled ? reading?.Measurement.Face : null);

        if (!settings.Enabled)
        {
            ExposureLive.Text = "Off: the camera settings below are used as they are.";
        }
        else if (reading is null)
        {
            ExposureLive.Text = notMeasuring;
        }
        else
        {
            var measurement = reading.Measurement;
            var metered = ExposureController.MeteredBrightness(measurement, reading.Target);
            var verdict = Math.Abs(reading.Target - metered) <= ExposureController.Deadband
                ? "on target"
                : metered > reading.Target ? "too bright, darkening" : "too dark, brightening";

            if (reading.State == "no face, holding")
            {
                verdict = "keeping the exposure until the face is back";
            }

            var highlights = measurement.Face is null
                ? ""
                : $" · brightest 5% {measurement.Highlights:0} (limit {ExposureController.HighlightLimit:0})";

            ExposureLive.Text =
                $"{FirstUpper(reading.State)} · brightness {measurement.Brightness:0} (target {reading.Target}){highlights}\n"
                + $"→ {verdict} · exposure {reading.Exposure} · gain {reading.Gain}\n"
                + $"Image · darkest 2% {measurement.Tones.Shadows:0} · brightest 2% {measurement.Tones.Highlights:0}"
                + $" → brightness {reading.Brightness} · contrast {reading.Contrast}\n"
                + $"Map · {reading.Map}";
        }
    }

    private static string DescribeWhiteBalance(ExposureReading reading, int tint)
    {
        if (reading.Measurement.Neutral is not { } neutral || neutral.Share < WhiteBalanceController.MinNeutralShare)
        {
            return $"Not enough grey in the image to judge the colors · white balance {reading.WhiteBalance}K";
        }

        var ratio = neutral.BlueToRed;
        var target = Math.Exp(WhiteBalanceController.TargetLogRatio(tint));
        var verdict = WhiteBalanceController.IsOnTarget(neutral, tint) ? "on target"
            : WhiteBalanceController.Error(neutral, tint) > 0 ? "too blue, warming" : "too orange, cooling";
        return $"Grey areas {neutral.Share:P0} of the image · blue/red {ratio:0.00} (target {target:0.00}) → {verdict} · white balance {reading.WhiteBalance}K";
    }

    private void ShowFace(FaceBox? face)
    {
        // The preview is uniformly stretched 16:9 like the box, so the frame fills the overlay
        if (face is null || Preview.Source is null)
        {
            FaceRectangle.Visibility = MeteredRectangle.Visibility = Visibility.Collapsed;
            return;
        }

        var width = FaceOverlay.ActualWidth;
        var height = FaceOverlay.ActualHeight;
        Place(FaceRectangle, face.X, face.Y, face.Width, face.Height);

        // The metered middle of the face
        const double inner = BrightnessMeter.FaceInnerShare;
        Place(
            MeteredRectangle,
            face.X + (face.Width * (1 - inner) / 2),
            face.Y + (face.Height * (1 - inner) / 2),
            face.Width * inner,
            face.Height * inner
        );

        void Place(FrameworkElement element, double x, double y, double w, double h)
        {
            Canvas.SetLeft(element, x * width);
            Canvas.SetTop(element, y * height);
            element.Width = w * width;
            element.Height = h * height;
            element.Visibility = Visibility.Visible;
        }
    }

    private static string FirstUpper(string text)
    {
        return text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
    }

    private void Apply(Row row)
    {
        var result = _camera.Set(row.Setting);
        row.Slider.ToolTip = result == 0 ? null : $"Error 0x{result:X8}";
    }

    private void UpdateEnabledStates()
    {
        var settings = _rows.Select(x => x.Setting).ToArray();
        var driven = Exposure;
        foreach (var row in _rows)
        {
            var setting = row.Setting;
            var isDrivenByService = driven.Drives(setting);
            row.IsEnabled = !setting.Auto && !setting.IsDrivenByCamera(settings) && !isDrivenByService;
            if (row.Auto is not null)
            {
                row.Auto.IsEnabled = !isDrivenByService;
            }
        }
    }

    private void RefreshCameraDrivenValues()
    {
        var current = _camera.GetControls().ToDictionary(x => x.Setting.Property);

        _isRefreshing = true;
        try
        {
            foreach (var row in _rows.Where(x => !x.IsEnabled))
            {
                if (current.TryGetValue(row.Control.Setting.Property, out var control))
                {
                    row.Slider.Value = control.Setting.Value;
                }
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void DefaultsBtnClick(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            if (row.Auto is not null)
            {
                row.Auto.IsChecked = true;
            }

            _isRefreshing = true;
            row.Slider.Value = row.Control.Default;
            _isRefreshing = false;

            Apply(row);
        }

        UpdateEnabledStates();
    }

    private void SaveBtnClick(object sender, RoutedEventArgs e)
    {
        _service.SaveSettings(_camera.Name, _rows.Select(x => x.Setting).ToArray(), Exposure);
        Close();
    }

    private void CancelBtnClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _isClosed = true;
        _refreshTimer.Stop();
        _camera.Dispose();

        if (_preview is not null)
        {
            _ = _preview.DisposeAsync().AsTask();
            _preview = null;
        }

        // Without save, this puts the saved settings back
        _service.EndEditing();

        base.OnClosing(e);
    }
}
