# AudioIOSharp
Real-time, allocation-free audio and MIDI I/O for .NET

AudioIOSharp connects your C# code to audio devices on Windows, Linux and macOS. Your code gets a callback for every block of audio, with the inputs to read, the outputs to write and the block's MIDI input, and nothing is allocated on the audio thread. It started as the audio engine of [SpiceForge](https://github.com/mikeoliphant/SpiceForge), and is also the audio engine of [AudioPlugSharp](https://github.com/mikeoliphant/AudioPlugSharp)'s standalone host.

macOS support (Core Audio and CoreMIDI) is new and experimental. If you have a Mac and are willing to do some testing, please open an issue with how it goes.

# Features

- **Duplex audio:** one callback per block reads the inputs and writes the outputs.
- **MIDI input:** each block's MIDI messages come with the audio, in time order, each at its sample offset in the block. From JACK's MIDI ports, Windows' MIDI devices (WinMM), the ALSA sequencer on Linux or CoreMIDI on macOS.
- **No allocations on the audio thread:** each channel is a span, exactly one block long. With JACK, the spans are JACK's own buffers, with nothing copied.
- **Drivers:** ASIO and WASAPI (Windows), ALSA (Linux), Core Audio (macOS, experimental), JACK (Windows and Linux, including PipeWire's JACK; untested on macOS) and **None**, an internal clock that runs your code in real time without a device.
- **Robust:** the **AudioEngine** keeps your code running whatever the device does. If the device can't be opened, it runs on the internal clock instead. If the device stops (unplugged, say), it carries on on the clock at the same sample rate. Either way it keeps the device, looks for it (and only it) every couple of seconds, and moves back to it once it's there. A new configuration is checked before the running device closes, and the previous one stays if the new one can't be used.
- **A settings panel** for UILayout applications, in its own package: see [Settings Panel](#settings-panel).
- **Switching devices without stopping:** moving to another device or driver carries on with the same code, which is prepared for the new format. A JACK client stays in the graph between runs, so connections made in a patchbay are kept.

# Getting It

AudioIOSharp is on NuGet as [AudioIOSharp](https://www.nuget.org/packages/AudioIOSharp):

```bash
dotnet add package AudioIOSharp
```

# Using It

Implement **IAudioClient**:

```csharp
class Passthrough : IAudioClient
{
    public void Prepare(AudioFormat format)
    {
        // Called before the device starts, and again if its format changes: size your buffers here
    }

    public void Process(in AudioBuffers buffers)
    {
        // Called on the audio thread for every block: fill every output, and don't allocate, lock or block
        for (int output = 0; output < buffers.OutputCount; output++)
        {
            if (buffers.InputCount > 0)
                buffers.Input(0).CopyTo(buffers.Output(output));
            else
                buffers.Output(output).Clear();
        }
    }
}
```

Then run it on an **AudioEngine**:

```csharp
var config = new AudioConfig { Driver = "ASIO", Device = "My Interface", BufferSize = 128 };

using var engine = new AudioEngine(config, AudioEngine.PlatformDrivers("MyApp"));

engine.StateChanged += () => Console.WriteLine(engine.State);

await engine.Start();
await engine.Attach(new Passthrough());
```

A null field in an **AudioConfig** means the device's default: its first device, its first input and first two outputs, its current sample rate and its preferred buffer size.

# MIDI

Choose MIDI inputs by name in the configuration (none by default):

```csharp
var config = new AudioConfig { Driver = "ASIO", Device = "My Interface", MidiInputs = ["MPK mini 3"] };
```

Each block's messages are in **buffers.Midi**, in order of their sample offset:

```csharp
foreach (MidiEvent midi in buffers.Midi)
{
    if ((midi.Command == 0x90) && (midi.Data2 > 0))
        NoteOn(midi.Channel, midi.Data1, midi.Data2, midi.Offset);
}
```

Each event has its **Offset** in the block, the **Port** it came from (an index into **AudioFormat.MidiInputs**), and its **Status**, **Data1** and **Data2** bytes. Short messages are passed on; sysex isn't.

With JACK, the MIDI inputs are other programs' MIDI ports, and messages arrive at the sample offsets JACK gives. With the other drivers, they're the system's MIDI inputs: Windows' MIDI devices, on Linux the ALSA sequencer's ports, or on macOS CoreMIDI's sources (both MIDI devices and other programs). Their messages arrive one block late, placed in the block where they arrived in the previous one, so their timing is kept.

A MIDI input that isn't there (a keyboard unplugged) or that another program has open doesn't stop the audio: the device opens without it, and **AudioState.MidiErrors** says why.

Each driver lists its devices (**Devices**) and what a device offers (**Info**: channels, MIDI inputs, sample rates and buffer sizes), for letting the user choose. **SetConfig** moves to a new configuration, and returns the one it uses. **AudioSettings** keeps configurations between runs as JSON: the one in use, and the last one used with each driver (its **For** is what the engine's **lastUsed** wants). Before the user has chosen anything, **AudioEngine.DefaultConfig** is WASAPI's **Default** on Windows, Core Audio's **Default** on macOS, and the internal clock elsewhere. **AudioStatus.Describe** puts an **AudioState** in words for a status line (the device, its rate and buffer size, or what's wrong).

While the configured device is missing, **AudioState.Waiting** is true and the engine looks for it every **DeviceWatchInterval** (two seconds by default; null to not look). Only that device is looked at: with ASIO, only its driver is loaded.

# Settings Panel

**AudioIOSharp.UILayout** is an audio settings panel for [UILayout](https://github.com/mikeoliphant/UILayout) applications (MonoGame): driver, device and its control panel, input and output channels, MIDI inputs, sample rate and buffer size, and a test (a tone, or the inputs looped back) with level meters.

```bash
dotnet add package AudioIOSharp.UILayout
```

```csharp
var panel = new AudioSettingsPanel(engine, myClient, new AudioSettingsPanelOptions
{
    Applied = config => { settings.Remember(config); settings.Save(settingsPath); },
    Close = () => HideSettings(),
});
```

For an application that only plays (a game), **ShowInputs = false** leaves out the input channels: none are opened. Call **panel.Refresh()** when you show it, **panel.Tick(seconds)** every frame, **panel.StopTest()** when you hide it, and **panel.AudioStateChanged(engine.State)** on the UI thread after the engine's **StateChanged** (which isn't raised on it), so MIDI inputs that come and go are shown as they do. Device work runs off the UI thread, so the panel stays responsive while an ASIO driver loads.

# Real-time Tips

- Set **<TieredCompilation>false</TieredCompilation>** in your application's project file. With tiered compilation, the runtime recompiles methods a few seconds after they first run, which can cause dropouts at small buffer sizes.
- Allocating anywhere in your process can pause the audio thread for a garbage collection. Keep allocation low while audio runs, not just in **Process**.

# Requirements

AudioIOSharp needs .NET 10 or newer.

- **ASIO** needs the device's ASIO driver installed. It uses [NAudio](https://github.com/naudio/NAudio)'s ASIO support.
- **WASAPI** is Windows' own audio, on every Windows PC, in shared mode: other programs keep playing, and the device runs at the rate set in Windows' sound settings. Its devices are Windows' outputs, and **Default**, which follows Windows' default output as it changes. Inputs can come from any one of Windows' inputs (**Default input** follows the default); an input has a clock of its own, so its audio is buffered a little (about 10 ms more), and if it drifts from the output's (two separate devices), a few samples are dropped or repeated now and then. The block sizes are the Windows audio engine's periods: 10 ms, or smaller ones where the driver supports Windows 10's low-latency shared mode. It uses NAudio's Core Audio support.
- **ALSA** needs ALSA's library (libasound), which Linux distributions install. It opens sound cards directly, for the lowest latency, so a card that a sound server (PipeWire or PulseAudio) is using is busy: use JACK for those, or stop the server's use of the card. Its audio thread runs at real-time priority when the user may use it (the **audio** group on most distributions); without it, audio still runs, but drops out more easily. Playback is buffered by three periods of the buffer size, which USB devices need; on PCI, PCIe and onboard devices, **new AlsaDriver(periods: 2)** has one period less latency.
- **Core Audio** is macOS's own audio, on every Mac: other programs keep playing. Its devices are the Mac's outputs, and **Default**, which follows the default output as it changes. Inputs can come from any one input device (**Default input** follows the default). An interface's own inputs come in the same callback as its outputs; another device's (a Mac's microphone and speakers are two devices) have a clock of their own, so their audio is buffered a little (about two blocks more), and if it drifts from the output's, a few samples are dropped or repeated now and then. The sample rate is the device's, for every program that uses it: choosing one changes it, and an input device is set to the output's rate. macOS asks the user before a program gets any input: an application needs **NSMicrophoneUsageDescription** in its **Info.plist** (a program run from a terminal uses the terminal's permission), and gets silence without the permission.
- **MIDI** uses Windows' MIDI devices (WinMM) with ASIO, WASAPI and the internal clock, the ALSA sequencer's ports (MIDI devices and other programs) with ALSA and the internal clock on Linux, and CoreMIDI's sources (likewise) with Core Audio and the internal clock on macOS. Before Windows MIDI Services, a Windows MIDI device can be open in only one program at a time; an ALSA sequencer port or a CoreMIDI source can feed several.
- **JACK** needs the JACK client library: [JACK2](https://jackaudio.org/) on Windows, or JACK2 or PipeWire's JACK on Linux. JACK on macOS is untested: it should work with JACK2 (from Homebrew, say). It uses [JackSharpCore](https://github.com/mikeoliphant/JackSharpCore).

# Building

Clone the repository:

```bash
git clone https://github.com/mikeoliphant/AudioIOSharp
```

Then build **AudioIOSharp.slnx**, and run the tests with **dotnet test AudioIOSharp.Tests**.
