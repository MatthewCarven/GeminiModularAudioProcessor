using System.Text.Json;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Plugins;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Native 64-bit CLAP (CLever Audio Plugin 1.2) Plugin Host Node.
/// Hosts third-party CLAP synths &amp; effects (Vital, Surge XT, u-he, Valhalla, FabFilter, Kilohearts, Dexed, etc.)
/// directly inside the modular patchbay with:
/// - Stereo Audio In/Out + Input/Output Gain + Dry/Wet Mix
/// - 1V/Oct Pitch, Gate, and Velocity CV -> sample-accurate CLAP Note On/Off events
/// - 4 Audio-Rate CV Modulation Inputs mapped directly to ANY 4 plugin parameters with bipolar Depth
/// - Built-in searchable parameter sliders, optional native Win32 plugin GUI window, and full Base64 clap.state persistence!
/// </summary>
public sealed class ClapPluginHostModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InPitchCv = 1;
    public const int InGateCv = 2;
    public const int InVelocityCv = 3;
    public const int InModCv1 = 4;
    public const int InModCv2 = 5;
    public const int InModCv3 = 6;
    public const int InModCv4 = 7;

    public const int OutAudio = 0;

    public const int ParamInGainDb = 0;
    public const int ParamOutGainDb = 1;
    public const int ParamMix = 2;
    public const int ParamModDepth1 = 3;
    public const int ParamModDepth2 = 4;
    public const int ParamModDepth3 = 5;
    public const int ParamModDepth4 = 6;

    public const int ModSlotCount = 4;

    private readonly object _instanceLock = new();
    private IClapHostInstance? _instance;

    // Pre-allocated audio-thread scratch buffers (zero allocations during Process!)
    private float[] _inScratchL = new float[512];
    private float[] _inScratchR = new float[512];
    private float[] _outScratchL = new float[512];
    private float[] _outScratchR = new float[512];
    private readonly ClapPendingEvent[] _eventBuf = new ClapPendingEvent[32];

    // 4 CV-to-Plugin-Parameter modulation target indices (-1 = unassigned)
    private readonly int[] _modTargetParamIndex = [-1, -1, -1, -1];
    private readonly double[] _lastModSentValue = [double.NaN, double.NaN, double.NaN, double.NaN];

    private bool _gateHigh;
    private int _activeNote = -1;

    private string _loadedPath = string.Empty;
    private string _loadedPluginId = string.Empty;
    private string? _statusError;
    private string? _pendingRestoredStateBase64;

    public override string TypeId => "clap_host";
    public override string DisplayName => "CLAP Plugin Host";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public bool HasPlugin
    {
        get { lock (_instanceLock) return _instance is not null; }
    }

    public ClapPluginDescriptorInfo? LoadedDescriptor
    {
        get { lock (_instanceLock) return _instance?.Descriptor; }
    }

    public IReadOnlyList<ClapParameterDescriptor> PluginParameters
    {
        get { lock (_instanceLock) return _instance?.Parameters ?? []; }
    }

    public bool SupportsNativeGui
    {
        get { lock (_instanceLock) return _instance?.SupportsNativeGui ?? false; }
    }

    public bool IsNativeGuiOpen
    {
        get { lock (_instanceLock) return _instance?.IsNativeGuiOpen ?? false; }
    }

    public string LoadedFilePath => Volatile.Read(ref _loadedPath);
    public string LoadedPluginId => Volatile.Read(ref _loadedPluginId);
    public string? StatusError => Volatile.Read(ref _statusError);

    public int GetModTargetParamIndex(int slot)
        => (uint)slot < ModSlotCount ? Volatile.Read(ref _modTargetParamIndex[slot]) : -1;

    public void SetModTargetParamIndex(int slot, int paramIndex)
    {
        if ((uint)slot >= ModSlotCount) return;
        Volatile.Write(ref _modTargetParamIndex[slot], paramIndex);
        _lastModSentValue[slot] = double.NaN;
    }

    public ClapPluginHostModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio fed into CLAP effect plugin"),
                new PortDescriptor(InPitchCv, "Pitch (1V/Oct)", PortKind.Cv, PortDirection.Input, "1V/Oct pitch CV -> CLAP Note On/Off for synth plugins"),
                new PortDescriptor(InGateCv, "Gate / Trig", PortKind.Cv, PortDirection.Input, "Gate CV triggering CLAP plugin notes"),
                new PortDescriptor(InVelocityCv, "Velocity CV", PortKind.Cv, PortDirection.Input, "0..1V note velocity (defaults to 0.85 if unpatched)"),
                new PortDescriptor(InModCv1, "Mod CV 1", PortKind.Cv, PortDirection.Input, "Modulates plugin parameter assigned to CV Mod Slot 1"),
                new PortDescriptor(InModCv2, "Mod CV 2", PortKind.Cv, PortDirection.Input, "Modulates plugin parameter assigned to CV Mod Slot 2"),
                new PortDescriptor(InModCv3, "Mod CV 3", PortKind.Cv, PortDirection.Input, "Modulates plugin parameter assigned to CV Mod Slot 3"),
                new PortDescriptor(InModCv4, "Mod CV 4", PortKind.Cv, PortDirection.Input, "Modulates plugin parameter assigned to CV Mod Slot 4"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "CLAP plugin stereo output"),
            ],
            [
                new ParameterDescriptor(ParamInGainDb, "in_gain_db", "Input Gain", -24f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamOutGainDb, "out_gain_db", "Output Gain", -24f, 12f, 0f, "dB"),
                new ParameterDescriptor(ParamMix, "mix", "Dry/Wet Mix", 0f, 1f, 1f),
                new ParameterDescriptor(ParamModDepth1, "mod1_depth", "Mod 1 Depth", -1f, 1f, 0.50f),
                new ParameterDescriptor(ParamModDepth2, "mod2_depth", "Mod 2 Depth", -1f, 1f, 0.50f),
                new ParameterDescriptor(ParamModDepth3, "mod3_depth", "Mod 3 Depth", -1f, 1f, 0.50f),
                new ParameterDescriptor(ParamModDepth4, "mod4_depth", "Mod 4 Depth", -1f, 1f, 0.50f),
            ])
    {
        EnsureScratchCapacity(BlockSize);
    }

    public bool LoadPluginFile(string clapFilePath, string? pluginId = null)
    {
        Volatile.Write(ref _statusError, null);
        NativeClapInstance? loaded = NativeClapInstance.TryLoad(clapFilePath, pluginId, SampleRate, BlockSize, out string? error);
        if (loaded is null)
        {
            Volatile.Write(ref _statusError, error ?? "Failed to load CLAP plugin.");
            return false;
        }

        AttachInstance(loaded);
        return true;
    }

    /// <summary>
    /// Attaches an already-created <see cref="IClapHostInstance"/> (native DLL or unit-test mock backend).
    /// </summary>
    public void AttachInstance(IClapHostInstance instance)
    {
        ArgumentNullException.ThrowIfNull(instance);
        IClapHostInstance? previous;
        lock (_instanceLock)
        {
            previous = _instance;
            _instance = instance;
            _instance.Prepare(SampleRate, BlockSize);
            Volatile.Write(ref _loadedPath, instance.Descriptor.FilePath);
            Volatile.Write(ref _loadedPluginId, instance.Descriptor.PluginId);
            Volatile.Write(ref _statusError, null);

            // Auto-assign first 4 automatable parameters to Mod CV slots 1..4 if unassigned
            int pCount = instance.Parameters.Count;
            for (int s = 0; s < ModSlotCount; s++)
            {
                if (_modTargetParamIndex[s] < 0 || _modTargetParamIndex[s] >= pCount)
                {
                    _modTargetParamIndex[s] = s < pCount ? s : -1;
                }
                _lastModSentValue[s] = double.NaN;
            }

            if (!string.IsNullOrEmpty(_pendingRestoredStateBase64))
            {
                try
                {
                    byte[] raw = Convert.FromBase64String(_pendingRestoredStateBase64);
                    _instance.LoadState(raw);
                }
                catch
                {
                    // Ignore malformed saved plugin chunk
                }
                _pendingRestoredStateBase64 = null;
            }

            _gateHigh = false;
            _activeNote = -1;
        }

        previous?.Dispose();
    }

    public void UnloadPlugin()
    {
        IClapHostInstance? previous;
        lock (_instanceLock)
        {
            previous = _instance;
            _instance = null;
            Volatile.Write(ref _loadedPath, string.Empty);
            Volatile.Write(ref _loadedPluginId, string.Empty);
            Volatile.Write(ref _statusError, null);
            for (int s = 0; s < ModSlotCount; s++)
            {
                _modTargetParamIndex[s] = -1;
                _lastModSentValue[s] = double.NaN;
            }
            _gateHigh = false;
            _activeNote = -1;
        }

        previous?.Dispose();
    }

    public double GetPluginParameterValue(uint paramId)
    {
        lock (_instanceLock)
        {
            return _instance?.GetParameterValue(paramId) ?? 0.0;
        }
    }

    public void SetPluginParameterValue(uint paramId, double value)
    {
        lock (_instanceLock)
        {
            _instance?.SetParameterValue(paramId, value);
        }
    }

    public string FormatPluginParameterValue(uint paramId, double value)
    {
        lock (_instanceLock)
        {
            return _instance?.FormatParameterValue(paramId, value) ?? $"{value:0.###}";
        }
    }

    public bool ToggleNativeGui(string windowTitle)
    {
        lock (_instanceLock)
        {
            if (_instance is null) return false;
            if (_instance.IsNativeGuiOpen)
            {
                _instance.CloseNativeGui();
                return false;
            }
            return _instance.OpenNativeGui(windowTitle);
        }
    }

    public void PollMainThread()
    {
        if (Monitor.TryEnter(_instanceLock))
        {
            try { _instance?.PollMainThread(); }
            finally { Monitor.Exit(_instanceLock); }
        }
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        EnsureScratchCapacity(blockSize);
        lock (_instanceLock)
        {
            _instance?.Prepare(sampleRate, blockSize);
        }
    }

    public override void Reset()
    {
        base.Reset();
        _gateHigh = false;
        _activeNote = -1;
        lock (_instanceLock)
        {
            _instance?.Reset();
        }
    }

    private void EnsureScratchCapacity(int frames)
    {
        if (_inScratchL.Length >= frames) return;
        int cap = Math.Max(512, frames);
        _inScratchL = new float[cap];
        _inScratchR = new float[cap];
        _outScratchL = new float[cap];
        _outScratchR = new float[cap];
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer inAudio = ctx.GetAudioIn(InAudio);
        AudioBuffer outAudio = ctx.GetAudioOut(OutAudio);
        int frames = ctx.BlockSize;

        // Non-blocking try-enter so plugin loading/unloading on UI thread NEVER stalls real-time audio!
        if (!Monitor.TryEnter(_instanceLock))
        {
            inAudio.Left.AsSpan(0, frames).CopyTo(outAudio.Left);
            inAudio.Right.AsSpan(0, frames).CopyTo(outAudio.Right);
            UpdateAudioMeters(outAudio);
            return;
        }

        try
        {
            IClapHostInstance? inst = _instance;
            if (inst is null)
            {
                inAudio.Left.AsSpan(0, frames).CopyTo(outAudio.Left);
                inAudio.Right.AsSpan(0, frames).CopyTo(outAudio.Right);
                UpdateAudioMeters(outAudio);
                return;
            }

            if (_inScratchL.Length < frames)
            {
                EnsureScratchCapacity(frames);
            }

            float inGain = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamInGainDb), -24f, 12f));
            float outGain = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamOutGainDb), -24f, 12f));
            float mix = Math.Clamp(GetParameter(ParamMix), 0f, 1f);

            float[] srcL = inAudio.Left, srcR = inAudio.Right;
            for (int i = 0; i < frames; i++)
            {
                _inScratchL[i] = srcL[i] * inGain;
                _inScratchR[i] = srcR[i] * inGain;
            }

            int evCount = 0;

            // 1. Pitch / Gate / Velocity CV -> Sample-accurate CLAP Note On / Note Off events
            if (ctx.IsInputConnected(InGateCv))
            {
                float[] gateBuf = ctx.GetCvIn(InGateCv).Values;
                float[]? pitchBuf = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
                float[]? velBuf = ctx.IsInputConnected(InVelocityCv) ? ctx.GetCvIn(InVelocityCv).Values : null;

                for (int i = 0; i < frames && evCount < _eventBuf.Length - ModSlotCount; i++)
                {
                    bool high = gateBuf[i] >= 0.30f;
                    if (high && !_gateHigh)
                    {
                        float pV = pitchBuf is not null ? pitchBuf[i] : 0f;
                        int key = Math.Clamp((int)MathF.Round(60f + pV * 12f), 0, 127);
                        double vel = velBuf is not null ? Math.Clamp(velBuf[i], 0.05, 1.0) : 0.85;

                        if (_activeNote >= 0 && evCount < _eventBuf.Length - 2)
                        {
                            _eventBuf[evCount++] = new ClapPendingEvent(ClapPendingEventKind.NoteOff, (uint)i, _activeNote, 0.0, 0, 0, 0.0);
                        }
                        _eventBuf[evCount++] = new ClapPendingEvent(ClapPendingEventKind.NoteOn, (uint)i, key, vel, 0, 0, 0.0);
                        _activeNote = key;
                    }
                    else if (!high && _gateHigh && _activeNote >= 0)
                    {
                        _eventBuf[evCount++] = new ClapPendingEvent(ClapPendingEventKind.NoteOff, (uint)i, _activeNote, 0.0, 0, 0, 0.0);
                        _activeNote = -1;
                    }
                    _gateHigh = high;
                }
            }
            else if (_gateHigh && _activeNote >= 0)
            {
                _eventBuf[evCount++] = new ClapPendingEvent(ClapPendingEventKind.NoteOff, 0, _activeNote, 0.0, 0, 0, 0.0);
                _activeNote = -1;
                _gateHigh = false;
            }

            // 2. 4 CV Mod Inputs -> Sample-accurate CLAP Parameter Modulation
            IReadOnlyList<ClapParameterDescriptor> pluginParams = inst.Parameters;
            for (int s = 0; s < ModSlotCount && evCount < _eventBuf.Length; s++)
            {
                int inPort = InModCv1 + s;
                if (!ctx.IsInputConnected(inPort)) continue;

                int pIdx = Volatile.Read(ref _modTargetParamIndex[s]);
                if ((uint)pIdx >= (uint)pluginParams.Count) continue;

                ClapParameterDescriptor pDesc = pluginParams[pIdx];
                if (pDesc.IsReadOnly) continue;

                float cv = Math.Clamp(ctx.GetCvIn(inPort).Values[0], -1f, 1f);
                float depth = Math.Clamp(GetParameter(ParamModDepth1 + s), -1f, 1f);
                double baseVal = inst.GetParameterValue(pDesc.Id);
                double range = pDesc.MaxValue - pDesc.MinValue;
                double modVal = Math.Clamp(baseVal + cv * depth * 0.5 * range, pDesc.MinValue, pDesc.MaxValue);
                if (pDesc.IsStepped) modVal = Math.Round(modVal);

                if (double.IsNaN(_lastModSentValue[s]) || Math.Abs(modVal - _lastModSentValue[s]) > 1e-6 * Math.Max(1.0, range))
                {
                    _lastModSentValue[s] = modVal;
                    _eventBuf[evCount++] = new ClapPendingEvent(
                        ClapPendingEventKind.ParamValue,
                        0,
                        0,
                        0.0,
                        pDesc.Id,
                        pDesc.Cookie,
                        modVal);
                }
            }

            inst.Process(
                _inScratchL.AsSpan(0, frames),
                _inScratchR.AsSpan(0, frames),
                _outScratchL.AsSpan(0, frames),
                _outScratchR.AsSpan(0, frames),
                _eventBuf.AsSpan(0, evCount),
                frames);

            float[] dstL = outAudio.Left, dstR = outAudio.Right;
            float dry = 1f - mix;
            for (int i = 0; i < frames; i++)
            {
                float wetL = float.IsFinite(_outScratchL[i]) ? _outScratchL[i] * outGain : 0f;
                float wetR = float.IsFinite(_outScratchR[i]) ? _outScratchR[i] * outGain : 0f;
                dstL[i] = srcL[i] * dry + wetL * mix;
                dstR[i] = srcR[i] * dry + wetR * mix;
            }
        }
        finally
        {
            Monitor.Exit(_instanceLock);
        }

        UpdateAudioMeters(outAudio);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        string path;
        string pluginId;
        string? stateB64 = null;
        int[] modTargets = new int[ModSlotCount];

        lock (_instanceLock)
        {
            path = _loadedPath;
            pluginId = _loadedPluginId;
            for (int s = 0; s < ModSlotCount; s++) modTargets[s] = _modTargetParamIndex[s];
            if (_instance is not null)
            {
                byte[]? stateBytes = _instance.SaveState();
                if (stateBytes is { Length: > 0 })
                {
                    stateB64 = Convert.ToBase64String(stateBytes);
                }
            }
        }

        writer.WriteString("pluginPath", path);
        writer.WriteString("pluginId", pluginId);
        writer.WriteStartArray("modTargets");
        for (int s = 0; s < ModSlotCount; s++) writer.WriteNumberValue(modTargets[s]);
        writer.WriteEndArray();
        if (!string.IsNullOrEmpty(stateB64))
        {
            writer.WriteString("stateBase64", stateB64);
        }
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return;

        if (element.TryGetProperty("modTargets", out JsonElement mt) && mt.ValueKind == JsonValueKind.Array)
        {
            int idx = 0;
            foreach (JsonElement el in mt.EnumerateArray())
            {
                if (idx >= ModSlotCount) break;
                if (el.TryGetInt32(out int pIdx)) _modTargetParamIndex[idx] = pIdx;
                idx++;
            }
        }

        if (element.TryGetProperty("stateBase64", out JsonElement sb) && sb.ValueKind == JsonValueKind.String)
        {
            _pendingRestoredStateBase64 = sb.GetString();
        }

        string? path = element.TryGetProperty("pluginPath", out JsonElement pp) && pp.ValueKind == JsonValueKind.String ? pp.GetString() : null;
        string? pid = element.TryGetProperty("pluginId", out JsonElement pi) && pi.ValueKind == JsonValueKind.String ? pi.GetString() : null;

        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            LoadPluginFile(path, pid);
        }
        else if (!string.IsNullOrWhiteSpace(path))
        {
            Volatile.Write(ref _loadedPath, path);
            Volatile.Write(ref _loadedPluginId, pid ?? string.Empty);
            Volatile.Write(ref _statusError, $"CLAP plugin not found: {Path.GetFileName(path)}");
        }
    }

    public override void Dispose()
    {
        UnloadPlugin();
        base.Dispose();
    }
}
