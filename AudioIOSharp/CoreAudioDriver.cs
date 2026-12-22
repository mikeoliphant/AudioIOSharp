using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Native = AudioIOSharp.CoreAudioNative;

namespace AudioIOSharp;

/// <summary>
/// macOS's own audio devices, through Core Audio's hardware layer (the HAL), shared with other programs.
/// <list type="bullet">
/// <item>A device is one with outputs, by name, or <see cref="DefaultDevice"/>: whatever the Mac's default output is,
/// followed as it changes.</item>
/// <item>Inputs come from one device, which can be any: its channels are offered under its name, and
/// <see cref="DefaultInput"/>'s follow the Mac's default input. The output device's own inputs come with its callback.
/// Another device's (a Mac's microphone and speakers are two devices) come on that device's thread, at its clock: they go
/// through a <see cref="CaptureQueue"/> to a <see cref="CaptureRing"/>, which adds a little latency and keeps the two in
/// step.</item>
/// <item>The output device's callback runs the client, on the HAL's real-time thread.</item>
/// <item>The sample rate is the device's, for every program that uses it: a configuration with a rate sets it. The input
/// device is set to the output's. The buffer size is this program's own.</item>
/// </list>
/// The stream carries on by itself, prepared again, when the default device or the device's sample rate changes. MIDI
/// comes from the system's inputs, as with ASIO.
/// </summary>
[SupportedOSPlatform("macos")]
public class CoreAudioDriver : AudioDriver
{
    public const string Name = "Core Audio";

    /// <summary>The device that follows the Mac's default output.</summary>
    public const string DefaultDevice = "Default";

    /// <summary>The name the inputs of the Mac's default input go by (followed as it changes).</summary>
    public const string DefaultInput = "Default input";

    private static readonly int[] StandardRates = { 44100, 48000, 88200, 96000, 176400, 192000 };

    private const int PreferredBufferSize = 512;    // What Core Audio starts most devices at.
    private const int SmallestBufferSize = 16;

    public CoreAudioDriver()
    {
        // The HAL's notifications come on a thread of its own, not the main thread's run loop (which an application
        // may not have). The default in newer versions of macOS.
        Native.Set<nint>(Native.SystemObject, Native.RunLoop, Native.ScopeGlobal, 0);
    }

    public override string DriverName => Name;

    public override Task<IReadOnlyList<string>> Devices() => Task.Run<IReadOnlyList<string>>(() =>
    {
        List<Endpoint> outputs = Endpoints(Native.ScopeOutput);

        // With no output at all, there's no default either.
        return outputs.Count > 0 ? outputs.Select(e => e.Name).Prepend(DefaultDevice).ToList() : Array.Empty<string>();
    });

    public override Task<AudioDeviceInfo> Info(string device) => Task.Run(() => Look(device).Info);

    public override Task<AudioStream> Open(AudioConfig config, IAudioClient? client) => Task.Run<AudioStream>(() =>
    {
        ArgumentNullException.ThrowIfNull(client);

        Layout layout = Look(config.Device ?? DefaultDevice);

        config = config.Checked(layout.Info);

        var (inputs, outputs) = config.Channels(layout.Info);

        if (inputs.Select(i => layout.Inputs[i].Device).Distinct().Count() > 1)
            throw new AudioException(AudioErrorKind.InvalidValue, "Core Audio inputs must all come from one input device.");

        // The channels by name: what they are on the device is looked up again whenever the device changes.
        config = config with
        {
            Inputs = inputs.Select(i => layout.Info.Inputs[i]).ToArray(),
            Outputs = outputs.Select(o => layout.Info.Outputs[o]).ToArray(),
        };

        return new CoreAudioStream(layout, config, client);
    });

    // ---- Looking at the devices -------------------------------------------------------------------------------------

    private record Endpoint(string Name, uint Device, int Channels);

    private record InputChannel(uint Device, int Channel);

    private record Layout(AudioDeviceInfo Info, uint Output, IReadOnlyList<InputChannel> Inputs);

    private static bool SameName(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    // The devices with channels in a direction, by their names, made unique.
    private static List<Endpoint> Endpoints(uint scope)
    {
        var endpoints = new List<Endpoint>();

        foreach (uint device in Native.GetArray<uint>(Native.SystemObject, Native.Devices))
        {
            int channels = Native.Channels(device, scope);

            if ((channels == 0) || !IsUsable(device))
                continue;

            string name = Native.GetString(device, Native.ObjectName).Trim();

            if (name.Length == 0)
                name = $"Device {device}";

            string unique = name;

            for (int n = 2; endpoints.Any(e => SameName(e.Name, unique)); n++)
                unique = $"{name} ({n})";

            endpoints.Add(new Endpoint(unique, device, channels));
        }

        return endpoints;
    }

    private static bool IsUsable(uint device) =>
        (Native.Get(device, Native.IsAlive, Native.ScopeGlobal, 0u) != 0) &&
        (Native.Get(device, Native.IsHidden, Native.ScopeGlobal, 0u) == 0);

    // What a device offers: its outputs, rates and buffer sizes, and every input device's channels.
    private static Layout Look(string name)
    {
        List<Endpoint> outputs = Endpoints(Native.ScopeOutput);
        bool isDefault = SameName(name, DefaultDevice);
        Endpoint? output;

        if (isDefault)
        {
            uint device = Native.Get(Native.SystemObject, Native.DefaultOutput, Native.ScopeGlobal, 0u);

            output = outputs.FirstOrDefault(e => e.Device == device)
                ?? throw new AudioException(AudioErrorKind.Unavailable, "The Mac has no audio output.");
        }
        else
        {
            output = outputs.FirstOrDefault(e => SameName(e.Name, name))
                ?? throw new AudioException(AudioErrorKind.NotFound, $"There's no Core Audio output '{name}'.");
        }

        var inputNames = new List<string>();
        var inputs = new List<InputChannel>();

        void AddInputs(string endpoint, Endpoint from)
        {
            for (int c = 0; c < from.Channels; c++)
            {
                inputNames.Add($"{endpoint} {c + 1}");
                inputs.Add(new InputChannel(from.Device, c));
            }
        }

        // The first is what a configuration that doesn't say gets: a chosen device's own input (an interface's), or else
        // the default one.
        List<Endpoint> captures = Endpoints(Native.ScopeInput);
        Endpoint? own = isDefault ? null : captures.FirstOrDefault(e => e.Device == output.Device);

        if (own != null)
            AddInputs(own.Name, own);

        uint defaultInput = Native.Get(Native.SystemObject, Native.DefaultInput, Native.ScopeGlobal, 0u);

        if (captures.FirstOrDefault(e => e.Device == defaultInput) is Endpoint followed)
            AddInputs(DefaultInput, followed);

        foreach (Endpoint endpoint in captures.Where(e => e != own))
            AddInputs(endpoint.Name, endpoint);

        double rate = Native.Get<double>(output.Device, Native.NominalSampleRate);
        var sizes = Native.Get<Native.ValueRange>(output.Device, Native.BufferFrameSizeRange);

        var (bufferSizes, defaultSize) = BufferSizes((int)sizes.Minimum, (int)sizes.Maximum);

        var info = new AudioDeviceInfo(
            isDefault ? DefaultDevice : output.Name,
            inputNames,
            Enumerable.Range(1, output.Channels).Select(c => $"Out {c}").ToList(),
            SampleRates(RatesOf(output.Device), rate),
            bufferSizes,
            (int)Math.Round(rate),
            defaultSize,
            ControlPanel: false)
        {
            MidiInputs = SystemMidi.Inputs(),
        };

        return new Layout(info, output.Device, inputs);
    }

    private static (double Minimum, double Maximum)[] RatesOf(uint device) =>
        Native.GetArray<Native.ValueRange>(device, Native.AvailableSampleRates).Select(r => (r.Minimum, r.Maximum)).ToArray();

    /// <summary>The usual sample rates a device's ranges have (a range is mostly one rate), and the one it's at.</summary>
    internal static IReadOnlyList<int> SampleRates((double Minimum, double Maximum)[] ranges, double current)
    {
        var rates = new SortedSet<int>(StandardRates.Where(rate => Supports(ranges, rate))) { (int)Math.Round(current) };

        return rates.ToList();
    }

    internal static bool Supports((double Minimum, double Maximum)[] ranges, double rate) =>
        ranges.Any(r => (rate >= r.Minimum - 0.5) && (rate <= r.Maximum + 0.5));

    /// <summary>The powers of two in a device's range of buffer sizes, and the one to use unless asked otherwise. Not the
    /// device's current size: that's this program's own, and what it last asked for.</summary>
    internal static (IReadOnlyList<int> Sizes, int Default) BufferSizes(int min, int max)
    {
        min = Math.Max(min, 1);
        max = Math.Max(max, min);

        int preferred = Math.Clamp(PreferredBufferSize, min, max);
        var sizes = new SortedSet<int> { preferred };

        for (int size = SmallestBufferSize; size <= max; size *= 2)
        {
            if (size >= min)
                sizes.Add(size);
        }

        return (sizes.ToList(), preferred);
    }

    // ---- The stream -------------------------------------------------------------------------------------------------

    /// <summary>What the HAL's callbacks are given to find their object by: a number, not a handle, so a callback that comes
    /// late (after its listener was removed) finds nothing. Finding doesn't lock or allocate.</summary>
    private class CallbackTable<T> where T : class
    {
        private readonly ConcurrentDictionary<nint, T> targets = new();
        private long last;

        public nint Add(T target)
        {
            nint id = (nint)Interlocked.Increment(ref last);

            targets[id] = target;

            return id;
        }

        public void Remove(nint id) => targets.TryRemove(id, out _);

        public T? Find(nint id) => targets.TryGetValue(id, out T? target) ? target : null;
    }

    /// <summary>
    /// A stream, for as long as the application has it open. Its device can change on the way (the default output, or
    /// its sample rate): each device at a rate is a <see cref="Session"/>, and the stream goes from one to the next.
    /// </summary>
    private unsafe class CoreAudioStream : AudioStream
    {
        private const int Attempts = 10;            // At a new session, while devices settle after a change:
        private const int AttemptInterval = 100;    // this many ms apart.

        private static readonly CallbackTable<CoreAudioStream> Streams = new();

        private readonly object sync = new();       // The session changing, and closing. Never the audio thread.
        private readonly AudioConfig config;        // With its channels named.
        private readonly IAudioClient client;
        private readonly TimedMidiInputs midi;
        private readonly nint id;
        private readonly List<(uint Object, uint Selector)> listening = new();
        private volatile Session session;
        private AudioFormat prepared;               // What the client was last prepared for.
        private int checking;                       // 1 while a look at the devices is due.
        private bool closed;
        private int xruns;

        public CoreAudioStream(Layout layout, AudioConfig config, IAudioClient client)
        {
            this.config = config;
            this.client = client;
            Device = layout.Info.Name;

            midi = new TimedMidiInputs(config);
            id = Streams.Add(this);

            try
            {
                session = new Session(this, layout, config.SampleRate);

                prepared = session.Format;
                client.Prepare(prepared);

                session.Start();
            }
            catch
            {
                session?.Stop();
                Streams.Remove(id);
                midi.Dispose();

                throw;
            }

            Listen();
        }

        public override string Driver => Name;
        public override string Device { get; }
        public override AudioFormat Format => session.Format;
        public override int BufferSize => session.BlockSize;
        public override int InputLatency => session.InputLatency;
        public override int OutputLatency => session.OutputLatency;
        public override IReadOnlyList<string> MidiErrors => midi.Errors;

        public override bool WatchesMidi => midi.Count > 0;

        public override IReadOnlyList<string> RefreshMidi() => midi.Refresh();

        public override Task Close() => Task.Run(() =>
        {
            lock (sync)
            {
                if (closed)
                    return;

                closed = true;

                StopListening();
                session.Stop();

                Streams.Remove(id);
                midi.Dispose();
            }
        });

        // ---- Changes ----

        // What can change under the session: the devices there are, the defaults, and its own devices' sample rates. Also
        // the device's overloads: blocks that were late.
        private void Listen()
        {
            Listen(Native.SystemObject, Native.Devices);
            Listen(Native.SystemObject, Native.DefaultOutput);
            Listen(Native.SystemObject, Native.DefaultInput);

            Listen(session.Output, Native.IsAlive);
            Listen(session.Output, Native.NominalSampleRate);
            Listen(session.Output, Native.ProcessorOverload);

            if ((session.Input != 0) && (session.Input != session.Output))
            {
                Listen(session.Input, Native.IsAlive);
                Listen(session.Input, Native.NominalSampleRate);
            }

            // What changed since the session was made, before anything was listening.
            CheckLater();
        }

        private void Listen(uint obj, uint selector)
        {
            var address = new Native.PropertyAddress { Selector = selector, Scope = Native.ScopeGlobal };

            if (Native.AudioObjectAddPropertyListener(obj, &address, &OnProperties, id) == 0)
                listening.Add((obj, selector));
        }

        private void StopListening()
        {
            foreach (var (obj, selector) in listening)
            {
                var address = new Native.PropertyAddress { Selector = selector, Scope = Native.ScopeGlobal };

                Native.AudioObjectRemovePropertyListener(obj, &address, &OnProperties, id);
            }

            listening.Clear();
        }

        // On a thread of the HAL's; for an overload, it can be the audio thread.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int OnProperties(uint obj, uint count, Native.PropertyAddress* addresses, nint id)
        {
            CoreAudioStream? stream = Streams.Find(id);

            if (stream == null)
                return 0;

            for (uint i = 0; i < count; i++)
            {
                if (addresses[i].Selector == Native.ProcessorOverload)
                    Interlocked.Increment(ref stream.xruns);
                else
                    stream.CheckLater();
            }

            return 0;
        }

        private void CheckLater()
        {
            if (Interlocked.Exchange(ref checking, 1) == 0)
                ThreadPool.UnsafeQueueUserWorkItem(static s => s.Check(), this, preferLocal: false);
        }

        // Something changed: looks at whether the session is still right, and moves to a new one if not.
        private void Check()
        {
            string? failed = null;
            bool changed = false;

            lock (sync)
            {
                // What changes from here on is another look.
                Volatile.Write(ref checking, 0);

                if (closed || session.Stopped)
                    return;

                try
                {
                    if (session.Fits(Look(Device)))
                        return;
                }
                catch (Exception)
                {
                    // The device isn't there (now).
                }

                StopListening();
                session.Stop();

                try
                {
                    Restart();

                    changed = true;
                }
                catch (AudioException ex) when (ex.Kind == AudioErrorKind.NotFound)
                {
                    failed = $"The Core Audio device '{Device}' went away.";
                }
                catch (Exception ex)
                {
                    failed = $"The Core Audio device '{Device}' stopped: {ex.Message}";
                }
            }

            if (failed != null)
                OnFailed(failed);
            else if (changed)
                OnChanged();
        }

        private void Restart()
        {
            for (int attempt = 1; ; attempt++)
            {
                Session? next = null;

                try
                {
                    Layout layout = Look(Device);
                    Session previous = session;

                    // On another device, the configured rate if it has it. On the same one, the rate it was changed to.
                    int? rate = (layout.Output != previous.Output) && (config.SampleRate is int wanted) && layout.Info.SampleRates.Contains(wanted)
                        ? wanted
                        : null;

                    next = new Session(this, layout, rate);

                    if ((next.Format.SampleRate != prepared.SampleRate) || (next.Format.MaxFrames != prepared.MaxFrames))
                    {
                        prepared = next.Format;
                        client.Prepare(prepared);
                    }

                    next.Start();

                    session = next;

                    Listen();

                    return;
                }
                catch (Exception)
                {
                    next?.Stop();

                    if (attempt == Attempts)
                        throw;
                }

                Thread.Sleep(AttemptInterval);
            }
        }

        /// <summary>The stream on one output device, and one input device, at one sample rate.</summary>
        private class Session
        {
            private static readonly CallbackTable<Session> Sessions = new();

            private readonly CoreAudioStream stream;
            private readonly nint id;
            private readonly int[] inputs, outputs;     // Per channel of the client's: the device's, or -1.
            private readonly StreamBuffers buffers;
            private readonly CaptureQueue? queue;       // For an input device of its own.
            private readonly CaptureRing? ring;
            private nint outputProc, inputProc;
            private volatile bool stopped;
            private int running;                        // Callbacks that are in now.

            /// <param name="stream">The stream it's a session of.</param>
            /// <param name="layout">The output device, and the inputs there are.</param>
            /// <param name="rate">The sample rate to set the device to; null to leave it.</param>
            public Session(CoreAudioStream stream, Layout layout, int? rate)
            {
                this.stream = stream;

                AudioConfig config = stream.config;

                Output = layout.Output;

                (Input, inputs) = InputsOf(layout, config.Inputs!);
                outputs = config.Outputs!.Select(name => IndexOf(layout.Info.Outputs, name)).ToArray();

                bool ownInput = (Input != 0) && (Input != Output);

                if (rate is int wanted)
                    SetRate(Output, wanted);

                double sampleRate = Native.Get<double>(Output, Native.NominalSampleRate);

                if (ownInput)
                {
                    if (!Supports(RatesOf(Input), sampleRate))
                    {
                        throw new AudioException(AudioErrorKind.InvalidValue, $"The input '{Native.GetString(Input, Native.ObjectName)}' doesn't run at " +
                            $"the output's {sampleRate} Hz. It supports {string.Join(", ", SampleRates(RatesOf(Input), sampleRate).Where(r => Supports(RatesOf(Input), r)))} Hz.");
                    }

                    SetRate(Input, sampleRate);
                }

                BlockSize = SetBufferSize(Output, config.BufferSize ?? layout.Info.DefaultBufferSize);

                CheckFormat(Output, Native.ScopeOutput);

                if (Input != 0)
                    CheckFormat(Input, Native.ScopeInput);

                InputLatency = (Input != 0) ? LatencyOf(Input, Native.ScopeInput) + BlockSize : 0;
                OutputLatency = LatencyOf(Output, Native.ScopeOutput) + BlockSize;

                if (ownInput)
                {
                    // Captured audio comes in the input device's blocks: one of them and one of the output's in hand, and
                    // drift of another before it slips.
                    int packet = SetBufferSize(Input, BlockSize);

                    ring = new CaptureRing(inputs.Length, packet + BlockSize, packet);
                    queue = new CaptureQueue(inputs, 8 * (packet + BlockSize));

                    InputLatency = LatencyOf(Input, Native.ScopeInput) + ring.Target;
                }

                Format = new AudioFormat(sampleRate, BlockSize, config.Inputs!, config.Outputs!) { MidiInputs = stream.midi.Names };
                buffers = new StreamBuffers(Format);
                id = Sessions.Add(this);
            }

            public uint Output { get; }

            /// <summary>The input device, which can be the output's; 0 for none.</summary>
            public uint Input { get; }

            public AudioFormat Format { get; }
            public int BlockSize { get; }
            public int InputLatency { get; }
            public int OutputLatency { get; }

            public bool Stopped => stopped;

            private static int IndexOf(IReadOnlyList<string> names, string name)
            {
                for (int i = 0; i < names.Count; i++)
                {
                    if (SameName(names[i], name))
                        return i;
                }

                return -1;
            }

            // The configured inputs, as the device they're on (0 for none there) and its channels. One that isn't there
            // any more is silent, until it's back.
            private static (uint Device, int[] Channels) InputsOf(Layout layout, IReadOnlyList<string> names)
            {
                InputChannel?[] found = names.Select(name => IndexOf(layout.Info.Inputs, name)).Select(i => i >= 0 ? layout.Inputs[i] : null).ToArray();
                uint device = found.FirstOrDefault(f => f != null)?.Device ?? 0;

                return (device, found.Select(f => (f != null) && (f.Device == device) ? f.Channel : -1).ToArray());
            }

            /// <summary>Whether the session is still what the devices call for.</summary>
            public bool Fits(Layout layout)
            {
                var (input, channels) = InputsOf(layout, stream.config.Inputs!);

                return (layout.Output == Output) && IsAt(Output, Format.SampleRate) &&
                    (input == Input) && channels.SequenceEqual(inputs) &&
                    ((input == 0) || IsAt(input, Format.SampleRate)) &&
                    stream.config.Outputs!.Select(name => IndexOf(layout.Info.Outputs, name)).SequenceEqual(outputs);
            }

            private static void SetRate(uint device, double rate)
            {
                if (IsAt(device, rate))
                    return;

                int status = Native.Set(device, Native.NominalSampleRate, Native.ScopeGlobal, rate);

                if (status != 0)
                    throw Native.Error($"Couldn't set '{Native.GetString(device, Native.ObjectName)}' to {rate} Hz", status);

                // The device changes over in its own time.
                for (int i = 0; i < 200; i++)
                {
                    if (IsAt(device, rate))
                        return;

                    Thread.Sleep(10);
                }

                throw new AudioException(AudioErrorKind.Unavailable, $"'{Native.GetString(device, Native.ObjectName)}' didn't change to {rate} Hz.");
            }

            private static bool IsAt(uint device, double rate) =>
                Math.Abs(Native.Get<double>(device, Native.NominalSampleRate) - rate) < 0.5;

            // Asks for a buffer size, as near as the device has it. Returns the one it's at.
            private static int SetBufferSize(uint device, int size)
            {
                var range = Native.Get<Native.ValueRange>(device, Native.BufferFrameSizeRange);
                double most = Math.Max(range.Minimum, range.Maximum);

                Native.Set(device, Native.BufferFrameSize, Native.ScopeGlobal, (uint)Math.Clamp(size, range.Minimum, most));

                return Math.Max((int)Native.Get<uint>(device, Native.BufferFrameSize), 1);
            }

            // The HAL gives programs 32-bit float, unless one has changed that for the whole system.
            private static void CheckFormat(uint device, uint scope)
            {
                foreach (uint deviceStream in Native.GetArray<uint>(device, Native.Streams, scope))
                {
                    var format = Native.Get<Native.StreamDescription>(deviceStream, Native.VirtualFormat);

                    bool isFloat = (format.FormatId == Native.LinearPcm) && ((format.FormatFlags & Native.FlagIsFloat) != 0) &&
                        ((format.FormatFlags & Native.FlagIsBigEndian) == 0) && (format.BitsPerChannel == 32) &&
                        (format.BytesPerFrame == format.ChannelsPerFrame * sizeof(float));

                    if (!isFloat)
                        throw new AudioException(AudioErrorKind.Unsupported, $"'{Native.GetString(device, Native.ObjectName)}' isn't set to 32-bit float audio.");
                }
            }

            private static int LatencyOf(uint device, uint scope)
            {
                uint latency = Native.Get(device, Native.Latency, scope, 0u) + Native.Get(device, Native.SafetyOffset, scope, 0u);
                uint[] streams = Native.GetArray<uint>(device, Native.Streams, scope);

                if (streams.Length > 0)
                    latency += Native.Get(streams[0], Native.Latency, Native.ScopeGlobal, 0u);

                return (int)latency;
            }

            // ---- Running ----

            public void Start()
            {
                fixed (nint* proc = &outputProc)
                    Check(Native.AudioDeviceCreateIOProcID(Output, &OnOutput, id, proc));

                // A device's inputs that aren't used stay off, and don't show as a microphone in use.
                if (Input != Output)
                    TurnOff(Output, outputProc, Native.ScopeInput);

                Check(Native.AudioDeviceStart(Output, outputProc));

                if (queue == null)
                    return;

                fixed (nint* proc = &inputProc)
                    Check(Native.AudioDeviceCreateIOProcID(Input, &OnInput, id, proc));

                TurnOff(Input, inputProc, Native.ScopeOutput);

                Check(Native.AudioDeviceStart(Input, inputProc));
            }

            private static void Check(int status)
            {
                if (status != 0)
                    throw Native.Error("Core Audio couldn't start the device", status);
            }

            // Turns a device's streams in a direction off for a callback: an AudioHardwareIOProcStreamUsage with every
            // stream's flag 0. A device that won't just gives audio that isn't used.
            private static void TurnOff(uint device, nint proc, uint scope)
            {
                int streams = Native.GetArray<uint>(device, Native.Streams, scope).Length;

                if (streams == 0)
                    return;

                int size = sizeof(nint) + sizeof(uint) + (streams * sizeof(uint));
                var usage = new long[(size + sizeof(long) - 1) / sizeof(long)];

                fixed (long* p = usage)
                {
                    *(nint*)p = proc;
                    *(uint*)((byte*)p + sizeof(nint)) = (uint)streams;

                    var address = new Native.PropertyAddress { Selector = Native.StreamUsage, Scope = scope };

                    Native.AudioObjectSetPropertyData(device, &address, 0, null, (uint)size, p);
                }
            }

            /// <summary>Stops the devices. No callback runs the client after it returns.</summary>
            public void Stop()
            {
                stopped = true;

                Stop(Input, ref inputProc);
                Stop(Output, ref outputProc);

                Interlocked.MemoryBarrier();

                while (Volatile.Read(ref running) != 0)
                    Thread.Sleep(1);

                Sessions.Remove(id);
            }

            private static void Stop(uint device, ref nint proc)
            {
                if (proc == 0)
                    return;

                Native.AudioDeviceStop(device, proc);
                Native.AudioDeviceDestroyIOProcID(device, proc);

                proc = 0;
            }

            // The output device's audio thread.
            [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
            private static int OnOutput(uint device, void* now, void* input, void* inputTime, void* output, void* outputTime, nint id)
            {
                var to = new CoreAudioBuffers(output);

                to.Clear();

                Session? session = Sessions.Find(id);

                if (session == null)
                    return 0;

                Interlocked.Increment(ref session.running);

                try
                {
                    if (!session.stopped)
                        session.Run(new CoreAudioBuffers(input), to);
                }
                catch (Exception)
                {
                    // Never into the HAL.
                }
                finally
                {
                    Interlocked.Decrement(ref session.running);
                }

                return 0;
            }

            // The input device's audio thread, when it isn't the output's.
            [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
            private static int OnInput(uint device, void* now, void* input, void* inputTime, void* output, void* outputTime, nint id)
            {
                new CoreAudioBuffers(output).Clear();

                Session? session = Sessions.Find(id);

                if (session == null)
                    return 0;

                Interlocked.Increment(ref session.running);

                try
                {
                    // One that finds no room shows as a slip on the output's side.
                    if (!session.stopped)
                        session.queue!.Write(new CoreAudioBuffers(input));
                }
                catch (Exception)
                {
                    // Never into the HAL.
                }
                finally
                {
                    Interlocked.Decrement(ref session.running);
                }

                return 0;
            }

            private void Run(CoreAudioBuffers from, CoreAudioBuffers to)
            {
                int total = to.Frames;

                queue?.MoveTo(ring!);

                // In the block size's pieces: a device's callback can bring more than that.
                for (int start = 0; start < total; start += BlockSize)
                {
                    int frames = Math.Min(BlockSize, total - start);

                    if (ring != null)
                    {
                        if (ring.Read(buffers.Inputs, frames))
                            Interlocked.Increment(ref stream.xruns);
                    }
                    else
                    {
                        for (int c = 0; c < inputs.Length; c++)
                            from.Read(inputs[c], start, buffers.Inputs[c].AsSpan(0, frames));
                    }

                    stream.midi.Fill(buffers.Midi, frames, Format.SampleRate);

                    try
                    {
                        stream.client.Process(buffers.Buffers(frames, xruns: Interlocked.Exchange(ref stream.xruns, 0)));
                    }
                    catch (Exception)
                    {
                        // The client reports its own failures; never let one end the stream. The block stays silent.
                        continue;
                    }

                    for (int c = 0; c < outputs.Length; c++)
                        to.Write(outputs[c], start, buffers.Outputs[c].AsSpan(0, frames));
                }
            }
        }
    }
}
