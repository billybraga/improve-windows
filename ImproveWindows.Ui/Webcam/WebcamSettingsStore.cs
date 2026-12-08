using System.IO;
using System.Text.Json;

namespace ImproveWindows.Ui.Webcam;

internal sealed class WebcamSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    private readonly string _filePath;
    private readonly string _exposureFilePath;
    private readonly string _exposureMapFilePath;

    public WebcamSettingsStore(string? directory = null)
    {
        directory ??= AppContext.BaseDirectory;
        _filePath = Path.Combine(directory, "webcam-settings.json");
        _exposureFilePath = Path.Combine(directory, "webcam-exposure.json");
        _exposureMapFilePath = Path.Combine(directory, "webcam-exposure-map.json");
    }

    public string FilePath => _filePath;

    public List<WebcamSetting>? Load()
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        var json = File.ReadAllText(_filePath);
        return JsonSerializer.Deserialize<List<WebcamSetting>>(json);
    }

    public void Save(IReadOnlyCollection<WebcamSetting> settings)
    {
        var json = JsonSerializer.Serialize(settings, SerializerOptions);
        File.WriteAllText(_filePath, json);
    }

    public ExposureSettings LoadExposure()
    {
        if (!File.Exists(_exposureFilePath))
        {
            return ExposureSettings.Default;
        }

        var json = File.ReadAllText(_exposureFilePath);
        return JsonSerializer.Deserialize<ExposureSettings>(json) ?? ExposureSettings.Default;
    }

    public void SaveExposure(ExposureSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, SerializerOptions);
        File.WriteAllText(_exposureFilePath, json);
    }

    public string ExposureMapFilePath => _exposureMapFilePath;

    /// <summary>
    /// An empty map when nothing was learned yet, or what was saved can't be read: it's only a head start.
    /// </summary>
    public ExposureMap LoadExposureMap()
    {
        if (!File.Exists(_exposureMapFilePath))
        {
            return new ExposureMap();
        }

        try
        {
            var json = File.ReadAllText(_exposureMapFilePath);
            return ExposureMap.FromData(JsonSerializer.Deserialize<ExposureMapData>(json));
        }
        catch (JsonException)
        {
            return new ExposureMap();
        }
    }

    public void SaveExposureMap(ExposureMap map)
    {
        var json = JsonSerializer.Serialize(map.ToData(), SerializerOptions);
        File.WriteAllText(_exposureMapFilePath, json);
    }
}
