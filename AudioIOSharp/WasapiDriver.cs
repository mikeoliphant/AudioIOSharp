using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AudioIOSharp;

/// <summary>
/// Windows' own audio devices, through WASAPI in shared mode (NAudio's Core Audio wrappers): the ones every Windows PC
/// has, shared with other programs, at the rate Windows runs them at.
/// <list type="bullet">
/// <item>A device is an output endpoint, by name, or <see cref="DefaultDevice"/>: whatever Windows' default output is,
/// followed as it changes (Windows moves the stream: automatic stream routing).</item>
/// <item>Inputs come from one input endpoint, which can be any: its channels are offered under its name, and
/// <see cref="DefaultInput"/>'s follow Windows' default input. It has a clock of its own: its audio goes through a
/// <see cref="CaptureRing"/>, which adds a little latency and keeps the two in step.</item>
/// <item>The output drives the stream: a thread of its own (in MMCSS's "Pro Audio" class) wakes on WASAPI's event and
/// runs a block for the room in the output's buffer. The block sizes offered are the engine's periods (Windows 10's
/// low-latency ones where the driver has them).</item>
/// <item>The format is 32-bit float at Windows' rate for the output; Windows converts to and from the endpoints' own.</item>
/// </list>
/// MIDI comes from the system's inputs, as with ASIO.
/// </summary>
[SupportedOSPlatform("windows")]
public class WasapiDriver : AudioDriver
{
    public const string Name = "WASAPI";

    /// <summary>The device that follows Windows' default output.</summary>
    public const string DefaultDevice = "Default";

    /// <summary>The name the inputs of Windows' default input go by (followed as it changes).</summary>
    public const string DefaultInput = "Default input";

    private const long CaptureBufferDuration = 1_000_000;   // 100 ms, in 100 ns units: room for uneven packets.

    public override string DriverName => Name;

    public override Task<IReadOnlyList<string>> Devices() => Task.Run<IReadOnlyList<string>>(() =>
    {
        using var enumerator = new MMDeviceEnumerator();

        var names = new List<string> { DefaultDevice };

        names.AddRange(Endpoints(enumerator, DataFlow.Render).Select(e => e.Name));

        return names;
    });

    public override Task<AudioDeviceInfo> Info(string device) => Task.Run(() => Look(device).Info);

    public override Task<AudioStream> Open(AudioConfig config, IAudioClient? client) => Task.Run<AudioStream>(() =>
    {
        ArgumentNullException.ThrowIfNull(client);

        Layout layout = Look(config.Device ?? DefaultDevice);

        config = config.Checked(layout.Info);

        var (inputs, outputs) = config.Channels(layout.Info);

        // The inputs chosen, as (input endpoint, its channel): all from one endpoint.
        var chosen = inputs.Select(i => layout.Inputs[i]).ToArray();
        var endpoints = chosen.Select(c => c.Endpoint).Distinct().ToList();

        if (endpoints.Count > 1)
            throw new AudioException(AudioErrorKind.InvalidValue, "WASAPI inputs must all come from one input device.");

        string? capture = endpoints.FirstOrDefault();

        return new WasapiStream(layout.Info, config.Device!, outputs, layout.Info.Outputs.Count, capture,
            chosen.Select(c => c.Channel).ToArray(), inputs.Select(i => layout.Info.Inputs[i]).ToArray(),
            outputs.Select(o => layout.Info.Outputs[o]).ToArray(), config, client);
    });

    // ---- Looking at the endpoints ----------------------------------------------------------------------------------

    private record Endpoint(string Name, string Id);

    // An input channel: its endpoint (its name, or DefaultInput) and its channel there.
    private record InputChannel(string Endpoint, int Channel);

    private record Layout(AudioDeviceInfo Info, IReadOnlyList<InputChannel> Inputs);

    // The active endpoints of a direction, by their names, made unique.
    private static List<Endpoint> Endpoints(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        var endpoints = new List<Endpoint>();

        foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
            {
                string name = device.FriendlyName.Trim();
                string unique = name;

                for (int n = 2; endpoints.Any(e => SameName(e.Name, unique)); n++)
                    unique = $"{name} ({n})";

                endpoints.Add(new Endpoint(unique, device.ID));
            }
        }

        return endpoints;
    }

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // An endpoint's client: the default one through automatic stream routing (it follows the default), or a named one.
    private static AudioClient Activate(MMDeviceEnumerator enumerator, DataFlow flow, string name, bool isDefault)
    {
        if (isDefault)
        {
            if (!enumerator.HasDefaultAudioEndpoint(flow, Role.Multimedia))
                throw new AudioException(AudioErrorKind.Unavailable, flow == DataFlow.Render ? "Windows has no audio output." : "Windows has no audio input.");

            return AudioClient.ActivateDefaultDeviceAsync(flow).GetAwaiter().GetResult();
        }

        Endpoint endpoint = Endpoints(enumerator, flow).FirstOrDefault(e => SameName(e.Name, name))
            ?? throw new AudioException(AudioErrorKind.NotFound, $"There's no WASAPI {(flow == DataFlow.Render ? "output" : "input")} '{name}'.");

        using MMDevice device = enumerator.GetDevice(endpoint.Id);

        return device.CreateAudioClient();
    }

    // What a device offers: the output's channels, rate and block sizes, and every input endpoint's channels.
    private static Layout Look(string device)
    {
        using var enumerator = new MMDeviceEnumerator();

        bool isDefault = SameName(device, DefaultDevice);
        string name = isDefault ? DefaultDevice : Endpoints(enumerator, DataFlow.Render).FirstOrDefault(e => SameName(e.Name, device))?.Name
            ?? throw new AudioException(AudioErrorKind.NotFound, $"There's no WASAPI output '{device}'.");

        int rate, channels, defaultSize;
        IReadOnlyList<int> sizes;

        using (AudioClient output = Activate(enumerator, DataFlow.Render, name, isDefault))
        {
            WaveFormat mix = output.MixFormat;

            rate = mix.SampleRate;
            channels = mix.Channels;

            (sizes, defaultSize) = BlockSizes(output, rate);
        }

        var inputNames = new List<string>();
        var inputs = new List<InputChannel>();

        void AddInputs(string endpoint, int count)
        {
            for (int c = 0; c < count; c++)
            {
                inputNames.Add($"{endpoint} {c + 1}");
                inputs.Add(new InputChannel(endpoint, c));
            }
        }

        if (enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia))
        {
            using MMDevice input = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
            using AudioClient client = input.CreateAudioClient();

            AddInputs(DefaultInput, client.MixFormat.Channels);
        }

        foreach (Endpoint endpoint in Endpoints(enumerator, DataFlow.Capture))
        {
            try
            {
                using MMDevice input = enumerator.GetDevice(endpoint.Id);
                using AudioClient client = input.CreateAudioClient();

                AddInputs(endpoint.Name, client.MixFormat.Channels);
            }
            catch (Exception)
            {
                // An input that won't say: left out.
            }
        }

        var info = new AudioDeviceInfo(
            name,
            inputNames,
            Enumerable.Range(1, channels).Select(c => $"Out {c}").ToList(),
            new[] { rate },
            sizes,
            rate,
            defaultSize,
            ControlPanel: false)
        {
            MidiInputs = SystemMidi.Inputs(),
        };

        return new Layout(info, inputs);
    }

    // 32-bit float at a rate, with the endpoint's channels and speaker layout (from its mix format). Always
    // WAVEFORMATEXTENSIBLE: a plain WAVEFORMATEX with more than two channels (a 5.1 output) is refused (E_INVALIDARG).
    private static WaveFormat FloatFormat(WaveFormat mix, int rate)
    {
        int mask = (mix is WaveFormatExtensible extensible) ? extensible.ChannelMask : 0;

        return new WaveFormatExtensible(rate, 32, mix.Channels, true, 32, mask);
    }

    // The block sizes an output takes: the engine's periods, from Windows 10's low-latency range where the driver has
    // one (IAudioClient3), or else its default period alone.
    private static (IReadOnlyList<int> Sizes, int Default) BlockSizes(AudioClient client, int rate)
    {
        int standard = (int)Math.Round(client.DefaultDevicePeriod * (double)rate / 10_000_000);

        if (client.SupportsAudioClient3)
        {
            try
            {
                AudioClientPeriodInfo periods = client.GetSharedModeEnginePeriod(FloatFormat(client.MixFormat, rate));

                int fundamental = (int)periods.FundamentalPeriodInFrames;
                int min = (int)periods.MinPeriodInFrames;
                int max = (int)periods.MaxPeriodInFrames;
                int preferred = (int)periods.DefaultPeriodInFrames;

                if ((fundamental > 0) && (min > 0) && (max >= min))
                    return (AsioDriver.BufferSizes(min, max, preferred, fundamental), preferred);
            }
            catch (Exception)
            {
                // The driver has no low-latency range: its default period.
            }
        }

        return (new[] { standard }, standard);
    }

    // ---- The stream -------------------------------------------------------------------------------------------------

    private class WasapiStream : AudioStream
    {
        private const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);

        private readonly IAudioClient client;
        private readonly AudioClient output;
        private readonly AudioRenderClient render;
        private readonly AudioClient? input;
        private readonly AudioCaptureClient? capture;
        private readonly int renderChannels, captureChannels;
        private readonly int[] outputOf;       // Per render channel: the client's output feeding it, or -1.
        private readonly int[] captureMap;     // Per client input: its channel in the capture endpoint's frames.
        private readonly CaptureRing? ring;
        private readonly TimedMidiInputs midi;
        private readonly StreamBuffers buffers;
        private readonly AudioFormat format;
        private readonly int blockSize;
        private readonly long budget;          // Stopwatch ticks a block may take before it counts as an overrun.
        private readonly nint wake;            // WASAPI's event: room in the output's buffer.
        private readonly Thread thread;
        private volatile bool stopping;
        private bool closed;
        private int xruns;

        public WasapiStream(AudioDeviceInfo info, string device, int[] outputs, int deviceOutputs, string? captureEndpoint,
            int[] captureChannelsChosen, string[] inputNames, string[] outputNames, AudioConfig config, IAudioClient client)
        {
            this.client = client;
            Device = device;

            int rate = info.DefaultSampleRate;

            renderChannels = deviceOutputs;
            outputOf = Enumerable.Repeat(-1, renderChannels).ToArray();

            for (int o = 0; o < outputs.Length; o++)
                outputOf[outputs[o]] = o;

            var flags = AudioClientStreamFlags.EventCallback | AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality;

            using var enumerator = new MMDeviceEnumerator();

            bool isDefault = SameName(device, DefaultDevice);

            output = Activate(enumerator, DataFlow.Render, device, isDefault);

            try
            {
                WaveFormat mix = output.MixFormat;

                if (mix.Channels != renderChannels)
                    throw new AudioException(AudioErrorKind.Unavailable, $"The WASAPI device '{device}' changed its channels: look at it again.");

                WaveFormat renderFormat = FloatFormat(mix, rate);

                // A block size other than the engine's default needs Windows 10's low-latency shared streams.
                if ((config.BufferSize is int size) && (size != info.DefaultBufferSize) && output.SupportsAudioClient3)
                {
                    output.InitializeSharedAudioStream(flags, (uint)size, renderFormat, Guid.Empty);

                    blockSize = size;
                }
                else
                {
                    output.Initialize(AudioClientShareMode.Shared, flags, 0, 0, renderFormat, Guid.Empty);

                    blockSize = info.DefaultBufferSize;
                }

                wake = CreateEventW(0, false, false, null);

                if (wake == 0)
                    throw new AudioException(AudioErrorKind.Unavailable, "Couldn't make the WASAPI output's event.");

                output.SetEventHandle(wake);

                render = output.AudioRenderClient;

                int capacity = output.BufferSize;

                if (captureEndpoint != null)
                {
                    input = Activate(enumerator, DataFlow.Capture, captureEndpoint, SameName(captureEndpoint, DefaultInput));

                    WaveFormat captureMix = input.MixFormat;

                    captureChannels = captureMix.Channels;

                    if (captureChannelsChosen.Any(c => c >= captureChannels))
                        throw new AudioException(AudioErrorKind.Unavailable, $"The WASAPI input '{captureEndpoint}' changed its channels: look at it again.");

                    input.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.AutoConvertPcm | AudioClientStreamFlags.SrcDefaultQuality,
                        CaptureBufferDuration, 0, FloatFormat(captureMix, rate), Guid.Empty);

                    capture = input.AudioCaptureClient;
                    captureMap = captureChannelsChosen;

                    // Captured audio comes in the engine's packets (10 ms, often): a packet and a block in hand, and
                    // drift of another packet before it slips.
                    int packet = Math.Max(rate / 100, blockSize);

                    ring = new CaptureRing(captureMap.Length, packet + blockSize, packet);
                }
                else
                {
                    captureMap = Array.Empty<int>();
                }

                midi = new TimedMidiInputs(config);

                format = new AudioFormat(rate, capacity, inputNames, outputNames) { MidiInputs = midi.Names };
                buffers = new StreamBuffers(format);
                budget = (long)(Stopwatch.Frequency * blockSize / (double)rate);

                client.Prepare(format);

                // Silence in the output's buffer to start from.
                render.GetBuffer(capacity);
                render.ReleaseBuffer(capacity, AudioClientBufferFlags.Silent);

                input?.Start();
                output.Start();
            }
            catch
            {
                Release();

                throw;
            }

            thread = new Thread(Run) { IsBackground = true, Name = "WASAPI audio", Priority = ThreadPriority.Highest };
            thread.Start();
        }

        public override string Driver => Name;
        public override string Device { get; }
        public override AudioFormat Format => format;
        public override int BufferSize => blockSize;
        public override int InputLatency => ring?.Target ?? 0;
        public override int OutputLatency => format.MaxFrames;
        public override IReadOnlyList<string> MidiErrors => midi.Errors;

        public override bool WatchesMidi => midi.Count > 0;

        public override IReadOnlyList<string> RefreshMidi() => midi.Refresh();

        // The audio thread: a block for each wake-up, as much as there's room for in the output's buffer.
        private unsafe void Run()
        {
            uint task = 0;
            nint mmcss = AvSetMmThreadCharacteristicsW("Pro Audio", ref task);

            try
            {
                while (!stopping)
                {
                    uint woken = WaitForSingleObject(wake, 2000);

                    if (stopping)
                        break;

                    if (woken != 0)
                        continue;   // No event for two seconds: the device stalled (it may come back).

                    int frames = format.MaxFrames - output.CurrentPadding;

                    if (frames <= 0)
                        continue;

                    if (capture != null)
                        Capture();

                    if ((ring != null) && ring.Read(buffers.Inputs, frames))
                        Interlocked.Increment(ref xruns);

                    midi.Fill(buffers.Midi, frames, format.SampleRate);

                    long began = Stopwatch.GetTimestamp();
                    bool ran = true;

                    try
                    {
                        client.Process(buffers.Buffers(frames, xruns: Interlocked.Exchange(ref xruns, 0)));
                    }
                    catch (Exception)
                    {
                        // The client reports its own failures; never let one end the stream.
                        ran = false;
                    }

                    if (Stopwatch.GetTimestamp() - began > budget)
                        Interlocked.Increment(ref xruns);

                    float* to = (float*)render.GetBuffer(frames);

                    if (ran)
                        Interleave(to, frames);

                    render.ReleaseBuffer(frames, ran ? AudioClientBufferFlags.None : AudioClientBufferFlags.Silent);
                }
            }
            catch (COMException ex)
            {
                if (!stopping)
                {
                    OnFailed(ex.HResult == AudclntEDeviceInvalidated
                        ? $"The WASAPI device '{Device}' went away."
                        : $"The WASAPI device '{Device}' stopped: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                if (!stopping)
                    OnFailed($"The WASAPI device '{Device}' stopped: {ex.Message}");
            }
            finally
            {
                if (mmcss != 0)
                    AvRevertMmThreadCharacteristics(mmcss);
            }
        }

        // Every packet captured since the last block, into the ring.
        private unsafe void Capture()
        {
            while (capture!.GetNextPacketSize() > 0)
            {
                nint data = capture.GetBuffer(out int frames, out AudioClientBufferFlags flags);

                bool silent = (flags & AudioClientBufferFlags.Silent) != 0;

                ring!.Write(silent ? null : (float*)data, frames, captureChannels, captureMap);

                capture.ReleaseBuffer(frames);
            }
        }

        // The client's outputs into the output's interleaved frames; channels it doesn't feed are silent.
        private unsafe void Interleave(float* to, int frames)
        {
            float[][] outputs = buffers.Outputs;

            for (int c = 0; c < renderChannels; c++)
            {
                int o = outputOf[c];

                if (o < 0)
                {
                    for (int f = 0; f < frames; f++)
                        to[(f * renderChannels) + c] = 0;
                }
                else
                {
                    float[] from = outputs[o];

                    for (int f = 0; f < frames; f++)
                        to[(f * renderChannels) + c] = from[f];
                }
            }
        }

        public override Task Close() => Task.Run(() =>
        {
            lock (this)
            {
                if (closed)
                    return;

                closed = true;
            }

            stopping = true;

            SetEvent(wake);
            thread.Join();

            Release();
        });

        // Everything the stream holds, stopped first. Also for a stream that failed partway through opening.
        private void Release()
        {
            try { input?.Stop(); } catch (Exception) { }
            try { output.Stop(); } catch (Exception) { }

            capture?.Dispose();
            render?.Dispose();
            input?.Dispose();
            output.Dispose();

            midi?.Dispose();

            if (wake != 0)
                CloseHandle(wake);
        }
    }

    // ---- Windows ----------------------------------------------------------------------------------------------------

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateEventW(nint attributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32.dll")]
    private static extern bool SetEvent(nint handle);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(nint handle, uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint handle);

    [DllImport("avrt.dll", CharSet = CharSet.Unicode)]
    private static extern nint AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);

    [DllImport("avrt.dll")]
    private static extern bool AvRevertMmThreadCharacteristics(nint handle);
}
