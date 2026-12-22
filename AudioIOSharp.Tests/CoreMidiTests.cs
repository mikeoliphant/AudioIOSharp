using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Xunit.Abstractions;

namespace AudioIOSharp.Tests;

/// <summary>macOS's MIDI inputs: reading CoreMIDI's packets anywhere, and the inputs themselves on a Mac, with a virtual
/// source of the test's own.</summary>
public unsafe class CoreMidiTests
{
    private readonly ITestOutputHelper log;

    public CoreMidiTests(ITestOutputHelper log)
    {
        this.log = log;
    }

    // A MIDIPacketList as CoreMIDI lays it out, on ARM (packets on 4 bytes) or Intel (one right after the other).
    private static byte[] PacketList(bool aligned, params (ulong Time, byte[] Data)[] packets)
    {
        var bytes = new List<byte>(BitConverter.GetBytes((uint)packets.Length));

        foreach (var (time, data) in packets)
        {
            bytes.AddRange(BitConverter.GetBytes(time));
            bytes.AddRange(BitConverter.GetBytes((ushort)data.Length));
            bytes.AddRange(data);

            while (aligned && (bytes.Count % 4 != 0))
                bytes.Add(0xFF);    // Not to be read
        }

        return bytes.ToArray();
    }

    private static List<(long Time, int Message)> Read(byte[] list, long now, bool aligned, uint numerator = 1, uint denominator = 1)
    {
        var ring = new MidiRing(64);
        void* memory = NativeMemory.AlignedAlloc((nuint)list.Length, 16);

        list.CopyTo(new Span<byte>(memory, list.Length));

        CoreMidiPackets.Read(memory, ring, now, (numerator, denominator), aligned);

        NativeMemory.AlignedFree(memory);

        var messages = new List<(long, int)>();

        while (ring.Peek(out long time, out int message))
        {
            messages.Add((time, message));
            ring.Advance();
        }

        return messages;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Packets_of_any_length_are_read_with_their_times(bool aligned)
    {
        byte[] list = PacketList(aligned,
            (100, [0x90, 60, 100]),
            (200, [0xC1, 7]),
            (300, [0xF8]),
            (400, [0x90, 62, 1, 0x80, 62, 0]),
            (500, [0xE0, 1, 2]));

        Assert.Equal([(100, 0x643C90), (200, 0x07C1), (300, 0xF8), (400, 0x013E90), (400, 0x003E80), (500, 0x0201E0)],
            Read(list, 1000, aligned));
    }

    [Fact]
    public void Sysex_whole_or_in_pieces_and_cut_off_messages_are_passed_over()
    {
        byte[] list = PacketList(true,
            (1, [0xF0, 0x7E, 1, 0xF7]),
            (2, [0xF0, 1, 2, 3]),       // A long one's start,
            (3, [4, 5, 6]),             // middle
            (4, [7, 0xF7]),             // and end
            (5, [0xFE]),                // Active sensing
            (6, [0x90, 60]),            // Cut off
            (7, []),
            (8, [0xB0, 1, 64]));

        Assert.Equal([(8, 0x4001B0)], Read(list, 1000, true));
    }

    [Fact]
    public void Times_are_put_on_stopwatchs_clock_and_never_after_now()
    {
        byte[] list = PacketList(true,
            (24_000_000, [0xF8]),       // A second, on Apple silicon's 24 MHz clock
            (0, [0xFA]),                // No time: now
            (48_000_000, [0xFC]));      // Stamped ahead: now

        Assert.Equal([(1_000_000_000, 0xF8), (1_500_000_000, 0xFA), (1_500_000_000, 0xFC)], Read(list, 1_500_000_000, true, 125, 3));

        // Years of uptime don't overflow
        Assert.Equal([(41_666_666_666_666_666, 0xF8)], Read(PacketList(true, (1_000_000_000_000_000, [0xF8])), long.MaxValue, true, 125, 3));
    }

    // ---- On a Mac ---------------------------------------------------------------------------------------------------

    private const string Library = "/System/Library/Frameworks/CoreMIDI.framework/CoreMIDI";

    [DllImport(Library)]
    private static extern int MIDISourceCreate(uint client, nint name, out uint source);

    [DllImport(Library)]
    private static extern int MIDIReceived(uint source, void* packets);

    [DllImport(Library)]
    private static extern int MIDIEndpointDispose(uint source);

    [DllImport("/usr/lib/libSystem.B.dylib")]
    private static extern ulong mach_absolute_time();

    private static bool Within(int seconds, Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();

        while (clock.Elapsed.TotalSeconds < seconds)
        {
            if (condition())
                return true;

            Thread.Sleep(20);
        }

        return condition();
    }

    [Fact]
    public void On_a_Mac_a_source_comes_is_heard_and_goes()
    {
        if (OperatingSystem.IsMacOS())
            HearASource();
    }

    [SupportedOSPlatform("macos")]
    private void HearASource()
    {
        string name = $"AudioIOSharp test {Environment.ProcessId}";

        log.WriteLine($"MIDI inputs: {string.Join(", ", CoreMidi.Inputs())}");

        nint text = CoreAudioNative.MakeString(name);

        Assert.Equal(0, MIDISourceCreate(CoreMidi.Client(), text, out uint source));

        CoreAudioNative.CFRelease(text);

        try
        {
            Assert.True(Within(5, () => CoreMidi.Inputs().Contains(name)), "The source isn't among the inputs.");

            using MidiInput input = CoreMidi.Open(name);

            long before = Stopwatch.GetTimestamp();

            fixed (byte* list = PacketList(CoreMidiPackets.Aligned, (mach_absolute_time(), [0x90, 60, 100]), (0, [0x80, 60, 0])))
                Assert.Equal(0, MIDIReceived(source, list));

            Assert.True(Within(5, () => input.Ring.Peek(out _, out _)), "Nothing came.");

            input.Ring.Peek(out long time, out int message);
            input.Ring.Advance();

            log.WriteLine($"Stamped {(time - before) * 1000.0 / Stopwatch.Frequency:0.000} ms after it was sent");

            Assert.Equal(0x643C90, message);
            Assert.InRange(time, before - (Stopwatch.Frequency / 1000), Stopwatch.GetTimestamp());

            Assert.True(Within(5, () => input.Ring.Peek(out _, out message)), "The second message didn't come.");
            Assert.Equal(0x003C80, message);
        }
        finally
        {
            MIDIEndpointDispose(source);
        }

        Assert.True(Within(5, () => !CoreMidi.Inputs().Contains(name)), "The source is still among the inputs.");
    }
}
