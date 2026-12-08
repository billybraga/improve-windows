namespace ImproveWindows.Ui.Webcam;

/// <summary>
/// What the face exposure has learned about the camera and the rooms it films, so it can go to the right exposure in one
/// or two steps instead of creeping toward it a little every second:
/// <list type="bullet">
/// <item>the camera's response: how much the image brightness moves for each stop of light, learned from each jump;</item>
/// <item>for each level of light in the scene (how bright the whole frame is, given the settings it was taken with),
/// the settings that put the face on target there. A dark frame then says right away how far to go, even before
/// a face can be found in it.</item>
/// </list>
/// Light is counted in stops (each one doubles it): Exposure is already log2 seconds, and Gain spans about
/// <see cref="GainStopsInRange"/> stops.
/// </summary>
internal sealed class ExposureMap
{
    // Gain is roughly logarithmic: the C615 doubles the brightness every ~34 of its 0-255, so about 8 stops over the range
    public const double GainStopsInRange = 8;

    // log2 of the image brightness per stop of light: a 1/2.2 gamma is 0.45, a camera's contrast curve adds a little
    public const double DefaultResponse = 0.5;
    private const double MinResponse = 0.25;
    private const double MaxResponse = 1;

    // Further off than this, one observation is a stale frame or the person moving, not the camera's response
    private const double MinObservedResponse = 0.15;
    private const double MaxObservedResponse = 1.5;
    private const double ResponseLearningRate = 0.25;

    // The scene light is computed with a fixed response, so what was learned stays comparable as the response is refined
    private const double SceneResponse = 0.5;
    private const int ReferenceTarget = 128;

    // Half stops: finer than what a lamp or a cloud changes, coarser than the noise of the measurement
    private const int BinsPerStop = 2;

    // A level of light follows its last few minutes on target, not its whole history
    private const double SceneLearningRate = 0.2;
    private const int MaxSamples = 1000;

    // How much a level counts when predicting another one: half at half a stop, a fifth at a stop
    private const double DistanceFalloff = 4;
    private const int MaxSamplesWeight = 10;

    private readonly SortedDictionary<int, ExposureMapScene> _scenes = [];

    /// <summary>
    /// log2 of the image brightness per stop of light.
    /// </summary>
    public double Response { get; private set; } = DefaultResponse;

    /// <summary>
    /// Learned since last saved.
    /// </summary>
    public bool IsDirty { get; private set; }

    public int SceneCount => _scenes.Count;

    /// <summary>
    /// The light the settings let in, in stops.
    /// </summary>
    public static double Stops(int exposure, int gain, WebcamControl gainControl)
    {
        var range = gainControl.Max - gainControl.Min;
        return exposure + (range <= 0 ? 0 : (gain - gainControl.Min) * GainStopsInRange / range);
    }

    /// <summary>
    /// How much light the scene sends, in stops, whatever the settings: a brighter frame with less exposure is the same scene.
    /// </summary>
    /// <param name="frameBrightness">Average luma (0-255) of the whole frame.</param>
    /// <param name="stops">The settings the frame was taken with.</param>
    public static double SceneLight(double frameBrightness, double stops)
    {
        return (Math.Log2(Math.Max(1, frameBrightness) / ReferenceTarget) / SceneResponse) - stops;
    }

    /// <summary>
    /// The stops that should put the face on <paramref name="target"/> in a scene this bright, null before anything was learned.
    /// </summary>
    public double? Predict(double sceneLight, int target)
    {
        double weighted = 0, weights = 0;
        foreach (var (bin, scene) in _scenes)
        {
            var distance = ((double) bin / BinsPerStop) - sceneLight;
            var weight = Math.Min(scene.Samples, MaxSamplesWeight) / (1 + (distance * distance * DistanceFalloff));
            weighted += scene.Offset * weight;
            weights += weight;
        }

        return weights <= 0 ? null : (weighted / weights) - sceneLight + TargetStops(target);
    }

    /// <summary>
    /// Remembers that <paramref name="stopsOnTarget"/> put the face on <paramref name="target"/> in a scene this bright.
    /// </summary>
    public void LearnScene(double sceneLight, double stopsOnTarget, int target, DateTime now)
    {
        // Brighter scenes need fewer stops: what stays about the same for a room is the face's offset from the scene
        var offset = stopsOnTarget + sceneLight - TargetStops(target);
        var bin = (int) Math.Round(sceneLight * BinsPerStop);

        if (_scenes.TryGetValue(bin, out var scene))
        {
            // An average of the first few, then following the latest
            var rate = Math.Max(SceneLearningRate, 1.0 / (scene.Samples + 1));
            _scenes[bin] = scene with
            {
                Offset = scene.Offset + ((offset - scene.Offset) * rate),
                Samples = Math.Min(MaxSamples, scene.Samples + 1),
                LastSeen = now,
            };
        }
        else
        {
            _scenes[bin] = new ExposureMapScene(bin, offset, 1, now);
        }

        IsDirty = true;
    }

    /// <summary>
    /// Refines the camera's response from the brightness before and after a change of settings.
    /// </summary>
    /// <returns>Whether the change said something about the response.</returns>
    public bool LearnResponse(double brightnessBefore, double stopsBefore, double brightnessAfter, double stopsAfter)
    {
        var stops = stopsAfter - stopsBefore;
        if (Math.Abs(stops) < 0.25 || brightnessBefore <= 0 || brightnessAfter <= 0)
        {
            return false;
        }

        var observed = (Math.Log2(brightnessAfter) - Math.Log2(brightnessBefore)) / stops;
        if (observed is < MinObservedResponse or > MaxObservedResponse)
        {
            return false;
        }

        Response = Math.Clamp(Response + ((observed - Response) * ResponseLearningRate), MinResponse, MaxResponse);
        IsDirty = true;
        return true;
    }

    /// <summary>
    /// How far, in stops, the face's brightness is from the target: what to add to the current stops.
    /// </summary>
    public double StopsToTarget(double brightness, int target)
    {
        return Math.Log2(target / Math.Max(1, brightness)) / Response;
    }

    public ExposureMapData ToData()
    {
        IsDirty = false;
        return new ExposureMapData(Response, _scenes.Values.ToArray());
    }

    public static ExposureMap FromData(ExposureMapData? data)
    {
        var map = new ExposureMap();
        if (data is null)
        {
            return map;
        }

        if (double.IsFinite(data.Response))
        {
            map.Response = Math.Clamp(data.Response, MinResponse, MaxResponse);
        }

        foreach (var scene in data.Scenes ?? [])
        {
            if (double.IsFinite(scene.Offset) && scene.Samples > 0)
            {
                map._scenes[scene.Bin] = scene;
            }
        }

        return map;
    }

    private double TargetStops(int target)
    {
        return Math.Log2((double) Math.Max(1, target) / ReferenceTarget) / Response;
    }
}

/// <summary>
/// The learned <see cref="ExposureMap"/>, as saved.
/// </summary>
internal sealed record ExposureMapData(double Response, IReadOnlyList<ExposureMapScene>? Scenes);

/// <param name="Bin">The scene light, in half stops.</param>
/// <param name="Offset">Stops that put the face on the reference target, plus the scene light.</param>
/// <param name="Samples">How many times this level was seen on target, capped.</param>
internal sealed record ExposureMapScene(int Bin, double Offset, int Samples, DateTime LastSeen);
