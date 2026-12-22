namespace AudioIOSharp.Tests;

public class AudioEngineTests
{
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    static async Task Blocks(TestClient client, int count)
    {
        for (int i = 0; i < count; i++)
            Assert.True(await client.BlockRan.WaitAsync(Timeout), $"block {i + 1} of {count} didn't run");
    }

    [Fact]
    public async Task TheClockRunsTheClient()
    {
        using var engine = new AudioEngine(new AudioConfig());
        var client = new TestClient();
        await engine.Attach(client);
        await Blocks(client, 10);

        AudioState state = engine.State;
        Assert.True(state.Open);
        Assert.True(state.Running);
        Assert.Equal(ClockDriver.Name, state.Driver);
        Assert.False(state.Fallback);
        Assert.Equal(1, client.Prepared);
        Assert.Equal(ClockDriver.DefaultSampleRate, client.Format!.SampleRate);

        await engine.Detach(client);
        Assert.False(engine.State.Open);
        Assert.False(engine.State.Running);
    }

    [Fact]
    public async Task TheClockAllocatesNothingBetweenBlocks()
    {
        using var engine = new AudioEngine(new AudioConfig());
        var client = new TestClient();
        await engine.Attach(client);
        await Blocks(client, 60);
        await engine.Detach(client);
        Assert.Equal(0, client.AllocatedBetweenBlocks);
    }

    [Fact]
    public async Task TheAudioPassesThroughTheBuffers()
    {
        var fake = new FakeDriver();
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        var client = new TestClient();
        await engine.Attach(client);

        FakeStream stream = fake.Stream!;
        for (int n = 0; n < stream.Inputs[0].Length; n++)
            stream.Inputs[0][n] = n * 0.001f;
        stream.Run();

        Assert.Equal(2, stream.Outputs.Length); // the first two outputs, by default
        Assert.Equal(stream.Inputs[0], stream.Outputs[0]);
        Assert.Equal(stream.Inputs[0], stream.Outputs[1]);
    }

    [Fact]
    public async Task ADeviceThatWontOpenFallsBackToTheClock()
    {
        var fake = new FakeDriver { OpenError = "No device is connected." };
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        var logged = new List<string>();
        engine.Log += (_, message) => logged.Add(message);
        var client = new TestClient();
        await engine.Attach(client);
        await Blocks(client, 5);

        AudioState state = engine.State;
        Assert.True(state.Fallback);
        Assert.Equal(ClockDriver.Name, state.Driver);
        Assert.Equal("No device is connected.", state.Error);
        Assert.Equal("Fake", engine.Config.Driver); // still configured: it's used again once it can be opened
        Assert.Contains(logged, m => m.Contains("running on the internal clock") && m.Contains("No device is connected."));
    }

    static async Task Until(Func<bool> condition)
    {
        DateTime end = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "timed out");

            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task ADeviceFailingWhileRunningKeepsItsPlaceAndTheClockTakesOverAtTheSameRate()
    {
        var fake = new FakeDriver();
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake", SampleRate = 44100 }, [fake]);
        engine.DeviceWatchInterval = null;
        var client = new TestClient();
        await engine.Attach(client);
        FakeStream failed = fake.Stream!;
        failed.Run();
        await Blocks(client, 1);

        fake.Missing = true;
        failed.Fail("The device was unplugged.");
        await Until(() => engine.State.Driver == ClockDriver.Name);

        Assert.Equal("Fake", engine.Config.Driver); // kept: used again once it's there
        Assert.Equal(44100, engine.Config.SampleRate);
        Assert.True(failed.Closed);
        AudioState state = engine.State;
        Assert.True(state.Fallback);
        Assert.False(state.Waiting); // looking is off
        Assert.Equal("The device was unplugged.", state.Error);
        await Blocks(client, 5); // the client carries on, on the clock
        Assert.Equal(44100, client.Format!.SampleRate);
    }

    [Fact]
    public async Task ADeviceThatStoppedIsUsedAgainOnceItsBack()
    {
        var fake = new FakeDriver();
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        engine.DeviceWatchInterval = TimeSpan.FromMilliseconds(20);
        var client = new TestClient();
        await engine.Attach(client);

        fake.Missing = true;
        fake.Stream!.Fail("The device was unplugged.");
        await Until(() => engine.State.Waiting);
        await Until(() => fake.Looked >= 3); // looked at, not opened, while it's missing
        Assert.Equal(1, fake.Opened);

        fake.Missing = false;
        await Until(() => engine.State is { Open: true, Driver: "Fake" });

        Assert.Equal(2, fake.Opened);
        AudioState state = engine.State;
        Assert.False(state.Fallback);
        Assert.False(state.Waiting);
        Assert.Null(state.Error);
        fake.Stream.Run();
        await Blocks(client, 1);
    }

    [Fact]
    public async Task ADeviceMissingAtTheStartIsUsedOnceItsThere()
    {
        var fake = new FakeDriver { Missing = true };
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        engine.DeviceWatchInterval = TimeSpan.FromMilliseconds(20);
        var client = new TestClient();
        await engine.Attach(client);
        await Until(() => engine.State.Waiting);
        Assert.True(engine.State.Fallback);

        fake.Missing = false;
        await Until(() => engine.State is { Open: true, Driver: "Fake" });

        Assert.False(engine.State.Waiting);
        Assert.Equal(1, fake.Opened);
    }

    [Fact]
    public async Task NothingIsLookedAtWhenLookingIsOffOrTheDeviceIsRunning()
    {
        var fake = new FakeDriver { Missing = true };
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        engine.DeviceWatchInterval = null;
        var client = new TestClient();
        await engine.Attach(client);
        await Task.Delay(100);
        Assert.Equal(0, fake.Looked);
        Assert.False(engine.State.Waiting);

        fake.Missing = false;
        engine.DeviceWatchInterval = TimeSpan.FromMilliseconds(20);   // turned on while waiting: starts looking
        await Until(() => engine.State is { Open: true, Driver: "Fake" });

        int looked = fake.Looked;
        await Task.Delay(100);
        Assert.Equal(looked, fake.Looked); // the device runs: no more looking
    }

    [Fact]
    public async Task AStreamsMidiInputsAreLookedAfterWhileItRuns()
    {
        var fake = new FakeDriver { WatchesMidi = true };
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        engine.DeviceWatchInterval = TimeSpan.FromMilliseconds(20);
        var logged = new List<string>();
        engine.Log += (_, message) => { lock (logged) logged.Add(message); };
        var client = new TestClient();
        await engine.Attach(client);

        await Until(() => fake.Stream!.MidiRefreshed >= 3);

        Assert.False(engine.State.Waiting);   // The device runs: it's only the MIDI
        Assert.Equal(0, fake.Looked);
        lock (logged)
            Assert.Contains("The MIDI input 'Keys' is connected.", logged);

        await engine.Detach(client);
        int refreshed = fake.Stream!.MidiRefreshed;
        await Task.Delay(100);
        Assert.Equal(refreshed, fake.Stream.MidiRefreshed);   // No client: nothing looked after
    }

    [Fact]
    public async Task ANewConfigurationStopsLookingForTheOldDevice()
    {
        var fake = new FakeDriver { Missing = true };
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        engine.DeviceWatchInterval = TimeSpan.FromMilliseconds(20);
        var client = new TestClient();
        await engine.Attach(client);
        await Until(() => engine.State.Waiting);

        await engine.SetConfig(new AudioConfig { Driver = ClockDriver.Name });

        Assert.False(engine.State.Waiting);
        int looked = fake.Looked;
        await Task.Delay(100);
        Assert.Equal(looked, fake.Looked);
    }

    [Fact]
    public async Task AConfigurationTheDeviceDoesntOfferKeepsThePreviousOne()
    {
        var fake = new FakeDriver();
        using var engine = new AudioEngine(new AudioConfig { Driver = "Fake" }, [fake]);
        var client = new TestClient();
        await engine.Attach(client);
        FakeStream stream = fake.Stream!;

        var ex = await Assert.ThrowsAsync<AudioException>(() => engine.SetConfig(engine.Config with { SampleRate = 96000 }));

        Assert.Equal(AudioErrorKind.InvalidValue, ex.Kind);
        Assert.Contains("44100, 48000", ex.Message);
        Assert.Null(engine.Config.SampleRate);
        Assert.Same(stream, fake.Stream); // checked before closing: the running stream wasn't touched
        Assert.False(stream.Closed);
    }

    [Fact]
    public async Task ANewConfigurationMovesTheRunningClient()
    {
        var a = new FakeDriver("A");
        var b = new FakeDriver("B");
        using var engine = new AudioEngine(new AudioConfig { Driver = "A" }, [a, b]);
        var client = new TestClient();
        await engine.Attach(client);

        AudioConfig applied = await engine.SetConfig(new AudioConfig { Driver = "B", SampleRate = 44100, BufferSize = 128 });

        Assert.Equal("B", applied.Driver);
        Assert.Equal(FakeDriver.DeviceName, applied.Device); // filled in
        Assert.True(a.Stream!.Closed);
        Assert.Equal(2, client.Prepared);
        Assert.Equal(44100, client.Format!.SampleRate);
        Assert.Equal(128, client.Format.MaxFrames);
        b.Stream!.Run();
        await Blocks(client, 1);
    }

    [Fact]
    public async Task AResidentStreamOpensAtStartAndSwapsClientsWithoutClosing()
    {
        var jackLike = new FakeDriver("JackLike", resident: true);
        using var engine = new AudioEngine(new AudioConfig { Driver = "JackLike" }, [jackLike]);
        await engine.Start();
        Assert.Equal(1, jackLike.Opened);
        Assert.True(engine.State.Open);
        Assert.False(engine.State.Running);

        var first = new TestClient();
        await engine.Attach(first);
        jackLike.Stream!.Run();
        await Blocks(first, 1);

        var second = new TestClient();
        await engine.Attach(second);
        jackLike.Stream.Run();
        await Blocks(second, 1);
        Assert.Equal(1, first.Blocks);

        await engine.Detach(second);
        Assert.Equal(1, jackLike.Opened);
        Assert.False(jackLike.Stream.Closed);
        Assert.True(engine.State.Open);
        Assert.False(engine.State.Running);
    }

    [Fact]
    public void TheDefaultConfigurationIsTheSystemsDefaultOnWindowsAndMacOSAndTheClockElsewhere()
    {
        AudioConfig withInputs = AudioEngine.DefaultConfig(inputs: true);
        AudioConfig without = AudioEngine.DefaultConfig(inputs: false);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal((WasapiDriver.Name, WasapiDriver.DefaultDevice), (withInputs.Driver, withInputs.Device));
            Assert.Null(withInputs.Inputs);    // The device's first: Windows' default input
            Assert.Empty(without.Inputs!);     // None
        }
        else if (OperatingSystem.IsMacOS())
        {
            Assert.Equal((CoreAudioDriver.Name, CoreAudioDriver.DefaultDevice), (withInputs.Driver, withInputs.Device));
            Assert.Null(withInputs.Inputs);
            Assert.Empty(without.Inputs!);
        }
        else
        {
            Assert.Equal(ClockDriver.Name, withInputs.Driver);
            Assert.Equal(ClockDriver.Name, without.Driver);
        }
    }

    [Fact]
    public void AnUnknownDriverIsAnInvalidValue()
    {
        using var engine = new AudioEngine(new AudioConfig());
        var ex = Assert.Throws<AudioException>(() => engine.Driver("Nope"));
        Assert.Equal(AudioErrorKind.InvalidValue, ex.Kind);
    }
}
