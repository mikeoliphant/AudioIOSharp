namespace AudioIOSharp.Tests;

public class AudioSettingsTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "AudioIOSharpTests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(folder))
            Directory.Delete(folder, true);
    }

    class AppSettings : AudioSettings
    {
        public string? Extra { get; set; }
    }

    [Fact]
    public void RememberingKeepsTheLastConfigurationPerDriverWhateverItsCase()
    {
        var settings = new AudioSettings();

        settings.Remember(new AudioConfig { Driver = "asio", Device = "Old" });
        settings.Remember(new AudioConfig { Driver = "ASIO", Device = "New" });
        settings.Remember(new AudioConfig { Driver = "WASAPI", Device = "Default" });

        Assert.Equal("WASAPI", settings.Config.Driver);
        Assert.Equal(2, settings.ByDriver.Count);
        Assert.Equal("New", settings.For("Asio")?.Device);
        Assert.Null(settings.For("JACK"));
    }

    [Fact]
    public void ADerivedClassKeepsItsOwnInTheSameFile()
    {
        string path = Path.Combine(folder, "sub", "Audio.json");    // The folder is made

        var settings = new AppSettings { Extra = "kept" };

        settings.Remember(new AudioConfig { Driver = "WASAPI", Device = "Default", BufferSize = 480 });

        Assert.True(settings.Save(path));

        AppSettings loaded = AudioSettings.Load<AppSettings>(path);

        Assert.Equal("kept", loaded.Extra);
        Assert.Equal(480, loaded.Config.BufferSize);
        Assert.Equal("Default", loaded.For("WASAPI")?.Device);
    }

    [Fact]
    public void MissingOrUnreadableSettingsAreNewOnes()
    {
        var log = new List<string>();

        Assert.Equal(ClockDriver.Name, AudioSettings.Load(Path.Combine(folder, "None.json"), log.Add).Config.Driver);
        Assert.Empty(log);  // Not there isn't an error

        Directory.CreateDirectory(folder);

        string path = Path.Combine(folder, "Bad.json");

        File.WriteAllText(path, "{ not json");

        Assert.Equal(ClockDriver.Name, AudioSettings.Load(path, log.Add).Config.Driver);
        Assert.Single(log);
    }
}

public class AudioStatusTests
{
    static AudioState State(string driver, string? device, double rate = 0, int buffer = 0, int latency = 0, bool fallback = false, string? error = null) =>
        new(true, driver, device, (rate > 0) ? new AudioFormat(rate, buffer, [], []) : null, buffer, latency, 0, null, true, fallback, error);

    [Fact]
    public void ADeviceShowsItsRateBufferAndLatency()
    {
        List<AudioStatusItem> items = AudioStatus.Describe(State("ASIO", "Interface", 48000, 128, 256));

        Assert.Equal(["ASIO: Interface", "48 kHz", "128 samples (5.3 ms)"], items.Select(i => i.Text));
        Assert.DoesNotContain(items, i => i.Warning);
    }

    [Fact]
    public void ALongDeviceNameHasAShortText()
    {
        AudioStatusItem item = AudioStatus.Describe(State("WASAPI", "Speakers (2- Realtek(R) Audio)", 48000))[0];

        Assert.Equal("WASAPI: Speakers (...", item.ShortText);
    }

    [Fact]
    public void TheClockAloneIsNoDevice()
    {
        Assert.Equal(["No audio device"], AudioStatus.Describe(State(ClockDriver.Name, ClockDriver.DeviceName, 48000, 512)).Select(i => i.Text));
    }

    [Fact]
    public void WaitingForTheConfiguredDeviceIsAWarningFirst()
    {
        AudioState state = State(ClockDriver.Name, ClockDriver.DeviceName, 48000, 512, fallback: true, error: "It's gone.") with
        {
            Waiting = true,
            ConfiguredDriver = "ASIO",
            ConfiguredDevice = "Interface",
        };

        List<AudioStatusItem> items = AudioStatus.Describe(state);

        Assert.True(AudioStatus.HasDeviceWarning(state));
        Assert.Single(items);
        Assert.Equal("Waiting for ASIO: Interface", items[0].Text);
        Assert.True(items[0].Warning);
        Assert.StartsWith("It's gone.", items[0].ToolTip);
    }

    [Fact]
    public void UnavailableWhenNotLookingForIt()
    {
        AudioStatusItem item = AudioStatus.Describe(State(ClockDriver.Name, ClockDriver.DeviceName, fallback: true, error: "No."))[0];

        Assert.Equal(("Device unavailable", true, "No."), (item.Text, item.Warning, item.ToolTip));
    }
}
