namespace AudioIOSharp;

/// <summary>Where the engine is: the stream that's open (if any), its format and latencies, and what went wrong.</summary>
/// <param name="Open">Whether a stream is open.</param>
/// <param name="Driver">The open stream's driver, or the configured one when none is open.</param>
/// <param name="Device">The open stream's device, or the configured one when none is open.</param>
/// <param name="Format">The open stream's format.</param>
/// <param name="BufferSize">The open stream's buffer size.</param>
/// <param name="InputLatency">The open stream's input latency, in samples.</param>
/// <param name="OutputLatency">The open stream's output latency, in samples.</param>
/// <param name="Connections">JACK: the stream's ports and what each is connected to now.</param>
/// <param name="Running">Whether a client is running (a resident stream stays open without one).</param>
/// <param name="Fallback">Running on the internal clock, although another driver is configured: its device couldn't be
/// opened.</param>
/// <param name="Error">Why the configured device isn't the one running, or why it stopped.</param>
public record AudioState(
    bool Open,
    string Driver,
    string? Device,
    AudioFormat? Format,
    int BufferSize,
    int InputLatency,
    int OutputLatency,
    IReadOnlyList<PortConnection>? Connections,
    bool Running,
    bool Fallback,
    string? Error)
{
    /// <summary>The open stream's MIDI inputs that weren't opened, and why (not there, or in use by another program).</summary>
    public IReadOnlyList<string> MidiErrors { get; init; } = Array.Empty<string>();

    /// <summary>Running on the internal clock (<see cref="Fallback"/>) while the configured device is looked for, to move
    /// to it once it's there (<see cref="AudioEngine.DeviceWatchInterval"/>).</summary>
    public bool Waiting { get; init; }

    /// <summary>The configured driver: the one that should be running (with <see cref="Fallback"/>, it isn't).</summary>
    public string ConfiguredDriver { get; init; } = "";

    /// <summary>The configured device, or null for the driver's first.</summary>
    public string? ConfiguredDevice { get; init; }
}

public enum AudioLogLevel
{
    Info,
    Warning,
    Error,
}

/// <summary>
/// Runs one client at a time on the configured audio device, and keeps it running whatever the device does:
/// <list type="bullet">
/// <item>The device opens when a client attaches and closes when it detaches, so an idle application doesn't hold an
/// ASIO driver another program wants. A driver whose stream stays open (JACK's) opens at <see cref="Start"/> instead, so
/// its ports are in the graph from the start, and clients swap in and out of it.</item>
/// <item>If the configured device can't be opened, the client runs on the internal clock instead
/// (<see cref="AudioState.Fallback"/>), and the state says why.</item>
/// <item>If the device stops while a client runs (unplugged, say), the client carries on on the clock, at the same rate.
/// The configuration keeps the device.</item>
/// <item>While the client runs on the clock in place of the configured device, that device (and no other) is looked
/// for every <see cref="DeviceWatchInterval"/>, and the client moves to it once it's there
/// (<see cref="AudioState.Waiting"/>).</item>
/// <item>A new configuration is checked against its device before the running one closes; if it can't be used, the
/// previous one comes back.</item>
/// </list>
/// Saving configurations is the application's: it gives the engine the configuration last used with each driver
/// (<c>lastUsed</c>), and saves what <see cref="SetConfig"/> returns.
/// </summary>
public class AudioEngine : IDisposable
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ClockDriver clock = new();
    private readonly List<AudioDriver> drivers;
    private readonly Func<string, AudioConfig?> lastUsed;

    // Guarded by gate.
    private AudioConfig config;
    private AudioStream? stream;
    private IAudioClient? client;
    private string? error;
    private CancellationTokenSource? watch;   // Looking for the configured device: the running watch, if any.

    private long watchTicks = TimeSpan.FromSeconds(2).Ticks;   // DeviceWatchInterval; 0 when off.

    /// <param name="initial">The configuration to start with.</param>
    /// <param name="devices">The drivers besides the internal clock, which the engine always has (see
    /// <see cref="PlatformDrivers"/>).</param>
    /// <param name="lastUsed">The configuration last used with a driver, or null for its defaults.</param>
    public AudioEngine(AudioConfig initial, IEnumerable<AudioDriver>? devices = null, Func<string, AudioConfig?>? lastUsed = null)
    {
        config = initial;
        drivers = new List<AudioDriver> { clock };
        drivers.AddRange(devices ?? Array.Empty<AudioDriver>());
        this.lastUsed = lastUsed ?? (_ => null);
    }

    /// <summary>The drivers this platform has: ASIO and WASAPI on Windows, ALSA on Linux, Core Audio on macOS, and JACK where it's
    /// installed (its client named <paramref name="jackClientName"/> in the graph).</summary>
    public static IReadOnlyList<AudioDriver> PlatformDrivers(string jackClientName)
    {
        var list = new List<AudioDriver>();
        if (OperatingSystem.IsWindows())
        {
            list.Add(new AsioDriver());
            list.Add(new WasapiDriver());
        }
        if (OperatingSystem.IsLinux() && AlsaDriver.IsAvailable)
            list.Add(new AlsaDriver());
        if (OperatingSystem.IsMacOS())
            list.Add(new CoreAudioDriver());
        if (JackDriver.IsAvailable)
            list.Add(new JackDriver(jackClientName));
        return list;
    }

    /// <summary>
    /// The configuration to start with when the user hasn't chosen one: on Windows, WASAPI's
    /// <see cref="WasapiDriver.DefaultDevice"/> (every Windows PC has it, it follows the user's output, and it's shared
    /// with other programs), its first input only when <paramref name="inputs"/> is true (Windows' default input, whose
    /// opening shows that a program uses the microphone); on macOS, Core Audio's <see cref="CoreAudioDriver.DefaultDevice"/>,
    /// likewise; elsewhere, the internal clock (an ALSA card may be a sound
    /// server's, and JACK needs a running server, so neither is safe to assume).
    /// </summary>
    public static AudioConfig DefaultConfig(bool inputs)
    {
        if (OperatingSystem.IsWindows())
        {
            return new AudioConfig
            {
                Driver = WasapiDriver.Name,
                Device = WasapiDriver.DefaultDevice,
                Inputs = inputs ? null : Array.Empty<string>(),
            };
        }

        if (OperatingSystem.IsMacOS())
        {
            return new AudioConfig
            {
                Driver = CoreAudioDriver.Name,
                Device = CoreAudioDriver.DefaultDevice,
                Inputs = inputs ? null : Array.Empty<string>(),
            };
        }

        return new AudioConfig();
    }

    /// <summary>Raised when the state changes: a stream opening, closing, failing or changing its format, latencies or
    /// connections; a client attaching or detaching. Not on the audio thread.</summary>
    public event Action? StateChanged;

    /// <summary>What the engine has to say: devices that couldn't be opened or failed, and how it carried on.</summary>
    public event Action<AudioLogLevel, string>? Log;

    /// <summary>The drivers, the internal clock first.</summary>
    public IReadOnlyList<AudioDriver> Drivers => drivers;

    public AudioDriver Driver(string name) =>
        drivers.FirstOrDefault(d => string.Equals(d.DriverName, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new AudioException(AudioErrorKind.InvalidValue, $"There's no audio driver '{name}'. The drivers are: {string.Join(", ", drivers.Select(d => d.DriverName))}.");

    /// <summary>The client running on the device, if any.</summary>
    public IAudioClient? Client => client;

    public AudioConfig Config => config;

    /// <summary>
    /// How often the configured device and MIDI inputs are looked after; null to not look. Only what's configured is
    /// looked at:
    /// <list type="bullet">
    /// <item>The device, while the client runs on the internal clock in its place (it couldn't be opened, or it
    /// stopped): for ASIO, only its driver is loaded.</item>
    /// <item>The system's MIDI inputs (not JACK's, which connect as their ports come), while the configuration has any:
    /// the system's list of names is read, the configured ones that have come are opened, and the ones that went from
    /// it (switched off, unplugged) are dropped, all without stopping the audio. An input switched off and on again
    /// between two looks isn't noticed.</item>
    /// </list>
    /// Two seconds by default.
    /// </summary>
    public TimeSpan? DeviceWatchInterval
    {
        get
        {
            long ticks = Volatile.Read(ref watchTicks);

            return ticks > 0 ? TimeSpan.FromTicks(ticks) : null;
        }
        set
        {
            if (value is TimeSpan interval && interval <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(value), "The interval must be positive, or null to not look.");

            Volatile.Write(ref watchTicks, value?.Ticks ?? 0);

            _ = Task.Run(async () =>
            {
                await gate.WaitAsync();
                try
                {
                    StopWatchLocked();
                    WatchLocked();
                }
                finally
                {
                    gate.Release();
                }

                RaiseStateChanged();
            });
        }
    }

    /// <summary>The configuration last used with a driver (from the application), or the driver's defaults.</summary>
    public AudioConfig ConfigFor(string driver) =>
        lastUsed(driver) is AudioConfig last ? last with { Driver = driver } : new AudioConfig { Driver = driver };

    /// <summary>Opens a stream that stays open (JACK's) when it's the configured driver, so its ports are in the graph
    /// from the start. Other drivers open when a client attaches.</summary>
    public async Task Start()
    {
        await gate.WaitAsync();
        try
        {
            if (stream == null && client == null)
                await OpenLocked();
        }
        finally
        {
            gate.Release();
        }
        RaiseStateChanged();
    }

    // ---- Clients ----

    /// <summary>Runs <paramref name="newClient"/> on the device, preparing it and starting it, falling back to the
    /// internal clock if the device can't be opened. Any other client is detached first. A stream that stays open
    /// (JACK's) takes the client in; any other opens for it.</summary>
    public async Task Attach(IAudioClient newClient)
    {
        await gate.WaitAsync();
        try
        {
            if (client != null)
                await DetachLocked();
            client = newClient;
            if (stream != null && stream.Resident && stream.Driver == config.Driver)
                stream.SetClient(newClient);
            else
            {
                await CloseStreamLocked();
                await OpenLocked();
            }
        }
        finally
        {
            gate.Release();
        }
        RaiseStateChanged();
    }

    public async Task Detach(IAudioClient oldClient)
    {
        await gate.WaitAsync();
        try
        {
            if (client != oldClient)
                return;
            await DetachLocked();
        }
        finally
        {
            gate.Release();
        }
        RaiseStateChanged();
    }

    // The client stops running: a resident stream carries on in silence; any other closes.
    private async Task DetachLocked()
    {
        StopWatchLocked();

        client = null;
        if (stream != null && stream.Resident)
            stream.SetClient(null);
        else
            await CloseStreamLocked();
    }

    /// <summary>The running client's latency changed (a rebuild): drivers that report it pass it on.</summary>
    public void LatencyChanged(IAudioClient changed)
    {
        if (client == changed)
            stream?.LatencyChanged(changed.Latency);
    }

    // Opens the configured device for the client; with no client, only a driver that keeps its stream open does.
    private async Task OpenLocked()
    {
        error = null;
        AudioDriver? driver = drivers.FirstOrDefault(d => string.Equals(d.DriverName, config.Driver, StringComparison.OrdinalIgnoreCase));
        if (client == null)
        {
            if (driver?.KeepsOpen != true)
                return;
            try
            {
                stream = await driver.Open(config, null);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Write(AudioLogLevel.Info, $"Couldn't open {Describe(config)}: {ex.Message}");
                return;
            }
        }
        else
        {
            try
            {
                stream = await Driver(config.Driver).Open(config, client);
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Write(AudioLogLevel.Warning, $"Couldn't open {Describe(config)}, so running on the internal clock: {ex.Message}");
                stream = await clock.Open(config, client);
            }
        }
        stream.Failed += OnFailed;
        stream.Changed += OnChanged;

        foreach (string midiError in stream.MidiErrors)
            Write(AudioLogLevel.Warning, midiError);

        WatchLocked();
    }

    private async Task CloseStreamLocked()
    {
        AudioStream? s = stream;
        stream = null;
        if (s != null)
        {
            s.Failed -= OnFailed;
            s.Changed -= OnChanged;
            await s.Close();
        }
    }

    // The device stopped on its own (unplugged, say). With a client running, it carries on on the internal clock, at the
    // same rate; the configuration keeps the device, which is looked for until it's back. With no client, the stream
    // just closes.
    private void OnFailed(AudioStream failed, string message) => _ = Task.Run(async () =>
    {
        await gate.WaitAsync();
        try
        {
            if (stream != failed)
                return;
            if (client == null)
            {
                Write(AudioLogLevel.Warning, message);
                error = message;
                await CloseStreamLocked();
                return;
            }
            string until = DeviceWatchInterval != null ? "until it's back" : "until it's chosen again";
            Write(AudioLogLevel.Error, $"{message} Running on the internal clock {until}; the audio carries on.");

            failed.Failed -= OnFailed;
            failed.Changed -= OnChanged;
            stream = null;

            try { await failed.Close(); }
            catch (Exception ex) { Write(AudioLogLevel.Warning, $"Closing the failed device: {ex.Message}"); }

            stream = await clock.Open(config with { SampleRate = (int)failed.Format.SampleRate }, client);
            stream.Failed += OnFailed;
            stream.Changed += OnChanged;
            error = message;

            WatchLocked();
        }
        catch (Exception ex)
        {
            Write(AudioLogLevel.Error, $"Couldn't recover from the device failing: {ex.Message}");
        }
        finally
        {
            gate.Release();
        }
        RaiseStateChanged();
    });

    private void OnChanged(AudioStream changed) => RaiseStateChanged();

    // ---- Waiting for the configured device ----

    // Whether the client runs on the clock in place of the configured device.
    private bool WaitingLocked =>
        client != null && stream != null && !string.Equals(stream.Driver, config.Driver, StringComparison.OrdinalIgnoreCase);

    // Whether there's something to look after: the configured device, or the system MIDI inputs a client's stream has
    // configured (to open the ones that come, and drop the ones that go; the ones that are open are looked at too, since
    // a device switched off only shows by going from the system's list).
    private bool NeedsWatchLocked =>
        WaitingLocked || (client != null && stream?.WatchesMidi == true);

    // Starts looking after the configured device and MIDI inputs, when there's something to look after and looking is on.
    private void WatchLocked()
    {
        if (watch != null || Volatile.Read(ref watchTicks) <= 0 || !NeedsWatchLocked)
            return;

        watch = new CancellationTokenSource();

        _ = Watch(watch);
    }

    private void StopWatchLocked()
    {
        watch?.Cancel();
        watch = null;
    }

    // Every interval: brings the stream's MIDI inputs up to date with the system's, and looks at the configured device,
    // moving the client to it once it answers. Ends when there's nothing left to look after, or when the watch is
    // stopped (a new configuration, the client detaching, looking turned off).
    private async Task Watch(CancellationTokenSource self)
    {
        while (true)
        {
            long ticks = Volatile.Read(ref watchTicks);
            if (ticks <= 0)
                return;

            try
            {
                await Task.Delay(TimeSpan.FromTicks(ticks), self.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            bool changed = false;
            bool done = false;

            await gate.WaitAsync();
            try
            {
                if (watch != self)
                    return;

                if (stream?.WatchesMidi == true)
                {
                    foreach (string change in stream.RefreshMidi())
                    {
                        Write(AudioLogLevel.Info, change);

                        changed = true;
                    }
                }

                if (WaitingLocked)
                    changed |= await TryDeviceLocked();

                if (!NeedsWatchLocked)
                {
                    watch = null;
                    done = true;
                }
            }
            catch (Exception ex)
            {
                Write(AudioLogLevel.Warning, $"Looking for {Describe(config)}: {ex.Message}");
            }
            finally
            {
                gate.Release();
            }

            if (changed)
                RaiseStateChanged();

            if (done)
                return;
        }
    }

    // Looks at the configured device (for ASIO, loading that driver alone), and only if it answers moves the client to
    // it from the clock. Returns whether the client runs on it now.
    private async Task<bool> TryDeviceLocked()
    {
        AudioDriver? driver = drivers.FirstOrDefault(d => string.Equals(d.DriverName, config.Driver, StringComparison.OrdinalIgnoreCase));
        if (driver == null)
            return false;

        string? device = config.Device ?? (await driver.Devices()).FirstOrDefault();
        if (device == null)
            return false;

        try
        {
            await driver.Info(device);
        }
        catch (Exception)
        {
            return false;   // Still not there.
        }

        await CloseStreamLocked();
        await OpenLocked();     // Back on the clock if it still can't be opened (logged).

        if (WaitingLocked)
            return false;

        Write(AudioLogLevel.Info, $"Back on {Describe(config)}: it's there again.");

        return true;
    }

    // ---- State ----

    public AudioState State
    {
        get
        {
            AudioStream? s = stream;
            AudioConfig c = config;
            return s != null
                ? new AudioState(true, s.Driver, s.Device, s.Format, s.BufferSize, s.InputLatency, s.OutputLatency,
                    s.Connections(), client != null, s.Driver != c.Driver, error)
                {
                    MidiErrors = s.MidiErrors,
                    Waiting = (watch != null) && !string.Equals(s.Driver, c.Driver, StringComparison.OrdinalIgnoreCase),
                    ConfiguredDriver = c.Driver,
                    ConfiguredDevice = c.Device,
                }
                : new AudioState(false, c.Driver, c.Device, null, 0, 0, 0, null, client != null, false, error)
                {
                    ConfiguredDriver = c.Driver,
                    ConfiguredDevice = c.Device,
                };
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke();

    private void Write(AudioLogLevel level, string message) => Log?.Invoke(level, message);

    private static string Describe(AudioConfig c) => c.Device != null ? $"the {c.Driver} device '{c.Device}'" : $"the first {c.Driver} device";

    // ---- Configuration ----

    /// <summary>
    /// Checks a configuration against its device and moves to it: a running client carries on on the new device, and a
    /// stream that stays open (JACK's) reopens with it, or closes for another driver. A null device means the driver's
    /// first. If the new configuration can't be used, the previous one is kept (and reopened) and the exception says
    /// why. Returns the configuration now in use, with its device filled in, for the application to save.
    /// </summary>
    public async Task<AudioConfig> SetConfig(AudioConfig next)
    {
        await gate.WaitAsync();
        try
        {
            StopWatchLocked();  // The configuration that's opened next starts its own, if it needs one.

            AudioDriver driver = Driver(next.Driver);
            string device = next.Device ?? (await driver.Devices()).FirstOrDefault()
                ?? throw new AudioException(AudioErrorKind.NotFound, $"There are no {driver.DriverName} devices.");
            next = next with { Driver = driver.DriverName, Device = device };
            if (client == null)
            {
                config = next.Checked(await driver.Info(device));
                await CloseStreamLocked();
                await OpenLocked();
            }
            else
            {
                AudioDeviceInfo? info = null;
                try
                {
                    // The running device, or one the running one doesn't stop us looking at: check before closing it.
                    info = await driver.Info(device);
                    next = next.Checked(info);
                }
                catch (AudioException ex) when (ex.Kind == AudioErrorKind.Busy)
                {
                    // Another ASIO driver is running: it has to close before this one can be looked at.
                }
                AudioConfig previous = config;
                await CloseStreamLocked();
                try
                {
                    if (info == null)
                        next = next.Checked(await driver.Info(device));
                    config = next;
                }
                catch
                {
                    config = previous;
                    await OpenLocked();
                    throw;
                }
                await OpenLocked();
            }
            return config;
        }
        finally
        {
            gate.Release();
            RaiseStateChanged();
        }
    }

    /// <summary>Shows a device's own settings (ASIO's control panel): the running device's, unless another is named.</summary>
    public async Task ShowControlPanel(string? driverName = null, string? device = null)
    {
        AudioDriver driver = Driver(driverName ?? config.Driver);
        string name = device ?? stream?.Device ?? config.Device ?? (await driver.Devices()).FirstOrDefault()
            ?? throw new AudioException(AudioErrorKind.NotFound, $"There are no {driver.DriverName} devices.");
        await driver.ShowControlPanel(name);
    }

    public void Dispose()
    {
        gate.Wait();
        try
        {
            StopWatchLocked();

            client = null;
            CloseStreamLocked().Wait(TimeSpan.FromSeconds(5));
        }
        finally
        {
            gate.Release();
        }
        foreach (AudioDriver driver in drivers)
            (driver as IDisposable)?.Dispose();
        GC.SuppressFinalize(this);
    }
}
