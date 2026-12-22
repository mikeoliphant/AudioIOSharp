using System.Runtime.InteropServices;

namespace AudioIOSharp;

/// <summary>
/// Core Audio's AudioBufferList: a device's audio for one callback, in a buffer per stream of the device, each with its
/// channels interleaved as 32-bit floats. A channel here is counted over all the streams, as the device's channels are.
/// A stream that isn't used has a null buffer.
/// </summary>
internal unsafe readonly struct CoreAudioBuffers
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Buffer
    {
        public uint Channels;
        public uint Bytes;
        public float* Data;
    }

    // The list: its count, then the buffers, aligned for their pointers.
    internal const int HeaderSize = 8;

    private readonly void* list;

    public CoreAudioBuffers(void* list)
    {
        this.list = list;
    }

    private int Count => (list != null) ? *(int*)list : 0;

    private Buffer* First => (Buffer*)((byte*)list + HeaderSize);

    /// <summary>The channels of all the streams.</summary>
    public int Channels
    {
        get
        {
            int channels = 0;

            for (int b = 0; b < Count; b++)
                channels += (int)First[b].Channels;

            return channels;
        }
    }

    /// <summary>The frames each buffer holds; 0 when no stream has one.</summary>
    public int Frames
    {
        get
        {
            for (int b = 0; b < Count; b++)
            {
                Buffer buffer = First[b];

                if ((buffer.Data != null) && (buffer.Channels > 0))
                    return (int)(buffer.Bytes / (buffer.Channels * sizeof(float)));
            }

            return 0;
        }
    }

    /// <summary>Where a channel's samples are: the first, and how far apart they are. Null for a channel the list hasn't
    /// got (-1, say).</summary>
    public float* Channel(int channel, out int stride)
    {
        stride = 0;

        if (channel < 0)
            return null;

        for (int b = 0; b < Count; b++)
        {
            Buffer buffer = First[b];
            int channels = (int)buffer.Channels;

            if (channel < channels)
            {
                stride = channels;

                return (buffer.Data != null) ? buffer.Data + channel : null;
            }

            channel -= channels;
        }

        return null;
    }

    /// <summary>Copies frames of a channel out; silence for one the list hasn't got.</summary>
    public void Read(int channel, int start, Span<float> to)
    {
        float* from = Channel(channel, out int stride);

        if (from == null)
        {
            to.Clear();

            return;
        }

        from += (long)start * stride;

        for (int f = 0; f < to.Length; f++)
            to[f] = from[(long)f * stride];
    }

    /// <summary>Copies frames of a channel in; nothing for one the list hasn't got.</summary>
    public void Write(int channel, int start, ReadOnlySpan<float> from)
    {
        float* to = Channel(channel, out int stride);

        if (to == null)
            return;

        to += (long)start * stride;

        for (int f = 0; f < from.Length; f++)
            to[(long)f * stride] = from[f];
    }

    /// <summary>Silences every buffer.</summary>
    public void Clear()
    {
        for (int b = 0; b < Count; b++)
        {
            Buffer buffer = First[b];

            if (buffer.Data != null)
                new Span<byte>(buffer.Data, (int)buffer.Bytes).Clear();
        }
    }
}

/// <summary>
/// Captured audio on its way from the input device's audio thread to the output device's, lock-free and allocation-free:
/// one thread writes, the other moves what has come into its <see cref="CaptureRing"/>, which keeps the devices' clocks in
/// step. A block that finds the queue full (the output's thread is held up) is dropped.
/// </summary>
internal unsafe class CaptureQueue
{
    private readonly float[] frames;    // Interleaved, pinned.
    private readonly float* data;
    private readonly int[] channels;    // Per channel kept: the device's.
    private readonly int[] order;       // The same channels, as they are in the queue's frames.
    private readonly int mask;
    private long written;               // Frames written, ever: the writer's.
    private long read;                  // Frames read, ever: the reader's.

    /// <param name="channels">The device's channels to keep, in the ring's order; -1 for silence.</param>
    /// <param name="capacity">The frames to have room for, at least.</param>
    public CaptureQueue(int[] channels, int capacity)
    {
        this.channels = channels;

        order = Enumerable.Range(0, channels.Length).ToArray();

        int size = 1;

        while (size < capacity)
            size *= 2;

        mask = size - 1;

        frames = GC.AllocateArray<float>(size * Math.Max(channels.Length, 1), pinned: true);
        data = (float*)Marshal.UnsafeAddrOfPinnedArrayElement(frames, 0);
    }

    public int Capacity => mask + 1;

    /// <summary>The input device's thread: a block it captured. Returns false if there was no room for it.</summary>
    public bool Write(CoreAudioBuffers block)
    {
        int count = block.Frames;
        long start = written;

        if (start + count - Volatile.Read(ref read) > Capacity)
            return false;

        for (int c = 0; c < channels.Length; c++)
        {
            float* from = block.Channel(channels[c], out int stride);

            for (int f = 0; f < count; f++)
                data[(((start + f) & mask) * channels.Length) + c] = (from != null) ? from[(long)f * stride] : 0;
        }

        Volatile.Write(ref written, start + count);

        return true;
    }

    /// <summary>The output device's thread: moves everything that has come into the ring.</summary>
    public void MoveTo(CaptureRing ring)
    {
        long end = Volatile.Read(ref written);
        long at = read;

        while (at < end)
        {
            int slot = (int)(at & mask);
            int count = (int)Math.Min(end - at, Capacity - slot);

            ring.Write(data + ((long)slot * channels.Length), count, channels.Length, order);

            at += count;
        }

        Volatile.Write(ref read, at);
    }
}
