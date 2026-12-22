# Credits

AudioIOSharp builds on other people's work. AudioIOSharp itself is MIT licensed (see `LICENSE`); each dependency keeps its own license, given below.

## Dependencies

### NuGet packages

- [JackSharpCore](https://github.com/mikeoliphant/JackSharpCore) (`JackSharpCore`; MIT): a .NET wrapper of the JACK audio library, for the JACK driver. It's a fork of [JackSharp](https://github.com/residuum/JackSharp) by Thomas Mayer, by way of [h3ll5ur7er/JackSharp](https://github.com/h3ll5ur7er/JackSharp)'s move to .NET Core. Its process callback hands out spans of JACK's own buffers, which AudioIOSharp passes on to clients without copying.
- [NAudio](https://github.com/naudio/NAudio) by Mark Heath (`NAudio.Asio`, with `NAudio.Core`; MIT): the ASIO driver. Its `AsioDevice` duplex mode runs one callback per buffer with each channel as a float span, converting to and from the driver's native sample format, and reports driver resets, resyncs and latency changes. It calls ASIO drivers through its own COM interop, and includes no Steinberg ASIO SDK code. ASIO is a trademark of Steinberg Media Technologies GmbH. Its Core Audio wrappers (`NAudio.Wasapi`) are the WASAPI driver's way to Windows' audio endpoints: device lists, shared-mode clients (with automatic stream routing for the default devices) and their render and capture buffers; the stream's thread and buffers are AudioIOSharp's own.
- [UILayout](https://github.com/mikeoliphant/UILayout) (`UILayout.MonoGame`; MPL 2.0): AudioIOSharp.UILayout's settings panel is built of its controls (drop-downs, check lists, sections, level bars) on its MonoGame backend. It's AudioIOSharp's author's own, and brings [MonoGame](https://github.com/MonoGame/MonoGame) with it; its packages carry their own license and notices.
- [xUnit.net](https://github.com/xunit/xunit) by James Newkirk and Brad Wilson (`xunit`, `xunit.runner.visualstudio`; Apache 2.0) and the [.NET test SDK](https://github.com/microsoft/vstest) (`Microsoft.NET.Test.Sdk`; MIT): the tests only.

### At run time

- [ALSA](https://www.alsa-project.org/): the ALSA driver loads ALSA's library (libasound) installed on the system. It isn't part of AudioIOSharp, and isn't distributed with it.
- Core Audio and CoreMIDI: the Core Audio driver and the MIDI inputs on macOS call its own frameworks (CoreAudio, CoreMIDI, CoreFoundation).
- [JACK](https://jackaudio.org/): the JACK driver loads the JACK client library installed on the system (JACK2, or PipeWire's JACK on Linux). It isn't part of AudioIOSharp, and isn't distributed with it.
- ASIO drivers are the device makers', installed with their devices.

## Origins

- [SpiceForge](https://github.com/mikeoliphant/SpiceForge) (MIT): AudioIOSharp started as SpiceForge's audio layer, and its design comes from what SpiceForge learned running circuit simulations in real time on audio devices: one STA thread for every ASIO driver call, recovering from driver resets, abandoning (rather than disposing) an ASIO device whose reset failed, a JACK client that stays in the graph, falling back to the internal clock, and running without tiered compilation. SpiceForge's `DesignDocs/LessonsLearned.md` (Audio I/O) has the measurements behind them.
