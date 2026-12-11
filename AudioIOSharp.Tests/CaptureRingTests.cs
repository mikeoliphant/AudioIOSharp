namespace AudioIOSharp.Tests;

public unsafe class CaptureRingTests
{
    // Frames of two interleaved channels counting up from start (left) and down from -start (right).
    static float[] Frames(int start, int count)
    {
        var data = new float[count * 2];

        for (int f = 0; f < count; f++)
        {
            data[f * 2] = start + f;
            data[(f * 2) + 1] = -(start + f);
        }

        return data;
    }

    static void Write(CaptureRing ring, float[] data, int[] map)
    {
        fixed (float* p = data)
            ring.Write(p, data.Length / 2, 2, map);
    }

    static float[][] Block(int channels, int frames) => Enumerable.Range(0, channels).Select(_ => new float[frames]).ToArray();

    [Fact]
    public void It_reads_silence_until_filled_to_the_target_then_in_order()
    {
        var ring = new CaptureRing(1, target: 8, slack: 8);
        var block = Block(1, 4);

        Write(ring, Frames(1, 10), [0]);
        Assert.False(ring.Read(block, 4));   // 10 < 4 + 8: not yet
        Assert.Equal([0, 0, 0, 0], block[0]);

        Write(ring, Frames(11, 2), [0]);
        Assert.False(ring.Read(block, 4));   // 12: primed
        Assert.Equal([1, 2, 3, 4], block[0]);
        Assert.Equal(8, ring.Level);
        Assert.Equal(0, ring.Slips);
    }

    [Fact]
    public void It_takes_the_channels_it_is_given_from_each_frame()
    {
        var ring = new CaptureRing(2, target: 0, slack: 8);
        var block = Block(2, 3);

        Write(ring, Frames(1, 3), [1, 0]);   // Swapped
        ring.Read(block, 3);

        Assert.Equal([-1, -2, -3], block[0]);
        Assert.Equal([1, 2, 3], block[1]);
    }

    [Fact]
    public void A_silent_packet_is_silence()
    {
        var ring = new CaptureRing(1, target: 0, slack: 8);
        var block = Block(1, 2);

        ring.Write(null, 2, 2, [0]);
        ring.Read(block, 2);

        Assert.Equal([0, 0], block[0]);
    }

    [Fact]
    public void A_capture_clock_running_fast_drops_back_to_the_target()
    {
        var ring = new CaptureRing(1, target: 4, slack: 4);
        var block = Block(1, 4);

        Write(ring, Frames(1, 8), [0]);
        ring.Read(block, 4);               // Level 4: the target

        Write(ring, Frames(9, 9), [0]);    // 5 more than read: level 13 before the read
        Assert.True(ring.Read(block, 4));  // 9 left, past target + slack: back to 4

        Assert.Equal([5, 6, 7, 8], block[0]);
        Assert.Equal(4, ring.Level);
        Assert.Equal(1, ring.Slips);

        ring.Read(block, 4);
        Assert.Equal([14, 15, 16, 17], block[0]);   // The newest kept
    }

    [Fact]
    public void A_capture_clock_running_slow_reads_silence_and_fills_up_again()
    {
        var ring = new CaptureRing(1, target: 2, slack: 4);
        var block = Block(1, 4);

        Write(ring, Frames(1, 6), [0]);
        ring.Read(block, 4);               // Level 2

        Assert.True(ring.Read(block, 4));  // Only 2 there
        Assert.Equal([5, 6, 0, 0], block[0]);
        Assert.Equal(1, ring.Slips);

        Write(ring, Frames(7, 4), [0]);
        Assert.False(ring.Read(block, 4)); // 4 < 4 + 2: filling again
        Assert.Equal([0, 0, 0, 0], block[0]);
    }

    [Fact]
    public void Writing_more_than_it_holds_keeps_the_newest()
    {
        var ring = new CaptureRing(1, target: 2, slack: 2);   // Capacity 8
        var block = Block(1, 2);

        Write(ring, Frames(1, 20), [0]);

        Assert.Equal(ring.Capacity, ring.Level);
        Assert.Equal(1, ring.Slips);
        Assert.True(ring.Read(block, 2));   // Still past target + slack: slips again, to the newest 2
        Assert.Equal([13, 14], block[0]);
    }

    [Fact]
    public void Reading_and_writing_allocate_nothing()
    {
        var ring = new CaptureRing(2, target: 64, slack: 64);
        var block = Block(2, 32);
        var data = Frames(1, 32);
        int[] map = [0, 1];

        for (int i = 0; i < 4; i++)
        {
            Write(ring, data, map);
            ring.Read(block, 32);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();

        for (int i = 0; i < 100; i++)
        {
            Write(ring, data, map);
            ring.Read(block, 32);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }
}
