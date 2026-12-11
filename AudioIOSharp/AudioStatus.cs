namespace AudioIOSharp;

/// <summary>A piece of an audio status line: its text, whether it's a warning, a shorter text it can be cut toward
/// when there's no room (or null), and more about it for a tooltip (or null).</summary>
public readonly record struct AudioStatusItem(string Text, bool Warning = false, string? ShortText = null, string? ToolTip = null);

/// <summary>An <see cref="AudioState"/> in words, for a status line: the same texts wherever the engine runs.</summary>
public static class AudioStatus
{
    /// <summary>The most of a device's name an item's short text keeps.</summary>
    public const int MaxDeviceLength = 10;

    /// <summary>Whether the configured device isn't the one running: it was unavailable, or it stopped, and the engine
    /// went to the internal clock (the warning <see cref="Describe"/> puts first).</summary>
    public static bool HasDeviceWarning(AudioState state) => state.Fallback;

    /// <summary>
    /// The state as status items, most important first: a warning when the configured device isn't the one running
    /// (waiting for it, or unavailable when the engine isn't looking for it; the reason is its tooltip), or else the
    /// device ("No audio device" on the internal clock), then its rate and buffer size (with its latency, if it reports
    /// one).
    /// </summary>
    public static List<AudioStatusItem> Describe(AudioState state)
    {
        var result = new List<AudioStatusItem>();
        bool onClock = state.Driver == ClockDriver.Name;

        if (state.Waiting)
        {
            AudioStatusItem device = DeviceItem(state.ConfiguredDriver, state.ConfiguredDevice);
            string reason = (state.Error != null) ? state.Error + " " : "";

            result.Add(new AudioStatusItem($"Waiting for {device.Text}", ShortText: (device.ShortText != null) ? $"Waiting for {device.ShortText}" : null,
                Warning: true, ToolTip: reason + "The audio moves to it once it's there."));
        }
        else if (state.Fallback)
        {
            result.Add(new AudioStatusItem("Device unavailable", Warning: true, ToolTip: state.Error));
        }

        if (onClock)
        {
            if (!state.Fallback) result.Add(new AudioStatusItem("No audio device"));
        }
        else
        {
            result.Add(DeviceItem(state.Driver, state.Device));
        }

        double rate = state.Format?.SampleRate ?? 0;

        // The internal clock's aren't a device's
        if (!onClock && (rate > 0))
        {
            result.Add(new AudioStatusItem($"{rate / 1000:0.#} kHz"));

            if (state.BufferSize > 0)
            {
                // The latency: input and output, if the device reports it
                int latency = state.InputLatency + state.OutputLatency;
                string ms = (latency > 0) ? $" ({latency / rate * 1000:0.0} ms)" : "";

                result.Add(new AudioStatusItem($"{state.BufferSize} samples{ms}"));
            }
        }

        return result;
    }

    static AudioStatusItem DeviceItem(string driver, string? device)
    {
        if (device == null)
            return new AudioStatusItem(driver);

        string? shortText = (device.Length > MaxDeviceLength) ? $"{driver}: {device[..MaxDeviceLength].TrimEnd()}..." : null;

        return new AudioStatusItem($"{driver}: {device}", ShortText: shortText);
    }
}
