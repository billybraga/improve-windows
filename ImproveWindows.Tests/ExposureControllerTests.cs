using FluentAssertions;
using ImproveWindows.Ui.Webcam;

namespace ImproveWindows.Tests;

public class ExposureControllerTests
{
    private const int Target = 125;

    [Theory]
    // Dark room, camera left at its shortest exposure
    [InlineData(6.5, -11, 0, 4)]
    // Very bright room, camera left at its longest exposure and full gain: the whole range away, mostly clipped white
    [InlineData(10.5, -5, 255, 6)]
    // Already close
    [InlineData(6, -6, 40, 2)]
    public void ReachesTheTargetInAFewSteps(double faceLight, int startExposure, int startGain, int maxSteps)
    {
        var camera = new SimulatedCamera(faceLight, startExposure, startGain);
        var loop = new ExposureLoop(new ExposureMap());

        var steps = loop.RunUntilSettled(camera, maxTicks: 30);

        steps.Should().BeLessThanOrEqualTo(maxSteps);
        Math.Abs(camera.FaceBrightness - Target).Should().BeLessThanOrEqualTo(ExposureController.Deadband);
    }

    [Fact]
    public void StaysStillOnceOnTarget()
    {
        var camera = new SimulatedCamera(6.5, -11, 0);
        var loop = new ExposureLoop(new ExposureMap());
        _ = loop.RunUntilSettled(camera, maxTicks: 30);

        var writes = 0;
        for (var i = 0; i < 20; i++)
        {
            writes += loop.Tick(camera, hasFace: true) ? 1 : 0;
        }

        writes.Should().Be(0);
    }

    [Fact]
    public void LearnsTheCameraResponse()
    {
        var map = new ExposureMap();
        var loop = new ExposureLoop(map);

        // Lights going on and off
        foreach (var faceLight in new[] { 6.5, 9.0, 5.0, 8.0, 6.0 })
        {
            var camera = new SimulatedCamera(faceLight, -11, 0);
            _ = loop.RunUntilSettled(camera, maxTicks: 30);
        }

        map.Response.Should().BeApproximately(SimulatedCamera.TrueResponse, 0.15);
    }

    [Fact]
    public void JumpsToWhatTheMapLearnedWithoutSeeingTheFace()
    {
        var map = new ExposureMap();
        var loop = new ExposureLoop(map);
        foreach (var faceLight in new[] { 5.0, 6.5, 8.0, 9.5 })
        {
            var learning = new SimulatedCamera(faceLight, -8, 0);
            _ = loop.RunUntilSettled(learning, maxTicks: 30);
            for (var i = 0; i < 5; i++)
            {
                _ = loop.Tick(learning, hasFace: true);
            }
        }

        map.SceneCount.Should().BeGreaterThan(0);

        // The camera opens far too dark for the face to be found: one step from the map is enough
        var camera = new SimulatedCamera(7, -11, 0);
        loop.Tick(camera, hasFace: false).Should().BeTrue();
        Math.Abs(camera.FaceBrightness - Target).Should().BeLessThan(25);
    }

    [Fact]
    public void SavedMapPredictsTheSame()
    {
        var map = new ExposureMap();
        map.LearnScene(-3, -6.2, Target, DateTime.UtcNow);
        map.LearnScene(-1, -8.1, Target, DateTime.UtcNow);
        _ = map.LearnResponse(60, -8, 100, -7);

        var restored = ExposureMap.FromData(map.ToData());

        restored.Response.Should().Be(map.Response);
        restored.Predict(-2, Target).Should().Be(map.Predict(-2, Target));
    }

    [Fact]
    public void PrefersLongerExposureOverGain()
    {
        var exposure = Control("Exposure", -11, -2, -8);
        var gain = Control("Gain", 0, 255, 0);

        // 3.5 stops more light than -8 without gain: exposure as long as 30 fps allows, gain for the rest
        ExposureController.Split(-4.5, exposure, gain).Should().Be((-5, 16));

        // Within the stop and three quarters the gain is allowed to make up, the exposure stays
        ExposureController.Split(-6.5, exposure, gain).Should().Be((-8, 48));
    }

    private static WebcamControl Control(string property, int min, int max, int value)
    {
        return new WebcamControl(new WebcamSetting("CameraControl", property, value, false), min, max, 1, value, true);
    }

    /// <summary>
    /// A camera whose image brightness follows a gamma curve of the light, clipped at black and white, with a gain curve
    /// that isn't quite what the controller assumes.
    /// </summary>
    private sealed class SimulatedCamera(double faceLight, int exposure, int gain)
    {
        public const double TrueResponse = 0.6;
        private const double TrueGainStops = 7;

        // The whole frame is a bit darker than the face (a room behind a lit face)
        private const double FrameOffset = -0.7;

        public WebcamControl Exposure { get; private set; } = Control("Exposure", -11, -2, exposure);
        public WebcamControl Gain { get; private set; } = Control("Gain", 0, 255, gain);

        public double FaceBrightness => Brightness(faceLight);
        public double FrameBrightness => Brightness(faceLight + FrameOffset);

        public void Set(int exposureValue, int gainValue)
        {
            Exposure = Exposure with { Setting = Exposure.Setting with { Value = exposureValue } };
            Gain = Gain with { Setting = Gain.Setting with { Value = gainValue } };
        }

        private double Brightness(double light)
        {
            var stops = Exposure.Setting.Value + (Gain.Setting.Value / 255.0 * TrueGainStops);
            return Math.Clamp(Target * Math.Pow(2, TrueResponse * (stops + light)), 3, 255);
        }
    }

    /// <summary>
    /// The steps <c>WebcamService</c> takes each tick, with a face in view.
    /// </summary>
    private sealed class ExposureLoop(ExposureMap map)
    {
        private (double Stops, double Brightness)? _beforeStep;
        private bool _wasSettled = true;

        /// <returns>The number of ticks that wrote new settings before the face was on target and stayed.</returns>
        public int RunUntilSettled(SimulatedCamera camera, int maxTicks)
        {
            var writes = 0;
            for (var i = 0; i < maxTicks; i++)
            {
                if (!Tick(camera, hasFace: true))
                {
                    return writes;
                }

                writes++;
            }

            return writes;
        }

        /// <returns>Whether new settings were written.</returns>
        public bool Tick(SimulatedCamera camera, bool hasFace)
        {
            var face = camera.FaceBrightness;
            var measurement = new Measurement(
                hasFace ? face : camera.FrameBrightness,
                Math.Min(255, face * 1.3),
                hasFace ? new FaceBox(0.4, 0.3, 0.2, 0.3) : null,
                null,
                null,
                new FrameTones(5, 240, camera.FrameBrightness)
            );

            var brightness = ExposureController.MeteredBrightness(measurement, Target);
            var stops = ExposureMap.Stops(camera.Exposure.Setting.Value, camera.Gain.Setting.Value, camera.Gain);
            var sceneLight = ExposureMap.SceneLight(measurement.Tones.Mean, stops);
            var isMeasurable = hasFace && ExposureController.IsMeasurable(brightness);

            if (_beforeStep is { } before && isMeasurable)
            {
                _ = map.LearnResponse(before.Brightness, before.Stops, brightness, stops);
            }

            _beforeStep = null;
            var predicted = map.Predict(sceneLight, Target);
            var next = hasFace
                ? ExposureController.Next(brightness, Target, map, predicted, camera.Exposure, camera.Gain)
                : ExposureController.FromMap(predicted, camera.Exposure, camera.Gain);

            if (next is null && hasFace && _wasSettled && Math.Abs(Target - brightness) <= ExposureController.Deadband)
            {
                map.LearnScene(sceneLight, stops + map.StopsToTarget(brightness, Target), Target, DateTime.UtcNow);
            }

            if (next is not { } values)
            {
                _wasSettled = true;
                return false;
            }

            camera.Set(values.Exposure, values.Gain);
            var newStops = ExposureMap.Stops(values.Exposure, values.Gain, camera.Gain);
            _wasSettled = Math.Abs(newStops - stops) < 0.25;
            if (isMeasurable)
            {
                _beforeStep = (stops, brightness);
            }

            return true;
        }
    }
}
