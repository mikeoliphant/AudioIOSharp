using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace AudioIOSharp;

/// <summary>
/// The parts of macOS's Core Audio (its hardware layer, the HAL) the Core Audio driver uses, from Apple's
/// AudioHardware.h, AudioHardwareBase.h and CoreAudioBaseTypes.h. Everything the HAL has (the system, devices, their
/// streams) is an object with an id and properties. Errors are nonzero OSStatus values, four-character codes mostly.
/// </summary>
[SupportedOSPlatform("macos")]
internal static unsafe partial class CoreAudioNative
{
    private const string CoreAudio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    private const uint Utf8 = 0x08000100;

    // ---- Objects, scopes and properties (four-character codes) ------------------------------------------------------

    public const uint SystemObject = 1;

    public const uint ScopeGlobal = ('g' << 24) | ('l' << 16) | ('o' << 8) | 'b';
    public const uint ScopeInput = ('i' << 24) | ('n' << 16) | ('p' << 8) | 't';
    public const uint ScopeOutput = ('o' << 24) | ('u' << 16) | ('t' << 8) | 'p';

    // The system's
    public const uint Devices = ('d' << 24) | ('e' << 16) | ('v' << 8) | '#';
    public const uint DefaultInput = ('d' << 24) | ('I' << 16) | ('n' << 8) | ' ';
    public const uint DefaultOutput = ('d' << 24) | ('O' << 16) | ('u' << 8) | 't';
    public const uint RunLoop = ('r' << 24) | ('n' << 16) | ('l' << 8) | 'p';

    // A device's
    public const uint ObjectName = ('l' << 24) | ('n' << 16) | ('a' << 8) | 'm';
    public const uint IsAlive = ('l' << 24) | ('i' << 16) | ('v' << 8) | 'n';
    public const uint IsHidden = ('h' << 24) | ('i' << 16) | ('d' << 8) | 'n';
    public const uint NominalSampleRate = ('n' << 24) | ('s' << 16) | ('r' << 8) | 't';
    public const uint AvailableSampleRates = ('n' << 24) | ('s' << 16) | ('r' << 8) | '#';
    public const uint BufferFrameSize = ('f' << 24) | ('s' << 16) | ('i' << 8) | 'z';
    public const uint BufferFrameSizeRange = ('f' << 24) | ('s' << 16) | ('z' << 8) | '#';
    public const uint StreamConfiguration = ('s' << 24) | ('l' << 16) | ('a' << 8) | 'y';
    public const uint Streams = ('s' << 24) | ('t' << 16) | ('m' << 8) | '#';
    public const uint StreamUsage = ('s' << 24) | ('u' << 16) | ('s' << 8) | 'e';
    public const uint Latency = ('l' << 24) | ('t' << 16) | ('n' << 8) | 'c';       // A stream's too
    public const uint SafetyOffset = ('s' << 24) | ('a' << 16) | ('f' << 8) | 't';
    public const uint ProcessorOverload = ('o' << 24) | ('v' << 16) | ('e' << 8) | 'r';

    // A stream's
    public const uint VirtualFormat = ('s' << 24) | ('f' << 16) | ('m' << 8) | 't';

    public const uint LinearPcm = ('l' << 24) | ('p' << 16) | ('c' << 8) | 'm';
    public const uint FlagIsFloat = 1;
    public const uint FlagIsBigEndian = 2;

    [StructLayout(LayoutKind.Sequential)]
    public struct PropertyAddress
    {
        public uint Selector;
        public uint Scope;
        public uint Element;    // 0, the main element, for everything here.
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ValueRange
    {
        public double Minimum;
        public double Maximum;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StreamDescription
    {
        public double SampleRate;
        public uint FormatId;
        public uint FormatFlags;
        public uint BytesPerPacket;
        public uint FramesPerPacket;
        public uint BytesPerFrame;
        public uint ChannelsPerFrame;
        public uint BitsPerChannel;
        public uint Reserved;
    }

    // ---- Properties -------------------------------------------------------------------------------------------------

    /// <summary>An object's property; an <see cref="AudioException"/> if it can't be read (the device went away, say).</summary>
    public static T Get<T>(uint obj, uint selector, uint scope = ScopeGlobal) where T : unmanaged
    {
        int status = Read(obj, selector, scope, out T value);

        return status == 0 ? value : throw Error("Core Audio couldn't read a device's settings", status);
    }

    /// <summary>An object's property, or a value to use where it hasn't got it.</summary>
    public static T Get<T>(uint obj, uint selector, uint scope, T otherwise) where T : unmanaged =>
        Read(obj, selector, scope, out T value) == 0 ? value : otherwise;

    private static int Read<T>(uint obj, uint selector, uint scope, out T value) where T : unmanaged
    {
        var address = new PropertyAddress { Selector = selector, Scope = scope };
        uint size = (uint)sizeof(T);
        T read = default;

        int status = AudioObjectGetPropertyData(obj, &address, 0, null, &size, &read);

        value = read;

        return status;
    }

    /// <summary>A property that is a list; empty where the object hasn't got it.</summary>
    public static T[] GetArray<T>(uint obj, uint selector, uint scope = ScopeGlobal) where T : unmanaged
    {
        var address = new PropertyAddress { Selector = selector, Scope = scope };
        uint size;

        if ((AudioObjectGetPropertyDataSize(obj, &address, 0, null, &size) != 0) || (size < sizeof(T)))
            return Array.Empty<T>();

        var values = new T[size / sizeof(T)];

        fixed (T* p = values)
        {
            size = (uint)(values.Length * sizeof(T));

            if (AudioObjectGetPropertyData(obj, &address, 0, null, &size, p) != 0)
                return Array.Empty<T>();
        }

        // The list can have become shorter in between.
        return values[..(int)(size / sizeof(T))];
    }

    public static string GetString(uint obj, uint selector)
    {
        return TakeString(Get<nint>(obj, selector, ScopeGlobal, 0));
    }

    /// <summary>A CFString's text, releasing it; empty for none.</summary>
    public static string TakeString(nint text)
    {
        if (text == 0)
            return "";

        const int Size = 1024;
        byte* buffer = stackalloc byte[Size];

        bool copied = CFStringGetCString(text, buffer, Size, Utf8) != 0;

        CFRelease(text);

        return copied ? Marshal.PtrToStringUTF8((nint)buffer) ?? "" : "";
    }

    /// <summary>A CFString, to be released with <see cref="CFRelease"/>.</summary>
    public static nint MakeString(string text)
    {
        nint utf8 = Marshal.StringToCoTaskMemUTF8(text);
        nint made = CFStringCreateWithCString(0, (byte*)utf8, Utf8);

        Marshal.FreeCoTaskMem(utf8);

        return made;
    }

    /// <summary>Sets a property. Returns the error, 0 for none. A device can take a while to do as it's told (its sample
    /// rate): the property has its new value once it has.</summary>
    public static int Set<T>(uint obj, uint selector, uint scope, T value) where T : unmanaged
    {
        var address = new PropertyAddress { Selector = selector, Scope = scope };

        return AudioObjectSetPropertyData(obj, &address, 0, null, (uint)sizeof(T), &value);
    }

    /// <summary>How many channels a device has in a direction: its streams', together.</summary>
    public static int Channels(uint device, uint scope)
    {
        // An AudioBufferList. Longs, so it's aligned for the pointers in it.
        long[] list = GetArray<long>(device, StreamConfiguration, scope);

        if (list.Length == 0)
            return 0;

        fixed (long* p = list)
            return new CoreAudioBuffers(p).Channels;
    }

    public static AudioException Error(string what, int status)
    {
        Span<char> code = stackalloc char[4];
        bool printable = true;

        for (int i = 0; i < 4; i++)
        {
            code[i] = (char)((status >> (24 - (8 * i))) & 0xFF);
            printable &= (code[i] >= ' ') && (code[i] <= '~');
        }

        string error = printable ? $"'{code}'" : status.ToString();

        return new AudioException(AudioErrorKind.Unavailable, $"{what} (error {error}).");
    }

    // ---- The calls --------------------------------------------------------------------------------------------------

    [LibraryImport(CoreAudio)]
    private static partial int AudioObjectGetPropertyDataSize(uint obj, PropertyAddress* address, uint qualifierSize, void* qualifier, uint* size);

    [LibraryImport(CoreAudio)]
    private static partial int AudioObjectGetPropertyData(uint obj, PropertyAddress* address, uint qualifierSize, void* qualifier, uint* size, void* data);

    [LibraryImport(CoreAudio)]
    public static partial int AudioObjectSetPropertyData(uint obj, PropertyAddress* address, uint qualifierSize, void* qualifier, uint size, void* data);

    [LibraryImport(CoreAudio)]
    public static partial int AudioObjectAddPropertyListener(uint obj, PropertyAddress* address,
        delegate* unmanaged[Cdecl]<uint, uint, PropertyAddress*, nint, int> listener, nint clientData);

    [LibraryImport(CoreAudio)]
    public static partial int AudioObjectRemovePropertyListener(uint obj, PropertyAddress* address,
        delegate* unmanaged[Cdecl]<uint, uint, PropertyAddress*, nint, int> listener, nint clientData);

    // The callback's arguments: device, now, input, input time, output, output time, client data.
    [LibraryImport(CoreAudio)]
    public static partial int AudioDeviceCreateIOProcID(uint device,
        delegate* unmanaged[Cdecl]<uint, void*, void*, void*, void*, void*, nint, int> callback, nint clientData, nint* procId);

    [LibraryImport(CoreAudio)]
    public static partial int AudioDeviceDestroyIOProcID(uint device, nint procId);

    [LibraryImport(CoreAudio)]
    public static partial int AudioDeviceStart(uint device, nint procId);

    [LibraryImport(CoreAudio)]
    public static partial int AudioDeviceStop(uint device, nint procId);

    [LibraryImport(CoreFoundation)]
    private static partial byte CFStringGetCString(nint text, byte* buffer, nint size, uint encoding);

    [LibraryImport(CoreFoundation)]
    private static partial nint CFStringCreateWithCString(nint allocator, byte* text, uint encoding);

    [LibraryImport(CoreFoundation)]
    public static partial void CFRelease(nint obj);
}
