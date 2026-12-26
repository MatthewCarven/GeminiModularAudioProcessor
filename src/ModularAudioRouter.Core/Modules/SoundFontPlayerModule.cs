using System.Text.Json;
using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;
using ModularAudioRouter.Core.Media;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// 8-Voice Polyphonic SoundFont 2 (.sf2) Sample Synthesizer.
/// Loads any standard .sf2 SoundFont (orchestral, acoustic pianos, retro SNES/N64/GM banks) or plays
/// 4 built-in studio starter instruments immediately, with Cubic Hermite pitch interpolation,
/// seamless sustain looping, velocity-responsive Cytomic SVF filter, Vibrato CV, and ADSR shaping.
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class SoundFontPlayerModule : ModuleBase
{
    public const int VoiceCount = 8;

    public const int InPitchCv = 0;
    public const int InGateTrig = 1;
    public const int InVelocityCv = 2;
    public const int InCutoffCv = 3;
    public const int InVibratoCv = 4;

    public const int OutAudio = 0;

    public const int ParamTranspose = 0;
    public const int ParamAttackMs = 1;
    public const int ParamReleaseMs = 2;
    public const int ParamCutoffHz = 3;
    public const int ParamResonance = 4;
    public const int ParamStereoWidth = 5;
    public const int ParamLevel = 6;

    private static readonly SoundFontBank s_builtInBank = SoundFont2Parser.BuildBuiltInBank();

    private SoundFontBank _bank = s_builtInBank;
    private string _sf2Path = string.Empty;
    private string? _statusError;
    private int _selectedPresetIndex;

    private struct SfVoice
    {
        public bool Active;
        public bool GateHeld;
        public int NoteNumber;
        public SoundFontZone? Zone;
        public double SamplePos;
        public double BaseStep;
        public float Velocity;
        public float Env;
        public float AttackAlpha;
        public float ReleaseAlpha;
        public float Pan;
        public long Age;
        public TptSvfFilter Filter;
    }

    private readonly SfVoice[] _voices = new SfVoice[VoiceCount];
    private long _voiceAgeCounter;
    private float _prevGate;
    private int _manualTestNotePending;
    private int _activeVoiceMask;

    public override string TypeId => "soundfont_player";
    public override string DisplayName => "SoundFont (.sf2) Player";
    public override ModuleCategory Category => ModuleCategory.Input;

    public SoundFontBank Bank => Volatile.Read(ref _bank);
    public string Sf2Path => _sf2Path;
    public string? StatusError => _statusError;
    public int SelectedPresetIndex => Math.Clamp(Volatile.Read(ref _selectedPresetIndex), 0, Math.Max(0, Bank.Presets.Count - 1));
    public int ActiveVoiceMask => Volatile.Read(ref _activeVoiceMask);

    public SoundFontPlayerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InPitchCv, "Pitch CV", PortKind.Cv, PortDirection.Input, "1V/Oct pitch CV (0.0 V = C4 / MIDI 60)"),
                new PortDescriptor(InGateTrig, "Gate / Trig", PortKind.Cv, PortDirection.Input, "Rising edge triggers polyphonic SoundFont voice; holds sustain while High"),
                new PortDescriptor(InVelocityCv, "Velocity CV", PortKind.Cv, PortDirection.Input, "Note velocity (0..1 V); defaults to 0.82 if unpatched"),
                new PortDescriptor(InCutoffCv, "Cutoff CV", PortKind.Cv, PortDirection.Input, "Modulates low-pass filter cutoff exponentially"),
                new PortDescriptor(InVibratoCv, "Vibrato CV", PortKind.Cv, PortDirection.Input, "Bipolar pitch vibrato modulation (±2 semitones)"),
            ],
            [
                new PortDescriptor(OutAudio, "Audio Out", PortKind.Audio, PortDirection.Output, "Stereo 8-voice polyphonic SoundFont output"),
            ],
            [
                new ParameterDescriptor(ParamTranspose, "transpose", "Transpose", -24f, 24f, 0f, "st"),
                new ParameterDescriptor(ParamAttackMs, "attack_ms", "Attack Scale", 1f, 1500f, 10f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamReleaseMs, "release_ms", "Release", 20f, 4000f, 380f, "ms", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamCutoffHz, "cutoff_hz", "Tone Cutoff", 180f, 18000f, 12000f, "Hz", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamResonance, "resonance", "Resonance", 0f, 0.85f, 0.12f),
                new ParameterDescriptor(ParamStereoWidth, "stereo_width", "Stereo Width", 0f, 1f, 0.75f),
                new ParameterDescriptor(ParamLevel, "level", "Level", 0f, 1.5f, 0.85f),
            ])
    {
        Reset();
    }

    public bool LoadSf2File(string filePath)
    {
        _statusError = null;
        try
        {
            SoundFontBank parsed = SoundFont2Parser.ParseFile(filePath);
            _sf2Path = filePath.Trim();
            Volatile.Write(ref _bank, parsed);
            Volatile.Write(ref _selectedPresetIndex, 0);
            SilenceVoices();
            return true;
        }
        catch (Exception ex)
        {
            _statusError = ex.Message;
            return false;
        }
    }

    public void LoadBuiltInBank(int presetIndex = 0)
    {
        _statusError = null;
        _sf2Path = string.Empty;
        Volatile.Write(ref _bank, s_builtInBank);
        Volatile.Write(ref _selectedPresetIndex, Math.Clamp(presetIndex, 0, s_builtInBank.Presets.Count - 1));
        SilenceVoices();
    }

    public void SelectPreset(int index)
    {
        int clamped = Math.Clamp(index, 0, Math.Max(0, Bank.Presets.Count - 1));
        Volatile.Write(ref _selectedPresetIndex, clamped);
    }

    public void TriggerTestNote() => Interlocked.Exchange(ref _manualTestNotePending, 1);

    public override void Reset()
    {
        base.Reset();
        SilenceVoices();
        _prevGate = 0f;
    }

    public override void Process(in ProcessContext ctx)
    {
        SoundFontBank bank = Volatile.Read(ref _bank);
        float[] pool = bank.SamplePool;
        if (pool.Length == 0 || bank.Presets.Count == 0)
        {
            return;
        }

        int presetIdx = Math.Clamp(Volatile.Read(ref _selectedPresetIndex), 0, bank.Presets.Count - 1);
        SoundFontPreset preset = bank.Presets[presetIdx];

        float transpose = MathF.Round(GetParameter(ParamTranspose));
        float attackMs = Math.Clamp(GetParameter(ParamAttackMs), 1f, 1500f);
        float releaseMs = Math.Clamp(GetParameter(ParamReleaseMs), 20f, 4000f);
        float baseCutoff = Math.Clamp(GetParameter(ParamCutoffHz), 180f, 18000f);
        float res = Math.Clamp(GetParameter(ParamResonance), 0f, 0.85f);
        float stereoWidth = Math.Clamp(GetParameter(ParamStereoWidth), 0f, 1f);
        float level = Math.Clamp(GetParameter(ParamLevel), 0f, 1.5f);

        float[]? pitchCv = ctx.IsInputConnected(InPitchCv) ? ctx.GetCvIn(InPitchCv).Values : null;
        float[]? gateIn = ctx.IsInputConnected(InGateTrig) ? ctx.GetCvIn(InGateTrig).Values : null;
        float[]? velCv = ctx.IsInputConnected(InVelocityCv) ? ctx.GetCvIn(InVelocityCv).Values : null;
        float[]? cutoffCv = ctx.IsInputConnected(InCutoffCv) ? ctx.GetCvIn(InCutoffCv).Values : null;
        float[]? vibCv = ctx.IsInputConnected(InVibratoCv) ? ctx.GetCvIn(InVibratoCv).Values : null;

        AudioBuffer output = ctx.GetAudioOut(OutAudio);
        float[] outL = output.Left;
        float[] outR = output.Right;

        bool manualTest = Interlocked.Exchange(ref _manualTestNotePending, 0) != 0;
        double invSr = 1.0 / ctx.SampleRate;
        float cutoffOctMod = cutoffCv is not null ? cutoffCv[0] * 3.0f : 0f;

        // Refresh voice filters once per block
        for (int v = 0; v < VoiceCount; v++)
        {
            if (!_voices[v].Active) continue;
            double vCut = Math.Clamp(baseCutoff * (0.35 + 0.65 * _voices[v].Velocity) * Math.Pow(2.0, cutoffOctMod), 80.0, ctx.SampleRate * 0.44);
            _voices[v].Filter.Configure(ctx.SampleRate, vCut, res);
        }

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            bool triggerNow = (i == 0 && manualTest);
            bool gateRelease = false;

            if (gateIn is not null)
            {
                float g = gateIn[i];
                bool gHigh = g >= 0.5f;
                if (gHigh && _prevGate < 0.5f) triggerNow = true;
                else if (!gHigh && _prevGate >= 0.5f) gateRelease = true;
                _prevGate = g;
            }

            if (triggerNow)
            {
                float pitchOct = pitchCv is not null ? Math.Clamp(pitchCv[i], -4f, 4f) : 0f;
                int midiNote = Math.Clamp((int)MathF.Round(60f + pitchOct * 12f + transpose), 12, 115);
                float vel = velCv is not null ? Math.Clamp(velCv[i], 0.08f, 1f) : 0.82f;
                bool holdGate = gateIn is not null && gateIn[i] >= 0.5f;
                TriggerNote(preset, midiNote, vel, holdGate, attackMs, releaseMs, baseCutoff, res, ctx.SampleRate);
            }

            if (gateRelease)
            {
                for (int v = 0; v < VoiceCount; v++)
                {
                    _voices[v].GateHeld = false;
                }
            }

            double vibRatio = vibCv is not null ? Math.Pow(2.0, Math.Clamp(vibCv[i], -1f, 1f) * (2.0 / 12.0)) : 1.0;

            float sumL = 0f;
            float sumR = 0f;

            for (int v = 0; v < VoiceCount; v++)
            {
                ref SfVoice voice = ref _voices[v];
                if (!voice.Active || voice.Zone is null) continue;

                SoundFontZone z = voice.Zone;
                float targetEnv = voice.GateHeld ? 1f : 0f;
                voice.Env += (voice.GateHeld ? voice.AttackAlpha : voice.ReleaseAlpha) * (targetEnv - voice.Env);

                if (!voice.GateHeld && voice.Env < 1e-4f)
                {
                    voice.Active = false;
                    continue;
                }

                // Cubic Hermite fractional sample read
                float sample = ReadSampleCubic(pool, voice.SamplePos, z.SampleStart, z.SampleEnd);
                voice.SamplePos += voice.BaseStep * vibRatio;

                if (z.LoopEnabled && voice.SamplePos >= z.LoopEnd)
                {
                    double loopLen = Math.Max(1.0, z.LoopEnd - z.LoopStart);
                    voice.SamplePos = z.LoopStart + ((voice.SamplePos - z.LoopStart) % loopLen);
                }
                else if (voice.SamplePos >= z.SampleEnd - 1)
                {
                    voice.Active = false;
                    continue;
                }

                voice.Filter.ProcessSample(sample, out float lp, out _, out _, out _);
                float s = lp * voice.Env * voice.Velocity;

                float pan = Math.Clamp(voice.Pan * stereoWidth, -1f, 1f);
                sumL += s * MathF.Sqrt(0.5f * (1f - pan));
                sumR += s * MathF.Sqrt(0.5f * (1f + pan));
            }

            outL[i] = AudioConstants.SoftLimit(sumL * level * 0.72f);
            outR[i] = AudioConstants.SoftLimit(sumR * level * 0.72f);
        }

        int mask = 0;
        for (int v = 0; v < VoiceCount; v++)
        {
            if (_voices[v].Active) mask |= 1 << v;
        }
        Volatile.Write(ref _activeVoiceMask, mask);
        UpdateAudioMeters(output);
    }

    public override void WriteCustomState(Utf8JsonWriter writer)
    {
        writer.WriteString("sf2Path", _sf2Path);
        writer.WriteNumber("presetIndex", SelectedPresetIndex);
    }

    public override void ReadCustomState(JsonElement element)
    {
        if (element.TryGetProperty("sf2Path", out JsonElement p) && p.ValueKind == JsonValueKind.String)
        {
            string? path = p.GetString();
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                LoadSf2File(path);
            }
        }
        if (element.TryGetProperty("presetIndex", out JsonElement idx) && idx.TryGetInt32(out int presetIdx))
        {
            SelectPreset(presetIdx);
        }
    }

    private void TriggerNote(
        SoundFontPreset preset,
        int midiNote,
        float velocity01,
        bool holdGate,
        float attackMs,
        float releaseMs,
        float baseCutoff,
        float res,
        int sampleRate)
    {
        int vel127 = Math.Clamp((int)MathF.Round(velocity01 * 127f), 1, 127);

        // Pick matching zones (at most 2 for stereo L/R sample pairs!)
        SoundFontZone? zoneA = null;
        SoundFontZone? zoneB = null;
        for (int i = 0; i < preset.Zones.Count; i++)
        {
            SoundFontZone z = preset.Zones[i];
            if (midiNote < z.KeyLow || midiNote > z.KeyHigh) continue;
            if (vel127 < z.VelLow || vel127 > z.VelHigh) continue;
            if (zoneA is null) zoneA = z;
            else if (zoneB is null) { zoneB = z; break; }
        }

        // Fallback to closest zone by root key if preset has sparse key splits
        if (zoneA is null && preset.Zones.Count > 0)
        {
            int bestDist = int.MaxValue;
            foreach (SoundFontZone z in preset.Zones)
            {
                int d = Math.Abs(midiNote - z.RootKey);
                if (d < bestDist) { bestDist = d; zoneA = z; }
            }
        }

        if (zoneA is not null)
        {
            StartVoice(zoneA, midiNote, velocity01, holdGate, attackMs, releaseMs, baseCutoff, res, sampleRate, panBias: zoneB is null ? 0f : -0.45f);
        }
        if (zoneB is not null)
        {
            StartVoice(zoneB, midiNote, velocity01, holdGate, attackMs, releaseMs, baseCutoff, res, sampleRate, panBias: 0.45f);
        }
    }

    private void StartVoice(
        SoundFontZone zone,
        int midiNote,
        float velocity01,
        bool holdGate,
        float attackMs,
        float releaseMs,
        float baseCutoff,
        float res,
        int sampleRate,
        float panBias)
    {
        int slot = AllocateVoiceSlot();
        ref SfVoice v = ref _voices[slot];

        double semitones = (midiNote - zone.RootKey) + (zone.FineTuneCents / 100.0);
        double pitchRatio = Math.Pow(2.0, semitones / 12.0);

        v.Active = true;
        v.GateHeld = holdGate || !zone.LoopEnabled; // One-shot notes ring naturally unless released early
        v.NoteNumber = midiNote;
        v.Zone = zone;
        v.SamplePos = zone.SampleStart;
        v.BaseStep = (zone.SampleRate / (double)sampleRate) * pitchRatio;
        v.Velocity = velocity01;
        v.Env = holdGate ? 0.0f : 1.0f;
        float effAtk = MathF.Max(0.001f, MathF.Max(attackMs * 0.001f, zone.AttackSeconds));
        float effRel = MathF.Max(0.015f, MathF.Max(releaseMs * 0.001f, zone.ReleaseSeconds));
        v.AttackAlpha = 1f - MathF.Exp(-1f / (effAtk * sampleRate));
        v.ReleaseAlpha = 1f - MathF.Exp(-1f / (effRel * sampleRate));
        v.Pan = Math.Abs(zone.Pan) > 0.02f ? zone.Pan : panBias;
        v.Age = ++_voiceAgeCounter;
        v.Filter.Reset();
        double vCut = Math.Clamp(baseCutoff * (0.35 + 0.65 * velocity01), 80.0, sampleRate * 0.44);
        v.Filter.Configure(sampleRate, vCut, res);
    }

    private int AllocateVoiceSlot()
    {
        int oldestSlot = 0;
        long oldestAge = long.MaxValue;
        for (int v = 0; v < VoiceCount; v++)
        {
            if (!_voices[v].Active) return v;
            if (_voices[v].Age < oldestAge)
            {
                oldestAge = _voices[v].Age;
                oldestSlot = v;
            }
        }
        return oldestSlot;
    }

    private void SilenceVoices()
    {
        for (int v = 0; v < VoiceCount; v++)
        {
            _voices[v].Active = false;
            _voices[v].GateHeld = false;
            _voices[v].Env = 0f;
            _voices[v].Filter.Reset();
        }
        Volatile.Write(ref _activeVoiceMask, 0);
    }

    private static float ReadSampleCubic(float[] pool, double pos, int minIdx, int maxIdx)
    {
        int i1 = Math.Clamp((int)pos, minIdx, maxIdx);
        int i0 = Math.Max(minIdx, i1 - 1);
        int i2 = Math.Min(maxIdx, i1 + 1);
        int i3 = Math.Min(maxIdx, i1 + 2);
        float t = (float)(pos - Math.Floor(pos));

        float y0 = pool[i0];
        float y1 = pool[i1];
        float y2 = pool[i2];
        float y3 = pool[i3];

        float a = -0.5f * y0 + 1.5f * y1 - 1.5f * y2 + 0.5f * y3;
        float b = y0 - 2.5f * y1 + 2.0f * y2 - 0.5f * y3;
        float c = -0.5f * y0 + 0.5f * y2;
        return ((a * t + b) * t + c) * t + y1;
    }
}
