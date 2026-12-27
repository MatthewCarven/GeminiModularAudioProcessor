using System.Runtime.InteropServices;

namespace ModularAudioRouter.Core.Plugins;

/// <summary>
/// Byte-exact C-ABI struct definitions for the open-source CLAP 1.2.x audio plugin standard
/// (matching upstream free-audio/clap C headers on 64-bit Windows/Linux/macOS).
/// Uses <see cref="byte"/> for C99 <c>bool</c> across unmanaged Cdecl function pointers for exact ABI compliance.
/// </summary>
public static unsafe class ClapAbi
{
    public const uint VersionMajor = 1;
    public const uint VersionMinor = 2;
    public const uint VersionRevision = 2;

    public const ushort CoreEventSpaceId = 0;

    public const ushort EventNoteOn = 0;
    public const ushort EventNoteOff = 1;
    public const ushort EventNoteChoke = 2;
    public const ushort EventNoteEnd = 3;
    public const ushort EventParamValue = 5;
    public const ushort EventParamMod = 6;

    public const uint EventFlagIsLive = 1u << 0;

    public const int ProcessError = 0;
    public const int ProcessContinue = 1;
    public const int ProcessContinueIfNotQuiet = 2;
    public const int ProcessTail = 3;
    public const int ProcessSleep = 4;

    public const uint ParamIsStepped = 1u << 0;
    public const uint ParamIsHidden = 1u << 2;
    public const uint ParamIsReadOnly = 1u << 3;
    public const uint ParamIsAutomatable = 1u << 5;
    public const uint ParamIsModulatable = 1u << 10;

    public const int NameSize = 256;
    public const int PathSize = 1024;

    public const string PluginFactoryId = "clap.plugin-factory";
    public const string ExtParams = "clap.params";
    public const string ExtState = "clap.state";
    public const string ExtAudioPorts = "clap.audio-ports";
    public const string ExtGui = "clap.gui";
    public const string WindowApiWin32 = "win32";

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapVersion
    {
        public uint Major;
        public uint Minor;
        public uint Revision;

        public static ClapVersion Current => new()
        {
            Major = VersionMajor,
            Minor = VersionMinor,
            Revision = VersionRevision,
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPluginEntry
    {
        public ClapVersion ClapVersion;
        public delegate* unmanaged[Cdecl]<byte*, byte> Init;
        public delegate* unmanaged[Cdecl]<void> Deinit;
        public delegate* unmanaged[Cdecl]<byte*, void*> GetFactory;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPluginDescriptor
    {
        public ClapVersion ClapVersion;
        public byte* Id;
        public byte* Name;
        public byte* Vendor;
        public byte* Url;
        public byte* ManualUrl;
        public byte* SupportUrl;
        public byte* Version;
        public byte* Description;
        public byte** Features;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPluginFactory
    {
        public delegate* unmanaged[Cdecl]<ClapPluginFactory*, uint> GetPluginCount;
        public delegate* unmanaged[Cdecl]<ClapPluginFactory*, uint, ClapPluginDescriptor*> GetPluginDescriptor;
        public delegate* unmanaged[Cdecl]<ClapPluginFactory*, ClapHost*, byte*, ClapPlugin*> CreatePlugin;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapHost
    {
        public ClapVersion ClapVersion;
        public void* HostData;
        public byte* Name;
        public byte* Vendor;
        public byte* Url;
        public byte* Version;
        public delegate* unmanaged[Cdecl]<ClapHost*, byte*, void*> GetExtension;
        public delegate* unmanaged[Cdecl]<ClapHost*, void> RequestRestart;
        public delegate* unmanaged[Cdecl]<ClapHost*, void> RequestProcess;
        public delegate* unmanaged[Cdecl]<ClapHost*, void> RequestCallback;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPlugin
    {
        public ClapPluginDescriptor* Desc;
        public void* PluginData;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte> Init;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, void> Destroy;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, double, uint, uint, byte> Activate;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, void> Deactivate;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte> StartProcessing;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, void> StopProcessing;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, void> Reset;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, ClapProcess*, int> Process;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte*, void*> GetExtension;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, void> OnMainThread;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapAudioBuffer
    {
        public float** Data32;
        public double** Data64;
        public uint ChannelCount;
        public uint Latency;
        public ulong ConstantMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapEventHeader
    {
        public uint Size;
        public uint Time;
        public ushort SpaceId;
        public ushort Type;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapEventNote
    {
        public ClapEventHeader Header;
        public int NoteId;
        public short PortIndex;
        public short Channel;
        public short Key;
        public double Velocity;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapEventParamValue
    {
        public ClapEventHeader Header;
        public uint ParamId;
        public void* Cookie;
        public int NoteId;
        public short PortIndex;
        public short Channel;
        public short Key;
        public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapInputEvents
    {
        public void* Ctx;
        public delegate* unmanaged[Cdecl]<ClapInputEvents*, uint> Size;
        public delegate* unmanaged[Cdecl]<ClapInputEvents*, uint, ClapEventHeader*> Get;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapOutputEvents
    {
        public void* Ctx;
        public delegate* unmanaged[Cdecl]<ClapOutputEvents*, ClapEventHeader*, byte> TryPush;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapProcess
    {
        public long SteadyTime;
        public uint FramesCount;
        public void* Transport;
        public ClapAudioBuffer* AudioInputs;
        public ClapAudioBuffer* AudioOutputs;
        public uint AudioInputsCount;
        public uint AudioOutputsCount;
        public ClapInputEvents* InEvents;
        public ClapOutputEvents* OutEvents;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapParamInfo
    {
        public uint Id;
        public uint Flags;
        public void* Cookie;
        public fixed byte Name[NameSize];
        public fixed byte Module[PathSize];
        public double MinValue;
        public double MaxValue;
        public double DefaultValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPluginParams
    {
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint> Count;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint, ClapParamInfo*, byte> GetInfo;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint, double*, byte> GetValue;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint, double, byte*, uint, byte> ValueToText;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint, byte*, double*, byte> TextToValue;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, ClapInputEvents*, ClapOutputEvents*, void> Flush;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapHostParams
    {
        public delegate* unmanaged[Cdecl]<ClapHost*, uint, void> Rescan;
        public delegate* unmanaged[Cdecl]<ClapHost*, uint, uint, void> Clear;
        public delegate* unmanaged[Cdecl]<ClapHost*, void> RequestFlush;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapIStream
    {
        public void* Ctx;
        public delegate* unmanaged[Cdecl]<ClapIStream*, void*, ulong, long> Read;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapOStream
    {
        public void* Ctx;
        public delegate* unmanaged[Cdecl]<ClapOStream*, void*, ulong, long> Write;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPluginState
    {
        public delegate* unmanaged[Cdecl]<ClapPlugin*, ClapOStream*, byte> Save;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, ClapIStream*, byte> Load;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapHostState
    {
        public delegate* unmanaged[Cdecl]<ClapHost*, void> MarkDirty;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapAudioPortInfo
    {
        public uint Id;
        public fixed byte Name[NameSize];
        public uint Flags;
        public uint ChannelCount;
        public byte* PortType;
        public uint InPlacePair;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPluginAudioPorts
    {
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte, uint> Count;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint, byte, ClapAudioPortInfo*, byte> Get;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapHostAudioPorts
    {
        public delegate* unmanaged[Cdecl]<ClapHost*, uint, byte> IsRescanFlagSupported;
        public delegate* unmanaged[Cdecl]<ClapHost*, uint, void> Rescan;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapWindow
    {
        public byte* Api;
        public nint Handle;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapGuiResizeHints
    {
        public byte CanResizeHorizontally;
        public byte CanResizeVertically;
        public byte PreserveAspectRatio;
        public uint AspectRatioWidth;
        public uint AspectRatioHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapPluginGui
    {
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte*, byte, byte> IsApiSupported;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte**, byte*, byte> GetPreferredApi;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte*, byte, byte> Create;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, void> Destroy;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, double, byte> SetScale;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint*, uint*, byte> GetSize;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte> CanResize;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, ClapGuiResizeHints*, byte> GetResizeHints;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint*, uint*, byte> AdjustSize;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, uint, uint, byte> SetSize;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, ClapWindow*, byte> SetParent;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, ClapWindow*, byte> SetTransient;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte*, void> SuggestTitle;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte> Show;
        public delegate* unmanaged[Cdecl]<ClapPlugin*, byte> Hide;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct ClapHostGui
    {
        public delegate* unmanaged[Cdecl]<ClapHost*, void> ResizeHintsChanged;
        public delegate* unmanaged[Cdecl]<ClapHost*, uint, uint, byte> RequestResize;
        public delegate* unmanaged[Cdecl]<ClapHost*, byte> RequestShow;
        public delegate* unmanaged[Cdecl]<ClapHost*, byte> RequestHide;
        public delegate* unmanaged[Cdecl]<ClapHost*, byte, void> Closed;
    }

    /// <summary>
    /// Fixed-size union storage slot for zero-allocation audio-thread CLAP input events.
    /// </summary>
    [StructLayout(LayoutKind.Explicit)]
    public struct ClapEventSlot
    {
        [FieldOffset(0)] public ClapEventHeader Header;
        [FieldOffset(0)] public ClapEventNote Note;
        [FieldOffset(0)] public ClapEventParamValue ParamValue;
    }
}
