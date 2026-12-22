using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AudioIOSharp;

/// <summary>
/// CoreMIDI's MIDIPacketList: what an input's callback brings, packets of whole messages with the time they arrived. Its
/// structs are packed to 4 bytes: the count, then each packet's time (8 bytes), length (2) and data.
/// </summary>
internal static unsafe class CoreMidiPackets
{
    private const int ListHeader = 4;
    private const int PacketHeader = 10;

    /// <summary>On ARM, packets start on 4 bytes; on Intel, each follows right after the one before.</summary>
    public static bool Aligned { get; } = RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm;

    /// <summary>
    /// Puts a list's short messages in an input's ring: nothing allocated, nothing locked.
    /// </summary>
    /// <param name="list">The MIDIPacketList.</param>
    /// <param name="ring">The input's ring.</param>
    /// <param name="now">The time now, in Stopwatch ticks. A packet without a time gets it, and so does one stamped later
    /// (by a program that sends ahead): messages after it would wait in the ring for its time to come.</param>
    /// <param name="ticksPerHostTick">Stopwatch ticks per tick of the packets' clock, as a fraction.</param>
    /// <param name="aligned"><see cref="Aligned"/>, here.</param>
    public static void Read(void* list, MidiRing ring, long now, (uint Numerator, uint Denominator) ticksPerHostTick, bool aligned)
    {
        uint count = Unsafe.ReadUnaligned<uint>(list);
        byte* packet = (byte*)list + ListHeader;

        for (uint p = 0; p < count; p++)
        {
            ulong stamp = Unsafe.ReadUnaligned<ulong>(packet);
            int length = Unsafe.ReadUnaligned<ushort>(packet + 8);
            byte* data = packet + PacketHeader;

            long time = now;

            if (stamp != 0)
                time = (long)UInt128.Min((UInt128)stamp * ticksPerHostTick.Numerator / ticksPerHostTick.Denominator, (UInt128)now);

            Read(new ReadOnlySpan<byte>(data, length), ring, time);

            packet = data + length;

            if (aligned)
                packet = (byte*)(((nint)packet + 3) & ~(nint)3);
        }
    }

    // A packet's messages, each with its status byte. A sysex, or a piece of one, is passed over: its data bytes are the
    // ones that come without a status.
    private static void Read(ReadOnlySpan<byte> data, MidiRing ring, long time)
    {
        int at = 0;

        while (at < data.Length)
        {
            byte status = data[at];

            if (status < 0x80)
            {
                at++;

                continue;
            }

            int size = MidiEvent.SizeOf(status);

            if (at + size > data.Length)
                return;

            if (MidiEvent.Passes(status))
                ring.Write(time, status | ((size > 1) ? data[at + 1] << 8 : 0) | ((size > 2) ? data[at + 2] << 16 : 0));

            at += size;
        }
    }
}

/// <summary>
/// macOS's MIDI inputs, through CoreMIDI: its sources, which are MIDI devices' ports and other programs' virtual ones. Any
/// number of programs can have one open. Messages arrive on a thread of CoreMIDI's, with the time they came, and go in the
/// input's ring.
/// <para>CoreMIDI tells a process about devices that come and go through the run loop of the thread that first made a
/// client. Without one running, the process goes on seeing the devices there were at the start. So the client is made on
/// a thread of its own, which runs its run loop for as long as the process does. Every input uses that one client.</para>
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe partial class CoreMidi
{
    private const string Library = "/System/Library/Frameworks/CoreMIDI.framework/CoreMIDI";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string LibSystem = "/usr/lib/libSystem.B.dylib";

    private const int RunLoopFinished = 1;      // Nothing in the run loop to wait for

    private static readonly object Sync = new();
    private static uint client;                 // Under Sync; 0 until it's made.

    private static readonly CallbackTable<Input> OpenInputs = new();

    // Property names: variables of CoreMIDI's, CFStrings. They're null until the process has made its first client, so
    // they're read once there is one.
    private static nint displayName;
    private static nint offlineFlag;

    // Packets are stamped with mach_absolute_time, and Stopwatch counts the same clock in nanoseconds.
    private static readonly (uint Numerator, uint Denominator) TicksPerHostTick = HostClock();

    private record Source(string Name, uint Endpoint);

    /// <summary>The names of the sources that are there now, made unique, in CoreMIDI's order.</summary>
    public static IReadOnlyList<string> Inputs() => Sources().Select(s => s.Name).ToList();

    public static MidiInput Open(string name)
    {
        Source source = Sources().FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new AudioException(AudioErrorKind.NotFound, $"There's no MIDI input '{name}'.");

        return new Input(source);
    }

    private static List<Source> Sources()
    {
        // Before anything else: it's what keeps the list up to date.
        Client();

        var sources = new List<Source>();
        nuint count = MIDIGetNumberOfSources();

        for (nuint i = 0; i < count; i++)
        {
            uint endpoint = MIDIGetSource(i);

            // A device that was unplugged can stay in the list, marked offline.
            if ((endpoint == 0) || ((MIDIObjectGetIntegerProperty(endpoint, offlineFlag, out int offline) == 0) && (offline != 0)))
                continue;

            string name = (MIDIObjectGetStringProperty(endpoint, displayName, out nint text) == 0)
                ? CoreAudioNative.TakeString(text).Trim()
                : "";

            if (name.Length == 0)
                name = $"MIDI input {i + 1}";

            string unique = name;

            for (int n = 2; sources.Any(s => string.Equals(s.Name, unique, StringComparison.OrdinalIgnoreCase)); n++)
                unique = $"{name} ({n})";

            sources.Add(new Source(unique, endpoint));
        }

        return sources;
    }

    // ---- The client, and its thread ---------------------------------------------------------------------------------

    /// <summary>The process's CoreMIDI client, made the first time it's needed (again, if it couldn't be).</summary>
    internal static uint Client()
    {
        lock (Sync)
        {
            if (client != 0)
                return client;

            uint made = 0;
            int status = 0;

            // Not disposed: the thread can still be leaving Set when the wait ends.
            var ready = new ManualResetEventSlim();

            var thread = new Thread(() =>
            {
                nint name = CoreAudioNative.MakeString("AudioIOSharp");

                status = MIDIClientCreate(name, &OnChange, 0, out made);

                CoreAudioNative.CFRelease(name);

                bool running = status == 0;

                ready.Set();

                if (running)
                    RunLoop();
            })
            {
                IsBackground = true,
                Name = "CoreMIDI",
            };

            thread.Start();
            ready.Wait();

            if (status != 0)
                throw CoreAudioNative.Error("CoreMIDI couldn't be started", status);

            displayName = Constant(Library, "kMIDIPropertyDisplayName");
            offlineFlag = Constant(Library, "kMIDIPropertyOffline");

            client = made;

            return client;
        }
    }

    private static void RunLoop()
    {
        nint mode = Constant(CoreFoundation, "kCFRunLoopDefaultMode");

        while (true)
        {
            if (CFRunLoopRunInMode(mode, 3600, 0) == RunLoopFinished)
                Thread.Sleep(100);
        }
    }

    // Nothing to do: the list of sources is up to date once CoreMIDI has told the process, and the engine looks at it.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnChange(void* message, nint context)
    {
    }

    private static nint Constant(string library, string name) =>
        *(nint*)NativeLibrary.GetExport(NativeLibrary.Load(library), name);

    private static (uint Numerator, uint Denominator) HostClock()
    {
        // Nanoseconds, which Stopwatch's ticks are on macOS.
        return (mach_timebase_info(out Timebase timebase) == 0) && (timebase.Denominator != 0)
            ? (timebase.Numerator, timebase.Denominator)
            : (1, 1);
    }

    // ---- An input ---------------------------------------------------------------------------------------------------

    private class Input : MidiInput
    {
        private readonly nint id;
        private uint port;

        public Input(Source source)
        {
            uint client = Client();
            nint name = CoreAudioNative.MakeString(source.Name);

            id = OpenInputs.Add(this);

            int status = MIDIInputPortCreate(client, name, &OnPackets, id, out port);

            CoreAudioNative.CFRelease(name);

            if (status == 0)
                status = MIDIPortConnectSource(port, source.Endpoint, 0);
            else
                port = 0;

            if (status != 0)
            {
                Dispose();

                throw CoreAudioNative.Error($"Couldn't open the MIDI input '{source.Name}'", status);
            }
        }

        public override void Dispose()
        {
            // The port takes its connection with it.
            if (port != 0)
                MIDIPortDispose(port);

            port = 0;

            OpenInputs.Remove(id);
        }
    }

    // CoreMIDI's own high-priority thread, one for all of the client's inputs.
    [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
    private static void OnPackets(void* packets, nint id, nint source)
    {
        if (OpenInputs.Find(id) is Input input)
            CoreMidiPackets.Read(packets, input.Ring, Stopwatch.GetTimestamp(), TicksPerHostTick, CoreMidiPackets.Aligned);
    }

    // ---- The calls (MIDIServices.h; ItemCount is an unsigned long) --------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct Timebase
    {
        public uint Numerator;
        public uint Denominator;
    }

    [LibraryImport(Library)]
    private static partial int MIDIClientCreate(nint name, delegate* unmanaged[Cdecl]<void*, nint, void> notify, nint context, out uint client);

    // Marked as due to be deprecated, for a version that takes an Objective-C block and brings MIDI 2.0 packets.
    [LibraryImport(Library)]
    private static partial int MIDIInputPortCreate(uint client, nint name, delegate* unmanaged[Cdecl]<void*, nint, nint, void> read, nint context, out uint port);

    [LibraryImport(Library)]
    private static partial int MIDIPortDispose(uint port);

    [LibraryImport(Library)]
    private static partial int MIDIPortConnectSource(uint port, uint source, nint context);

    [LibraryImport(Library)]
    private static partial nuint MIDIGetNumberOfSources();

    [LibraryImport(Library)]
    private static partial uint MIDIGetSource(nuint index);

    [LibraryImport(Library)]
    private static partial int MIDIObjectGetStringProperty(uint obj, nint property, out nint text);

    [LibraryImport(Library)]
    private static partial int MIDIObjectGetIntegerProperty(uint obj, nint property, out int value);

    [LibraryImport(CoreFoundation)]
    private static partial int CFRunLoopRunInMode(nint mode, double seconds, byte returnAfterSource);

    [LibraryImport(LibSystem)]
    private static partial int mach_timebase_info(out Timebase timebase);
}
