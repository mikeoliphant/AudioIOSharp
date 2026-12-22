namespace AudioIOSharp;

/// <summary>
/// Input audio from a stream with a clock of its own (a WASAPI capture endpoint, a Mac's microphone) for a stream driven
/// by another (the output): what's captured is written as it comes, and each block reads what it needs. A fill level of
/// <see cref="Target"/> frames is kept, enough for the capture side's packets to arrive unevenly. When the two clocks
/// drift apart, the fill level slips back to the target: frames are dropped when it grows past the target by
/// <see cref="Slack"/>, and silence is read (and it fills to the target again) when it runs out. Each slip is a glitch,
/// counted in <see cref="Slips"/>. Endpoints on one piece of hardware share a clock, and never slip.
/// <para>Used by one thread (the audio thread both writes and reads), allocation-free.</para>
/// </summary>
internal class CaptureRing
{
    private readonly float[][] rings;
    private readonly int mask;
    private long written;   // Frames written, ever.
    private long read;      // Frames read, ever.
    private bool primed;    // Filled to the target since it started or ran out.

    /// <param name="channels">The channels kept.</param>
    /// <param name="target">The fill level kept, in frames.</param>
    /// <param name="slack">How far past the target the fill level may drift before frames are dropped.</param>
    public CaptureRing(int channels, int target, int slack)
    {
        Target = target;
        Slack = slack;

        int capacity = 1;

        while (capacity < 2 * (target + slack))
            capacity *= 2;

        mask = capacity - 1;

        rings = new float[channels][];

        for (int c = 0; c < channels; c++)
            rings[c] = new float[capacity];
    }

    public int Target { get; }

    public int Slack { get; }

    public int Capacity => mask + 1;

    /// <summary>Frames waiting to be read.</summary>
    public int Level => (int)(written - read);

    /// <summary>How many times the fill level slipped (frames dropped, or silence read for want of them).</summary>
    public int Slips { get; private set; }

    /// <summary>
    /// Writes captured frames: <paramref name="frames"/> frames of <paramref name="stride"/> interleaved samples, of
    /// which channel <c>c</c> of the ring takes sample <c>channelMap[c]</c>; silence when <paramref name="data"/> is
    /// null (a packet the endpoint marked silent).
    /// </summary>
    public unsafe void Write(float* data, int frames, int stride, int[] channelMap)
    {
        for (int f = 0; f < frames; f++)
        {
            int slot = (int)((written + f) & mask);

            for (int c = 0; c < rings.Length; c++)
                rings[c][slot] = (data != null) ? data[(f * stride) + channelMap[c]] : 0;
        }

        written += frames;

        // Never more than the ring holds: the oldest go.
        if (written - read > Capacity)
        {
            read = written - Capacity;

            Slips++;
        }
    }

    /// <summary>Reads a block into <paramref name="destination"/> (one array per channel), silence where there's
    /// nothing to read yet. Returns whether it slipped.</summary>
    public bool Read(float[][] destination, int frames)
    {
        int level = Level;

        if (!primed)
        {
            if (level < frames + Target)
            {
                Clear(destination, 0, frames);

                return false;
            }

            primed = true;
        }

        if (level < frames)
        {
            // Ran out: what there is, then silence, and fill to the target again.
            Copy(destination, level);
            Clear(destination, level, frames);

            read = written;
            primed = false;
            Slips++;

            return true;
        }

        Copy(destination, frames);

        read += frames;

        if (Level > Target + Slack)
        {
            read = written - Target;

            Slips++;

            return true;
        }

        return false;
    }

    private void Copy(float[][] destination, int frames)
    {
        for (int c = 0; c < rings.Length; c++)
        {
            float[] ring = rings[c];
            float[] to = destination[c];

            for (int f = 0; f < frames; f++)
                to[f] = ring[(int)((read + f) & mask)];
        }
    }

    private void Clear(float[][] destination, int from, int to)
    {
        for (int c = 0; c < rings.Length; c++)
            Array.Clear(destination[c], from, to - from);
    }
}
