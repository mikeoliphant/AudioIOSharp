using System.Runtime.InteropServices;
using Xunit.Abstractions;

namespace AudioIOSharp.Tests;

/// <summary>The Core Audio driver: its own parts anywhere, and the driver itself on a Mac (on whatever devices it has).</summary>
public class CoreAudioTests
{
    private readonly ITestOutputHelper log;

    public CoreAudioTests(ITestOutputHelper log)
    {
        this.log = log;
    }

    // An AudioBufferList in native memory, with a stream for each channel count; a negative one is a stream turned off.
    private unsafe class BufferList : IDisposable
    {
        private readonly List<nint> memory = new();
        private readonly nint list;

        public BufferList(int frames, params int[] streams)
        {
            list = Allocate(CoreAudioBuffers.HeaderSize + (streams.Length * sizeof(CoreAudioBuffers.Buffer)));

            *(int*)list = streams.Length;

            var buffers = (CoreAudioBuffers.Buffer*)(list + CoreAudioBuffers.HeaderSize);

            for (int s = 0; s < streams.Length; s++)
            {
                int channels = Math.Abs(streams[s]);
                int bytes = frames * channels * sizeof(float);

                buffers[s] = new CoreAudioBuffers.Buffer
                {
                    Channels = (uint)channels,
                    Bytes = (uint)bytes,
                    Data = (streams[s] > 0) ? (float*)Allocate(bytes) : null,
                };
            }
        }

        public CoreAudioBuffers Buffers => new((void*)list);

        // Channel c's frame f is 100 * c + f + first.
        public BufferList Fill(int first = 0)
        {
            for (int c = 0; c < Buffers.Channels; c++)
                Buffers.Write(c, 0, Enumerable.Range(first, Buffers.Frames).Select(f => (100f * c) + f).ToArray());

            return this;
        }

        private nint Allocate(int bytes)
        {
            nint p = (nint)NativeMemory.AllocZeroed((nuint)Math.Max(bytes, 1));

            memory.Add(p);

            return p;
        }

        public void Dispose()
        {
            foreach (nint p in memory)
                NativeMemory.Free((void*)p);
        }
    }

    private static float[] Read(CoreAudioBuffers buffers, int channel, int start, int frames)
    {
        var data = Enumerable.Repeat(-1f, frames).ToArray();

        buffers.Read(channel, start, data);

        return data;
    }

    [Fact]
    public unsafe void Its_buffers_have_apples_layout()
    {
        Assert.Equal(16, sizeof(CoreAudioBuffers.Buffer));
        Assert.Equal(8, (int)Marshal.OffsetOf<CoreAudioBuffers.Buffer>(nameof(CoreAudioBuffers.Buffer.Data)));
        Assert.Equal(12, sizeof(CoreAudioNative.PropertyAddress));
        Assert.Equal(40, sizeof(CoreAudioNative.StreamDescription));

        // The codes as Apple's headers write them, from the first character
#pragma warning disable CA1416 // Constants, on any platform
        Assert.Equal(0x64657623u, CoreAudioNative.Devices);              // 'dev#'
        Assert.Equal(0x6E737274u, CoreAudioNative.NominalSampleRate);    // 'nsrt'
#pragma warning restore CA1416
    }

    [Fact]
    public void Channels_are_counted_over_the_streams()
    {
        using var list = new BufferList(4, 2, 1, 3);
        list.Fill();

        Assert.Equal(6, list.Buffers.Channels);
        Assert.Equal(4, list.Buffers.Frames);
        Assert.Equal([0, 1, 2, 3], Read(list.Buffers, 0, 0, 4));
        Assert.Equal([100, 101, 102, 103], Read(list.Buffers, 1, 0, 4));
        Assert.Equal([201, 202], Read(list.Buffers, 2, 1, 2));
        Assert.Equal([502, 503], Read(list.Buffers, 5, 2, 2));
    }

    [Fact]
    public unsafe void A_channel_that_isnt_there_or_is_off_reads_as_silence_and_takes_nothing()
    {
        using var list = new BufferList(2, -2, 1);
        list.Fill(first: 1);

        Assert.Equal(2, list.Buffers.Frames);    // The first stream with a buffer has them
        Assert.Equal([0, 0], Read(list.Buffers, 0, 0, 2));
        Assert.Equal([0, 0], Read(list.Buffers, 3, 0, 2));
        Assert.Equal([0, 0], Read(list.Buffers, -1, 0, 2));
        Assert.Equal([201, 202], Read(list.Buffers, 2, 0, 2));

        list.Buffers.Write(-1, 0, [9, 9]);
        list.Buffers.Write(3, 0, [9, 9]);
        Assert.Equal([201, 202], Read(list.Buffers, 2, 0, 2));

        list.Buffers.Clear();
        Assert.Equal([0, 0], Read(list.Buffers, 2, 0, 2));

        var none = new CoreAudioBuffers(null);
        Assert.Equal((0, 0), (none.Channels, none.Frames));
        none.Clear();
    }

    [Fact]
    public void The_queue_hands_on_the_channels_it_keeps_in_order_around_its_end()
    {
        var queue = new CaptureQueue([2, -1, 0], 8);
        var ring = new CaptureRing(3, target: 0, slack: 8);
        float[][] block = [new float[5], new float[5], new float[5]];

        for (int i = 0; i < 10; i++)
        {
            using var list = new BufferList(5, 2, 1);

            Assert.True(queue.Write(list.Fill(first: i * 5).Buffers));
            queue.MoveTo(ring);
            Assert.False(ring.Read(block, 5));

            Assert.Equal(Enumerable.Range(i * 5, 5).Select(f => 200f + f), block[0]);
            Assert.Equal(new float[5], block[1]);
            Assert.Equal(Enumerable.Range(i * 5, 5).Select(f => (float)f), block[2]);
        }
    }

    [Fact]
    public void A_full_queue_drops_the_new_block_whole()
    {
        var queue = new CaptureQueue([0], 8);
        var ring = new CaptureRing(1, target: 0, slack: 16);
        float[][] block = [new float[5]];

        using var first = new BufferList(5, 1);
        using var second = new BufferList(5, 1);

        Assert.True(queue.Write(first.Fill().Buffers));
        Assert.False(queue.Write(second.Fill(first: 50).Buffers));

        queue.MoveTo(ring);
        Assert.Equal(5, ring.Level);
        ring.Read(block, 5);
        Assert.Equal([0, 1, 2, 3, 4], block[0]);
    }

    [Fact]
    public async Task The_queue_loses_nothing_between_two_threads()
    {
        const int Blocks = 20000, Frames = 16;

        var queue = new CaptureQueue([0], 64);
        var ring = new CaptureRing(1, target: 0, slack: 256);
        using var list = new BufferList(Frames, 1);

        Task writer = Task.Run(() =>
        {
            var samples = new float[Frames];

            for (int b = 0; b < Blocks; b++)
            {
                for (int f = 0; f < Frames; f++)
                    samples[f] = (b * Frames) + f;

                list.Buffers.Write(0, 0, samples);

                while (!queue.Write(list.Buffers))
                    Thread.Yield();
            }
        });

        float[][] block = [new float[Frames]];
        int wrong = 0;

        for (int b = 0; b < Blocks; b++)
        {
            while (ring.Level < Frames)
            {
                queue.MoveTo(ring);

                if (ring.Level < Frames)
                    Thread.Yield();
            }

            ring.Read(block, Frames);

            for (int f = 0; f < Frames; f++)
                wrong += (block[0][f] == (b * Frames) + f) ? 0 : 1;
        }

        await writer;

        Assert.Equal(0, wrong);
        Assert.Equal(0, ring.Slips);
    }

    // ---- On a Mac ---------------------------------------------------------------------------------------------------

    private class Counter : IAudioClient
    {
        public int Blocks, Frames;
        public long Allocated, Last;

        public void Prepare(AudioFormat format)
        {
        }

        public void Process(in AudioBuffers buffers)
        {
            buffers.ClearOutputs();

            Frames += buffers.Frames;

            // From the second block: the first runs code for the first time
            if (++Blocks == 2)
                Allocated = -GC.GetAllocatedBytesForCurrentThread();
            else if (Blocks > 2)
                Last = GC.GetAllocatedBytesForCurrentThread();
        }
    }

    [Fact]
    public async Task On_a_Mac_its_devices_can_be_looked_at_and_run()
    {
        if (!OperatingSystem.IsMacOS())
            return;

        var driver = new CoreAudioDriver();
        IReadOnlyList<string> devices = await driver.Devices();

        log.WriteLine($"Devices: {string.Join(", ", devices)}");

        foreach (string device in devices)
        {
            AudioDeviceInfo info = await driver.Info(device);

            log.WriteLine($"{device}: inputs [{string.Join(", ", info.Inputs)}], outputs [{string.Join(", ", info.Outputs)}], " +
                $"{string.Join(", ", info.SampleRates)} Hz (now {info.DefaultSampleRate}), blocks {string.Join(", ", info.BufferSizes)}");

            Assert.NotEmpty(info.Outputs);
            Assert.Contains(info.DefaultSampleRate, info.SampleRates);
            Assert.Contains(info.DefaultBufferSize, info.BufferSizes);
        }

        // No sound devices (a virtual machine, say): nothing to run
        if (devices.Count == 0)
            return;

        // Outputs only: inputs would wait for someone to allow the microphone
        var client = new Counter();
        AudioStream stream = await driver.Open(new AudioConfig { Driver = CoreAudioDriver.Name, Inputs = [], BufferSize = 256 }, client);

        await Task.Delay(1000);
        await stream.Close();

        int blocks = client.Blocks;

        log.WriteLine($"{stream.Device}: {stream.Format.SampleRate} Hz, blocks of {stream.BufferSize}, latency {stream.OutputLatency}: " +
            $"{blocks} blocks, {client.Frames} frames, {client.Last + client.Allocated} bytes allocated");

        Assert.InRange(client.Frames, stream.Format.SampleRate * 0.3, stream.Format.SampleRate * 2);
        Assert.Equal(0, client.Last + client.Allocated);

        await Task.Delay(100);
        Assert.Equal(blocks, client.Blocks);    // None after the close
    }
}
