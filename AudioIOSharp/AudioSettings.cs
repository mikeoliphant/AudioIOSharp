using System.Text.Json;

namespace AudioIOSharp;

/// <summary>
/// Audio settings to keep between runs, as JSON: the configuration in use, and the last one used with each driver, so
/// choosing a driver again brings back its device, channels, rate and buffer size (<see cref="For"/> is what an
/// <see cref="AudioEngine"/>'s <c>lastUsed</c> wants). An application can derive from it to keep more of its own in
/// the same file (<see cref="Load{T}"/>).
/// </summary>
public class AudioSettings
{
    static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>The configuration in use: the one to start with next time.</summary>
    public AudioConfig Config { get; set; } = new();

    /// <summary>The configuration last used with each driver.</summary>
    public Dictionary<string, AudioConfig> ByDriver { get; set; } = new();

    /// <summary>The configuration last used with a driver, or null.</summary>
    public AudioConfig? For(string driver) =>
        ByDriver.FirstOrDefault(d => string.Equals(d.Key, driver, StringComparison.OrdinalIgnoreCase)).Value;

    /// <summary>A configuration is in use: it's the one to start with next time, and the one to come back to for its
    /// driver.</summary>
    public void Remember(AudioConfig config)
    {
        Config = config;

        foreach (string key in ByDriver.Keys.Where(k => string.Equals(k, config.Driver, StringComparison.OrdinalIgnoreCase)).ToList())
            ByDriver.Remove(key);

        ByDriver[config.Driver] = config;
    }

    /// <summary>The settings saved at a path. Without any there, or if they can't be read (<paramref name="log"/> is
    /// told why), new ones.</summary>
    public static T Load<T>(string path, Action<string>? log = null) where T : AudioSettings, new()
    {
        if (!File.Exists(path))
            return new T();

        try
        {
            return JsonSerializer.Deserialize<T>(File.ReadAllText(path), Options) ?? new T();
        }
        catch (Exception e)
        {
            log?.Invoke($"Could not read the audio settings ({Path.GetFileName(path)}), so starting from the defaults: " + e.Message);

            return new T();
        }
    }

    /// <inheritdoc cref="Load{T}"/>
    public static AudioSettings Load(string path, Action<string>? log = null) => Load<AudioSettings>(path, log);

    /// <summary>Saves the settings (with a derived class's own) at a path, making its folder if needed. Returns false,
    /// and tells <paramref name="log"/> why, if they couldn't be.</summary>
    public bool Save(string path, Action<string>? log = null)
    {
        try
        {
            string? folder = Path.GetDirectoryName(path);

            if (!string.IsNullOrEmpty(folder))
                Directory.CreateDirectory(folder);

            File.WriteAllText(path, JsonSerializer.Serialize(this, GetType(), Options));

            return true;
        }
        catch (Exception e)
        {
            log?.Invoke($"Could not save the audio settings ({Path.GetFileName(path)}): " + e.Message);

            return false;
        }
    }
}
