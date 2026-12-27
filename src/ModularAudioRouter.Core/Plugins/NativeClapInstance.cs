using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ModularAudioRouter.Core.Plugins;

/// <summary>
/// Real native 64-bit CLAP 1.2 audio plugin host instance.
/// Implements zero-allocation real-time audio processing, sample-accurate Note/Param events,
/// <c>clap.params</c> discovery &amp; text formatting, <c>clap.state</c> save/load, <c>clap.audio-ports</c>,
/// and optional native Win32 <c>clap.gui</c> plugin editor windows.
/// </summary>
public sealed unsafe class NativeClapInstance : IClapHostInstance
{
    private const int MaxEventsPerBlock = 64;
    private const int MaxExtraChannels = 8;

    private readonly ClapLibraryHandle _library;
    private readonly GCHandle _selfHandle;
    private readonly Dictionary<uint, double> _cachedParamValues = [];
    private readonly Dictionary<uint, nint> _paramCookies = [];
    private readonly ConcurrentQueue<(uint ParamId, double Value)> _uiParamChanges = new();
    private readonly List<ClapParameterDescriptor> _parameters = [];

    private ClapAbi.ClapHost* _host;
    private ClapAbi.ClapHostParams* _hostParams;
    private ClapAbi.ClapHostState* _hostState;
    private ClapAbi.ClapHostGui* _hostGui;
    private ClapAbi.ClapHostAudioPorts* _hostAudioPorts;
    private nint _hostNameUtf8, _hostVendorUtf8, _hostUrlUtf8, _hostVersionUtf8, _win32ApiUtf8;

    private ClapAbi.ClapPlugin* _plugin;
    private ClapAbi.ClapPluginParams* _pluginParams;
    private ClapAbi.ClapPluginState* _pluginState;
    private ClapAbi.ClapPluginAudioPorts* _pluginAudioPorts;
    private ClapAbi.ClapPluginGui* _pluginGui;

    // Pre-allocated native audio + event buffers (zero allocations on audio thread!)
    private float** _inChannelPtrs;
    private float** _outChannelPtrs;
    private float* _inBlockStorage;
    private float* _outBlockStorage;
    private int _allocatedFrames;
    private int _inputChannels = 2;
    private int _outputChannels = 2;
    private bool _hasAudioInputPort = true;
    private bool _hasAudioOutputPort = true;

    private ClapAbi.ClapEventSlot* _eventSlots;
    private uint _eventCount;
    private ClapAbi.ClapInputEvents _inEventsStruct;
    private ClapAbi.ClapOutputEvents _outEventsStruct;
    private long _steadyTime;

    private int _sampleRate = 48000;
    private int _maxBlockSize = 256;
    private bool _isActive;
    private bool _isProcessing;
    private volatile bool _mainThreadCallbackRequested;
    private volatile bool _restartRequested;
    private volatile bool _paramRescanRequested;
    private bool _disposed;

    // Optional native Win32 GUI state
    private Win32ClapWindow? _guiWindow;
    private bool _guiCreated;
    private bool _guiIsFloating;

    public ClapPluginDescriptorInfo Descriptor { get; }
    public IReadOnlyList<ClapParameterDescriptor> Parameters => _parameters;
    public bool SupportsNativeGui => _pluginGui != null && OperatingSystem.IsWindows();
    public bool IsNativeGuiOpen => _guiCreated;
    public bool IsNativeGuiFloating => _guiIsFloating;

    private NativeClapInstance(ClapLibraryHandle library, ClapPluginDescriptorInfo descriptor)
    {
        _library = library;
        Descriptor = descriptor;
        _selfHandle = GCHandle.Alloc(this, GCHandleType.Normal);
    }

    public static NativeClapInstance? TryLoad(string filePath, string? preferredPluginId, int sampleRate, int blockSize, out string? error)
    {
        error = null;
        ClapLibraryHandle? lib = ClapLibraryPool.Acquire(filePath, out error);
        if (lib is null) return null;

        try
        {
            ClapAbi.ClapPluginFactory* factory = lib.Factory;
            if (factory == null || factory->GetPluginCount == null || factory->GetPluginDescriptor == null || factory->CreatePlugin == null)
            {
                error = "CLAP factory is missing required functions.";
                lib.Dispose();
                return null;
            }

            uint count = factory->GetPluginCount(factory);
            if (count == 0)
            {
                error = "CLAP library contains 0 plugins.";
                lib.Dispose();
                return null;
            }

            ClapPluginDescriptorInfo? chosen = null;
            for (uint i = 0; i < count; i++)
            {
                ClapAbi.ClapPluginDescriptor* d = factory->GetPluginDescriptor(factory, i);
                if (d == null) continue;
                string id = ClapPluginScanner.ReadUtf8(d->Id);
                string name = ClapPluginScanner.ReadUtf8(d->Name);
                if (string.IsNullOrWhiteSpace(id)) continue;

                var info = new ClapPluginDescriptorInfo(
                    filePath,
                    id,
                    string.IsNullOrWhiteSpace(name) ? id : name,
                    ClapPluginScanner.ReadUtf8(d->Vendor),
                    ClapPluginScanner.ReadUtf8(d->Version),
                    ClapPluginScanner.ReadUtf8(d->Description),
                    false);

                if (string.IsNullOrWhiteSpace(preferredPluginId) ||
                    string.Equals(id, preferredPluginId, StringComparison.Ordinal))
                {
                    chosen = info;
                    break;
                }
            }

            if (chosen is null)
            {
                error = $"Plugin ID '{preferredPluginId}' not found in '{Path.GetFileName(filePath)}'.";
                lib.Dispose();
                return null;
            }

            var instance = new NativeClapInstance(lib, chosen);
            if (!instance.InitializeNative(sampleRate, blockSize, out error))
            {
                instance.Dispose();
                return null;
            }

            return instance;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            lib.Dispose();
            return null;
        }
    }

    private bool InitializeNative(int sampleRate, int blockSize, out string? error)
    {
        error = null;
        _sampleRate = Math.Max(8000, sampleRate);
        _maxBlockSize = Math.Max(64, blockSize);

        _hostNameUtf8 = Marshal.StringToCoTaskMemUTF8("Gemini Modular Audio Router");
        _hostVendorUtf8 = Marshal.StringToCoTaskMemUTF8("Gemini Audio");
        _hostUrlUtf8 = Marshal.StringToCoTaskMemUTF8("https://github.com/MatthewCarven/GeminiModularAudioProcessor");
        _hostVersionUtf8 = Marshal.StringToCoTaskMemUTF8("1.4.0");
        _win32ApiUtf8 = Marshal.StringToCoTaskMemUTF8(ClapAbi.WindowApiWin32);

        _hostParams = (ClapAbi.ClapHostParams*)NativeMemory.AllocZeroed((nuint)sizeof(ClapAbi.ClapHostParams));
        _hostParams->Rescan = &HostParamsRescan;
        _hostParams->Clear = &HostParamsClear;
        _hostParams->RequestFlush = &HostParamsRequestFlush;

        _hostState = (ClapAbi.ClapHostState*)NativeMemory.AllocZeroed((nuint)sizeof(ClapAbi.ClapHostState));
        _hostState->MarkDirty = &HostStateMarkDirty;

        _hostGui = (ClapAbi.ClapHostGui*)NativeMemory.AllocZeroed((nuint)sizeof(ClapAbi.ClapHostGui));
        _hostGui->ResizeHintsChanged = &HostGuiResizeHintsChanged;
        _hostGui->RequestResize = &HostGuiRequestResize;
        _hostGui->RequestShow = &HostGuiRequestShow;
        _hostGui->RequestHide = &HostGuiRequestHide;
        _hostGui->Closed = &HostGuiClosed;

        _hostAudioPorts = (ClapAbi.ClapHostAudioPorts*)NativeMemory.AllocZeroed((nuint)sizeof(ClapAbi.ClapHostAudioPorts));
        _hostAudioPorts->IsRescanFlagSupported = &HostAudioPortsIsRescanFlagSupported;
        _hostAudioPorts->Rescan = &HostAudioPortsRescan;

        _host = (ClapAbi.ClapHost*)NativeMemory.AllocZeroed((nuint)sizeof(ClapAbi.ClapHost));
        _host->ClapVersion = ClapAbi.ClapVersion.Current;
        _host->HostData = (void*)GCHandle.ToIntPtr(_selfHandle);
        _host->Name = (byte*)_hostNameUtf8;
        _host->Vendor = (byte*)_hostVendorUtf8;
        _host->Url = (byte*)_hostUrlUtf8;
        _host->Version = (byte*)_hostVersionUtf8;
        _host->GetExtension = &HostGetExtension;
        _host->RequestRestart = &HostRequestRestart;
        _host->RequestProcess = &HostRequestProcess;
        _host->RequestCallback = &HostRequestCallback;

        _eventSlots = (ClapAbi.ClapEventSlot*)NativeMemory.AllocZeroed((nuint)(sizeof(ClapAbi.ClapEventSlot) * MaxEventsPerBlock));
        _inEventsStruct = new ClapAbi.ClapInputEvents
        {
            Ctx = (void*)GCHandle.ToIntPtr(_selfHandle),
            Size = &InEventsSize,
            Get = &InEventsGet,
        };
        _outEventsStruct = new ClapAbi.ClapOutputEvents
        {
            Ctx = (void*)GCHandle.ToIntPtr(_selfHandle),
            TryPush = &OutEventsTryPush,
        };

        nint idUtf8 = Marshal.StringToCoTaskMemUTF8(Descriptor.PluginId);
        try
        {
            _plugin = _library.Factory->CreatePlugin(_library.Factory, _host, (byte*)idUtf8);
        }
        finally
        {
            Marshal.FreeCoTaskMem(idUtf8);
        }

        if (_plugin == null || _plugin->Init == null || _plugin->Process == null)
        {
            error = "CLAP create_plugin() failed.";
            return false;
        }

        if (_plugin->Init(_plugin) == 0)
        {
            error = "CLAP plugin->init() returned false.";
            return false;
        }

        if (_plugin->GetExtension != null)
        {
            _pluginParams = (ClapAbi.ClapPluginParams*)QueryPluginExtension(ClapAbi.ExtParams);
            _pluginState = (ClapAbi.ClapPluginState*)QueryPluginExtension(ClapAbi.ExtState);
            _pluginAudioPorts = (ClapAbi.ClapPluginAudioPorts*)QueryPluginExtension(ClapAbi.ExtAudioPorts);
            _pluginGui = (ClapAbi.ClapPluginGui*)QueryPluginExtension(ClapAbi.ExtGui);
        }

        ProbeAudioPorts();
        RescanParameters();
        AllocateAudioBuffers(_maxBlockSize);

        return ActivatePlugin(out error);
    }

    private void* QueryPluginExtension(string extId)
    {
        if (_plugin == null || _plugin->GetExtension == null) return null;
        nint ptr = Marshal.StringToCoTaskMemUTF8(extId);
        try
        {
            return _plugin->GetExtension(_plugin, (byte*)ptr);
        }
        finally
        {
            Marshal.FreeCoTaskMem(ptr);
        }
    }

    private void ProbeAudioPorts()
    {
        _hasAudioInputPort = true;
        _hasAudioOutputPort = true;
        _inputChannels = 2;
        _outputChannels = 2;

        if (_pluginAudioPorts == null || _pluginAudioPorts->Count == null) return;

        uint inCount = _pluginAudioPorts->Count(_plugin, 1);
        uint outCount = _pluginAudioPorts->Count(_plugin, 0);
        _hasAudioInputPort = inCount > 0;
        _hasAudioOutputPort = outCount > 0;

        if (_pluginAudioPorts->Get != null)
        {
            ClapAbi.ClapAudioPortInfo info = default;
            if (inCount > 0 && _pluginAudioPorts->Get(_plugin, 0, 1, &info) != 0)
            {
                _inputChannels = Math.Clamp((int)info.ChannelCount, 1, MaxExtraChannels);
            }
            if (outCount > 0 && _pluginAudioPorts->Get(_plugin, 0, 0, &info) != 0)
            {
                _outputChannels = Math.Clamp((int)info.ChannelCount, 1, MaxExtraChannels);
            }
        }
    }

    private void RescanParameters()
    {
        _parameters.Clear();
        _paramCookies.Clear();
        if (_pluginParams == null || _pluginParams->Count == null || _pluginParams->GetInfo == null) return;

        uint count = Math.Min(512u, _pluginParams->Count(_plugin));
        ClapAbi.ClapParamInfo info = default;
        for (uint i = 0; i < count; i++)
        {
            if (_pluginParams->GetInfo(_plugin, i, &info) == 0) continue;
            if ((info.Flags & ClapAbi.ParamIsHidden) != 0) continue;

            string name = ClapPluginScanner.ReadFixedUtf8(info.Name, ClapAbi.NameSize);
            string modPath = ClapPluginScanner.ReadFixedUtf8(info.Module, ClapAbi.PathSize);
            if (string.IsNullOrWhiteSpace(name)) name = $"Param #{info.Id}";

            double min = double.IsFinite(info.MinValue) ? info.MinValue : 0.0;
            double max = double.IsFinite(info.MaxValue) && info.MaxValue > min ? info.MaxValue : min + 1.0;
            double def = double.IsFinite(info.DefaultValue) ? Math.Clamp(info.DefaultValue, min, max) : min;

            var desc = new ClapParameterDescriptor(
                info.Id,
                name,
                modPath,
                min,
                max,
                def,
                (info.Flags & ClapAbi.ParamIsStepped) != 0,
                (info.Flags & ClapAbi.ParamIsReadOnly) != 0,
                (nint)info.Cookie);

            _parameters.Add(desc);
            _paramCookies[info.Id] = (nint)info.Cookie;

            double current = def;
            if (_pluginParams->GetValue != null && _pluginParams->GetValue(_plugin, info.Id, &current) != 0 && double.IsFinite(current))
            {
                _cachedParamValues[info.Id] = Math.Clamp(current, min, max);
            }
            else
            {
                _cachedParamValues[info.Id] = def;
            }
        }
    }

    private void AllocateAudioBuffers(int maxFrames)
    {
        FreeAudioBuffers();
        _allocatedFrames = Math.Max(64, maxFrames);
        int chIn = Math.Max(2, _inputChannels);
        int chOut = Math.Max(2, _outputChannels);

        _inChannelPtrs = (float**)NativeMemory.AllocZeroed((nuint)(sizeof(float*) * chIn));
        _outChannelPtrs = (float**)NativeMemory.AllocZeroed((nuint)(sizeof(float*) * chOut));
        _inBlockStorage = (float*)NativeMemory.AllocZeroed((nuint)(sizeof(float) * _allocatedFrames * chIn));
        _outBlockStorage = (float*)NativeMemory.AllocZeroed((nuint)(sizeof(float) * _allocatedFrames * chOut));

        for (int c = 0; c < chIn; c++) _inChannelPtrs[c] = _inBlockStorage + c * _allocatedFrames;
        for (int c = 0; c < chOut; c++) _outChannelPtrs[c] = _outBlockStorage + c * _allocatedFrames;
    }

    private void FreeAudioBuffers()
    {
        if (_inChannelPtrs != null) { NativeMemory.Free(_inChannelPtrs); _inChannelPtrs = null; }
        if (_outChannelPtrs != null) { NativeMemory.Free(_outChannelPtrs); _outChannelPtrs = null; }
        if (_inBlockStorage != null) { NativeMemory.Free(_inBlockStorage); _inBlockStorage = null; }
        if (_outBlockStorage != null) { NativeMemory.Free(_outBlockStorage); _outBlockStorage = null; }
        _allocatedFrames = 0;
    }

    private bool ActivatePlugin(out string? error)
    {
        error = null;
        if (_plugin == null) return false;
        DeactivatePlugin();

        if (_plugin->Activate != null && _plugin->Activate(_plugin, _sampleRate, 1u, (uint)_allocatedFrames) == 0)
        {
            error = "CLAP plugin->activate() failed.";
            return false;
        }
        _isActive = true;
        return true;
    }

    private void DeactivatePlugin()
    {
        if (_plugin == null || !_isActive) return;
        if (_isProcessing && _plugin->StopProcessing != null)
        {
            try { _plugin->StopProcessing(_plugin); } catch { }
            _isProcessing = false;
        }
        if (_plugin->Deactivate != null)
        {
            try { _plugin->Deactivate(_plugin); } catch { }
        }
        _isActive = false;
    }

    public void Prepare(int sampleRate, int maxBlockSize)
    {
        int sr = Math.Max(8000, sampleRate);
        int bs = Math.Max(64, maxBlockSize);
        if (sr == _sampleRate && bs <= _allocatedFrames && _isActive) return;

        _sampleRate = sr;
        _maxBlockSize = bs;
        DeactivatePlugin();
        AllocateAudioBuffers(Math.Max(bs, 512));
        ActivatePlugin(out _);
    }

    public void Reset()
    {
        if (_plugin != null && _isActive && _plugin->Reset != null)
        {
            _plugin->Reset(_plugin);
        }
    }

    public void Process(
        ReadOnlySpan<float> inL,
        ReadOnlySpan<float> inR,
        Span<float> outL,
        Span<float> outR,
        ReadOnlySpan<ClapPendingEvent> events,
        int frames)
    {
        if (_disposed || _plugin == null || !_isActive || frames <= 0 || frames > _allocatedFrames)
        {
            inL.Slice(0, frames).CopyTo(outL);
            inR.Slice(0, frames).CopyTo(outR);
            return;
        }

        if (!_isProcessing)
        {
            if (_plugin->StartProcessing != null)
            {
                _plugin->StartProcessing(_plugin);
            }
            _isProcessing = true;
        }

        // Copy audio inputs into pre-allocated planar native channel buffers (zero allocations)
        int chIn = Math.Max(2, _inputChannels);
        int chOut = Math.Max(2, _outputChannels);
        inL.Slice(0, frames).CopyTo(new Span<float>(_inChannelPtrs[0], frames));
        if (chIn > 1) inR.Slice(0, frames).CopyTo(new Span<float>(_inChannelPtrs[1], frames));
        for (int c = 2; c < chIn; c++) new Span<float>(_inChannelPtrs[c], frames).Clear();
        for (int c = 0; c < chOut; c++) new Span<float>(_outChannelPtrs[c], frames).Clear();

        // Populate zero-allocation native CLAP input event list
        uint evIdx = 0;
        while (evIdx < MaxEventsPerBlock && _uiParamChanges.TryDequeue(out var uiChange))
        {
            _paramCookies.TryGetValue(uiChange.ParamId, out nint cookie);
            WriteParamEvent(_eventSlots + evIdx, 0, uiChange.ParamId, cookie, uiChange.Value);
            evIdx++;
        }

        for (int i = 0; i < events.Length && evIdx < MaxEventsPerBlock; i++)
        {
            ClapPendingEvent ev = events[i];
            uint sampleOffset = Math.Min(ev.SampleOffset, (uint)(frames - 1));
            switch (ev.Kind)
            {
                case ClapPendingEventKind.NoteOn:
                    WriteNoteEvent(_eventSlots + evIdx, sampleOffset, ClapAbi.EventNoteOn, ev.NoteKey, ev.Velocity);
                    evIdx++;
                    break;
                case ClapPendingEventKind.NoteOff:
                    WriteNoteEvent(_eventSlots + evIdx, sampleOffset, ClapAbi.EventNoteOff, ev.NoteKey, 0.0);
                    evIdx++;
                    break;
                case ClapPendingEventKind.ParamValue:
                    WriteParamEvent(_eventSlots + evIdx, sampleOffset, ev.ParamId, ev.ParamCookie, ev.ParamValue);
                    evIdx++;
                    break;
            }
        }
        _eventCount = evIdx;

        ClapAbi.ClapAudioBuffer inBuf = new()
        {
            Data32 = _inChannelPtrs,
            Data64 = null,
            ChannelCount = (uint)_inputChannels,
            Latency = 0,
            ConstantMask = 0,
        };
        ClapAbi.ClapAudioBuffer outBuf = new()
        {
            Data32 = _outChannelPtrs,
            Data64 = null,
            ChannelCount = (uint)_outputChannels,
            Latency = 0,
            ConstantMask = 0,
        };

        fixed (ClapAbi.ClapInputEvents* inEvPtr = &_inEventsStruct)
        fixed (ClapAbi.ClapOutputEvents* outEvPtr = &_outEventsStruct)
        {
            ClapAbi.ClapProcess proc = new()
            {
                SteadyTime = _steadyTime,
                FramesCount = (uint)frames,
                Transport = null,
                AudioInputs = _hasAudioInputPort ? &inBuf : null,
                AudioOutputs = _hasAudioOutputPort ? &outBuf : null,
                AudioInputsCount = _hasAudioInputPort ? 1u : 0u,
                AudioOutputsCount = _hasAudioOutputPort ? 1u : 0u,
                InEvents = inEvPtr,
                OutEvents = outEvPtr,
            };

            int status = _plugin->Process(_plugin, &proc);
            _steadyTime += frames;

            if (status == ClapAbi.ProcessError || !_hasAudioOutputPort)
            {
                outL.Slice(0, frames).Clear();
                outR.Slice(0, frames).Clear();
                return;
            }
        }

        new ReadOnlySpan<float>(_outChannelPtrs[0], frames).CopyTo(outL);
        if (_outputChannels > 1)
        {
            new ReadOnlySpan<float>(_outChannelPtrs[1], frames).CopyTo(outR);
        }
        else
        {
            new ReadOnlySpan<float>(_outChannelPtrs[0], frames).CopyTo(outR);
        }
    }

    private static void WriteNoteEvent(ClapAbi.ClapEventSlot* slot, uint time, ushort type, int key, double velocity)
    {
        slot->Note = new ClapAbi.ClapEventNote
        {
            Header = new ClapAbi.ClapEventHeader
            {
                Size = (uint)sizeof(ClapAbi.ClapEventNote),
                Time = time,
                SpaceId = ClapAbi.CoreEventSpaceId,
                Type = type,
                Flags = ClapAbi.EventFlagIsLive,
            },
            NoteId = -1,
            PortIndex = 0,
            Channel = 0,
            Key = (short)Math.Clamp(key, 0, 127),
            Velocity = Math.Clamp(velocity, 0.0, 1.0),
        };
    }

    private static void WriteParamEvent(ClapAbi.ClapEventSlot* slot, uint time, uint paramId, nint cookie, double value)
    {
        slot->ParamValue = new ClapAbi.ClapEventParamValue
        {
            Header = new ClapAbi.ClapEventHeader
            {
                Size = (uint)sizeof(ClapAbi.ClapEventParamValue),
                Time = time,
                SpaceId = ClapAbi.CoreEventSpaceId,
                Type = ClapAbi.EventParamValue,
                Flags = ClapAbi.EventFlagIsLive,
            },
            ParamId = paramId,
            Cookie = (void*)cookie,
            NoteId = -1,
            PortIndex = -1,
            Channel = -1,
            Key = -1,
            Value = value,
        };
    }

    public double GetParameterValue(uint paramId)
    {
        lock (_cachedParamValues)
        {
            return _cachedParamValues.TryGetValue(paramId, out double v) ? v : 0.0;
        }
    }

    public void SetParameterValue(uint paramId, double value)
    {
        lock (_cachedParamValues)
        {
            _cachedParamValues[paramId] = value;
        }
        _uiParamChanges.Enqueue((paramId, value));
    }

    public string FormatParameterValue(uint paramId, double value)
    {
        if (_pluginParams != null && _pluginParams->ValueToText != null)
        {
            byte* textBuf = stackalloc byte[128];
            if (_pluginParams->ValueToText(_plugin, paramId, value, textBuf, 128u) != 0)
            {
                string txt = ClapPluginScanner.ReadFixedUtf8(textBuf, 128);
                if (!string.IsNullOrWhiteSpace(txt)) return txt;
            }
        }
        return $"{value:0.###}";
    }

    public byte[]? SaveState()
    {
        if (_plugin == null || _pluginState == null || _pluginState->Save == null) return null;

        using var ms = new MemoryStream();
        GCHandle streamHandle = GCHandle.Alloc(ms, GCHandleType.Normal);
        try
        {
            ClapAbi.ClapOStream ostream = new()
            {
                Ctx = (void*)GCHandle.ToIntPtr(streamHandle),
                Write = &OStreamWrite,
            };
            if (_pluginState->Save(_plugin, &ostream) == 0) return null;
            return ms.ToArray();
        }
        finally
        {
            streamHandle.Free();
        }
    }

    public bool LoadState(ReadOnlySpan<byte> stateBytes)
    {
        if (_plugin == null || _pluginState == null || _pluginState->Load == null || stateBytes.IsEmpty) return false;

        using var ms = new MemoryStream(stateBytes.ToArray());
        GCHandle streamHandle = GCHandle.Alloc(ms, GCHandleType.Normal);
        try
        {
            ClapAbi.ClapIStream istream = new()
            {
                Ctx = (void*)GCHandle.ToIntPtr(streamHandle),
                Read = &IStreamRead,
            };
            bool ok = _pluginState->Load(_plugin, &istream) != 0;
            if (ok) RescanParameters();
            return ok;
        }
        finally
        {
            streamHandle.Free();
        }
    }

    public bool OpenNativeGui(string windowTitle)
    {
        if (!SupportsNativeGui || _plugin == null || _pluginGui == null) return false;
        if (_guiCreated) return true;

        try
        {
            byte* win32Api = (byte*)_win32ApiUtf8;
            bool embeddedOk = _pluginGui->IsApiSupported != null && _pluginGui->IsApiSupported(_plugin, win32Api, 0) != 0;
            bool floatingOk = !embeddedOk && _pluginGui->IsApiSupported != null && _pluginGui->IsApiSupported(_plugin, win32Api, 1) != 0;
            if (!embeddedOk && !floatingOk) return false;

            bool isFloating = !embeddedOk;
            if (_pluginGui->Create == null || _pluginGui->Create(_plugin, win32Api, isFloating ? (byte)1 : (byte)0) == 0)
            {
                return false;
            }
            _guiCreated = true;
            _guiIsFloating = isFloating;

            if (isFloating)
            {
                if (_pluginGui->SuggestTitle != null)
                {
                    nint tPtr = Marshal.StringToCoTaskMemUTF8(windowTitle);
                    try { _pluginGui->SuggestTitle(_plugin, (byte*)tPtr); }
                    finally { Marshal.FreeCoTaskMem(tPtr); }
                }
            }
            else
            {
                uint w = 720, h = 480;
                if (_pluginGui->GetSize != null) _pluginGui->GetSize(_plugin, &w, &h);
                bool canResize = _pluginGui->CanResize != null && _pluginGui->CanResize(_plugin) != 0;

                var win = new Win32ClapWindow();
                if (!win.Create(windowTitle, w, h, canResize))
                {
                    CloseNativeGui();
                    return false;
                }
                win.OnResized = (nw, nh) =>
                {
                    if (_pluginGui != null && _pluginGui->SetSize != null && canResize)
                    {
                        uint aw = nw, ah = nh;
                        if (_pluginGui->AdjustSize != null) _pluginGui->AdjustSize(_plugin, &aw, &ah);
                        _pluginGui->SetSize(_plugin, aw, ah);
                    }
                };
                _guiWindow = win;

                ClapAbi.ClapWindow cw = new() { Api = win32Api, Handle = win.Hwnd };
                if (_pluginGui->SetParent != null && _pluginGui->SetParent(_plugin, &cw) == 0)
                {
                    CloseNativeGui();
                    return false;
                }
                win.Show();
            }

            if (_pluginGui->Show != null) _pluginGui->Show(_plugin);
            return true;
        }
        catch
        {
            CloseNativeGui();
            return false;
        }
    }

    public void CloseNativeGui()
    {
        if (_guiCreated && _plugin != null && _pluginGui != null)
        {
            try { if (_pluginGui->Hide != null) _pluginGui->Hide(_plugin); } catch { }
            try { if (_pluginGui->Destroy != null) _pluginGui->Destroy(_plugin); } catch { }
        }
        _guiCreated = false;
        _guiIsFloating = false;
        _guiWindow?.Dispose();
        _guiWindow = null;
    }

    public void PollMainThread()
    {
        if (_disposed || _plugin == null) return;

        if (_guiWindow is not null)
        {
            _guiWindow.PumpMessages();
            if (_guiWindow.CloseRequested)
            {
                CloseNativeGui();
            }
        }

        if (_mainThreadCallbackRequested)
        {
            _mainThreadCallbackRequested = false;
            if (_plugin->OnMainThread != null)
            {
                try { _plugin->OnMainThread(_plugin); } catch { }
            }
        }

        if (_restartRequested)
        {
            _restartRequested = false;
            DeactivatePlugin();
            ProbeAudioPorts();
            AllocateAudioBuffers(_maxBlockSize);
            ActivatePlugin(out _);
        }

        if (_paramRescanRequested)
        {
            _paramRescanRequested = false;
            RescanParameters();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        CloseNativeGui();
        DeactivatePlugin();

        if (_plugin != null && _plugin->Destroy != null)
        {
            try { _plugin->Destroy(_plugin); } catch { }
            _plugin = null;
        }

        FreeAudioBuffers();

        if (_eventSlots != null) { NativeMemory.Free(_eventSlots); _eventSlots = null; }
        if (_host != null) { NativeMemory.Free(_host); _host = null; }
        if (_hostParams != null) { NativeMemory.Free(_hostParams); _hostParams = null; }
        if (_hostState != null) { NativeMemory.Free(_hostState); _hostState = null; }
        if (_hostGui != null) { NativeMemory.Free(_hostGui); _hostGui = null; }
        if (_hostAudioPorts != null) { NativeMemory.Free(_hostAudioPorts); _hostAudioPorts = null; }

        if (_hostNameUtf8 != 0) { Marshal.FreeCoTaskMem(_hostNameUtf8); _hostNameUtf8 = 0; }
        if (_hostVendorUtf8 != 0) { Marshal.FreeCoTaskMem(_hostVendorUtf8); _hostVendorUtf8 = 0; }
        if (_hostUrlUtf8 != 0) { Marshal.FreeCoTaskMem(_hostUrlUtf8); _hostUrlUtf8 = 0; }
        if (_hostVersionUtf8 != 0) { Marshal.FreeCoTaskMem(_hostVersionUtf8); _hostVersionUtf8 = 0; }
        if (_win32ApiUtf8 != 0) { Marshal.FreeCoTaskMem(_win32ApiUtf8); _win32ApiUtf8 = 0; }

        if (_selfHandle.IsAllocated) _selfHandle.Free();
        _library.Dispose();
    }

    // --- Unmanaged C-ABI Host Callbacks ---

    private static NativeClapInstance? FromHost(ClapAbi.ClapHost* host)
    {
        if (host == null || host->HostData == null) return null;
        return GCHandle.FromIntPtr((nint)host->HostData).Target as NativeClapInstance;
    }

    private static NativeClapInstance? FromCtx(void* ctx)
    {
        if (ctx == null) return null;
        return GCHandle.FromIntPtr((nint)ctx).Target as NativeClapInstance;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* HostGetExtension(ClapAbi.ClapHost* host, byte* extId)
    {
        NativeClapInstance? self = FromHost(host);
        if (self is null || extId == null) return null;
        string id = ClapPluginScanner.ReadUtf8(extId);
        return id switch
        {
            ClapAbi.ExtParams => self._hostParams,
            ClapAbi.ExtState => self._hostState,
            ClapAbi.ExtGui => self._hostGui,
            ClapAbi.ExtAudioPorts => self._hostAudioPorts,
            _ => null,
        };
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostRequestRestart(ClapAbi.ClapHost* host)
    {
        NativeClapInstance? self = FromHost(host);
        if (self is not null) self._restartRequested = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostRequestProcess(ClapAbi.ClapHost* host) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostRequestCallback(ClapAbi.ClapHost* host)
    {
        NativeClapInstance? self = FromHost(host);
        if (self is not null) self._mainThreadCallbackRequested = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostParamsRescan(ClapAbi.ClapHost* host, uint flags)
    {
        NativeClapInstance? self = FromHost(host);
        if (self is not null) self._paramRescanRequested = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostParamsClear(ClapAbi.ClapHost* host, uint paramId, uint flags) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostParamsRequestFlush(ClapAbi.ClapHost* host) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostStateMarkDirty(ClapAbi.ClapHost* host) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte HostAudioPortsIsRescanFlagSupported(ClapAbi.ClapHost* host, uint flag) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostAudioPortsRescan(ClapAbi.ClapHost* host, uint flags)
    {
        NativeClapInstance? self = FromHost(host);
        if (self is not null) self._restartRequested = true;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostGuiResizeHintsChanged(ClapAbi.ClapHost* host) { }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte HostGuiRequestResize(ClapAbi.ClapHost* host, uint width, uint height)
    {
        NativeClapInstance? self = FromHost(host);
        if (self?._guiWindow is null) return 0;
        self._guiWindow.SetClientSize(width, height);
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte HostGuiRequestShow(ClapAbi.ClapHost* host) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte HostGuiRequestHide(ClapAbi.ClapHost* host) => 1;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void HostGuiClosed(ClapAbi.ClapHost* host, byte wasDestroyed)
    {
        NativeClapInstance? self = FromHost(host);
        if (self is not null) self._guiCreated = false;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint InEventsSize(ClapAbi.ClapInputEvents* list)
    {
        NativeClapInstance? self = FromCtx(list != null ? list->Ctx : null);
        return self is not null ? self._eventCount : 0u;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static ClapAbi.ClapEventHeader* InEventsGet(ClapAbi.ClapInputEvents* list, uint index)
    {
        NativeClapInstance? self = FromCtx(list != null ? list->Ctx : null);
        if (self is null || index >= self._eventCount) return null;
        return &self._eventSlots[index].Header;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static byte OutEventsTryPush(ClapAbi.ClapOutputEvents* list, ClapAbi.ClapEventHeader* ev)
    {
        NativeClapInstance? self = FromCtx(list != null ? list->Ctx : null);
        if (self is null || ev == null) return 0;

        if (ev->SpaceId == ClapAbi.CoreEventSpaceId && ev->Type == ClapAbi.EventParamValue)
        {
            var pv = (ClapAbi.ClapEventParamValue*)ev;
            if (Monitor.TryEnter(self._cachedParamValues))
            {
                try { self._cachedParamValues[pv->ParamId] = pv->Value; }
                finally { Monitor.Exit(self._cachedParamValues); }
            }
        }
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long OStreamWrite(ClapAbi.ClapOStream* stream, void* buffer, ulong size)
    {
        if (stream == null || stream->Ctx == null || buffer == null) return -1;
        if (GCHandle.FromIntPtr((nint)stream->Ctx).Target is not MemoryStream ms) return -1;
        int len = (int)Math.Min(size, 1024UL * 1024UL);
        ms.Write(new ReadOnlySpan<byte>(buffer, len));
        return len;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static long IStreamRead(ClapAbi.ClapIStream* stream, void* buffer, ulong size)
    {
        if (stream == null || stream->Ctx == null || buffer == null) return -1;
        if (GCHandle.FromIntPtr((nint)stream->Ctx).Target is not MemoryStream ms) return -1;
        int len = (int)Math.Min(size, 1024UL * 1024UL);
        return ms.Read(new Span<byte>(buffer, len));
    }
}
