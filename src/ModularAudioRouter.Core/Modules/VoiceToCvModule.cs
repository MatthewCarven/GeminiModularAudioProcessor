using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Voice-to-CV Pitch, Gate, Envelope &amp; Note-Trigger Tracker.
/// Sing, hum, whistle, or play an acoustic instrument into Mic / System Input and directly drive
/// Oscillator, Plucked String, Chord Synth, 2-Op FM Bell, or SVF Filter via standard 1V/Oct CV (0.0V = C4 = MIDI 60).
/// Holds the last valid sung pitch during silence so synth ADSR release tails never droop!
/// </summary>
public sealed class VoiceToCvModule : ModuleBase
{
    public const int InAudio = 0;

    public const int OutPitchCv = 0;
    public const int OutGateCv = 1;
    public const int OutEnvelopeCv = 2;
    public const int OutRetrigCv = 3;
    public const int OutConfidenceCv = 4;

    public const int ParamThresholdDb = 0;
    public const int ParamGlideMs = 1;
    public const int ParamQuantizeScale = 2;
    public const int ParamRootKey = 3;
    public const int ParamOctaveShift = 4;
    public const int ParamEnvGain = 5;

    public static readonly string[] QuantizeModeNames =
    [
        "Off (Continuous)",
        "Chromatic",
        "Major (Ionian)",
        "Natural Minor",
        "Major Pentatonic",
        "Minor Pentatonic",
        "Blues",
    ];

    private static readonly int[] QuantizeMasks =
    [
        0,                  // Off (continuous)
        0b1111_1111_1111,   // Chromatic
        0b1010_1011_0101,   // Major
        0b0101_1010_1101,   // Natural Minor
        0b0010_1001_0101,   // Major Pentatonic
        0b0100_1010_1001,   // Minor Pentatonic
        0b0100_1110_1001,   // Blues
    ];

    private readonly YinPitchDetector _yin = new();

    private float _heldMidi = 60f;
    private float _smoothedPitchCv;
    private float _voiceEnv;
    private float _gateHoldRemaining;
    private bool _gateOpen;
    private int _lastQuantizedMidi = int.MinValue;
    private int _retrigRemainingSamples;

    private float _liveHz;
    private float _liveMidi = 60f;
    private float _liveConfidence;
    private float _liveEnvelope;
    private int _liveGate;

    public override string TypeId => "voice_to_cv";
    public override string DisplayName => "Voice-to-CV Tracker";
    public override ModuleCategory Category => ModuleCategory.Cv;

    public float LiveHz => Volatile.Read(ref _liveHz);
    public float LiveMidi => Volatile.Read(ref _liveMidi);
    public float LiveConfidence => Volatile.Read(ref _liveConfidence);
    public float LiveEnvelope => Volatile.Read(ref _liveEnvelope);
    public bool LiveGate => Volatile.Read(ref _liveGate) != 0;

    public VoiceToCvModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Voice / Inst In", PortKind.Audio, PortDirection.Input, "Audio from Mic / System Input or File Reader"),
            ],
            [
                new PortDescriptor(OutPitchCv, "Pitch CV (1V/Oct)", PortKind.Cv, PortDirection.Output, "Calibrated 1V/Oct pitch (0.0V = C4 = MIDI 60); holds pitch during silence"),
                new PortDescriptor(OutGateCv, "Gate Out (CV)", PortKind.Cv, PortDirection.Output, "1.0V while singing above threshold, 0.0V when silent"),
                new PortDescriptor(OutEnvelopeCv, "Voice Env (CV)", PortKind.Cv, PortDirection.Output, "Smooth [0..1] loudness follower for expressive VCA / filter dynamics"),
                new PortDescriptor(OutRetrigCv, "Note Trig (CV)", PortKind.Cv, PortDirection.Output, "5 ms trigger on note onset or quantized pitch change"),
                new PortDescriptor(OutConfidenceCv, "Pitch Lock (CV)", PortKind.Cv, PortDirection.Output, "YIN voiced pitch confidence [0..1]"),
            ],
            [
                new ParameterDescriptor(ParamThresholdDb, "threshold_db", "Gate Thresh", -60f, -6f, -34f, "dB"),
                new ParameterDescriptor(ParamGlideMs, "glide_ms", "Pitch Glide", 0f, 250f, 15f, "ms"),
                new ParameterDescriptor(ParamQuantizeScale, "quantize_scale", "Snap Scale", 0f, QuantizeModeNames.Length - 1, 1f, "", ParameterScale.Enum, QuantizeModeNames),
                new ParameterDescriptor(ParamRootKey, "root_key", "Root Key", 0f, 11f, 0f, "", ParameterScale.Enum, QuantizerModule.NoteNames),
                new ParameterDescriptor(ParamOctaveShift, "octave_shift", "Octave Shift", -2f, 2f, 0f, "oct"),
                new ParameterDescriptor(ParamEnvGain, "env_gain", "Env Sensitivity", 0.5f, 8f, 2.5f, "x"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        _yin.Prepare(sampleRate);
    }

    public override void Reset()
    {
        base.Reset();
        _yin.Reset();
        _heldMidi = 60f;
        _smoothedPitchCv = 0f;
        _voiceEnv = 0f;
        _gateHoldRemaining = 0f;
        _gateOpen = false;
        _lastQuantizedMidi = int.MinValue;
        _retrigRemainingSamples = 0;

        Volatile.Write(ref _liveHz, 0f);
        Volatile.Write(ref _liveMidi, 60f);
        Volatile.Write(ref _liveConfidence, 0f);
        Volatile.Write(ref _liveEnvelope, 0f);
        Volatile.Write(ref _liveGate, 0);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        CvBuffer pitchOut = ctx.GetCvOut(OutPitchCv);
        CvBuffer gateOut = ctx.GetCvOut(OutGateCv);
        CvBuffer envOut = ctx.GetCvOut(OutEnvelopeCv);
        CvBuffer trigOut = ctx.GetCvOut(OutRetrigCv);
        CvBuffer confOut = ctx.GetCvOut(OutConfidenceCv);

        float threshDb = Math.Clamp(GetParameter(ParamThresholdDb), -60f, -6f);
        float openThreshLin = AudioConstants.DbToLinear(threshDb);
        float closeThreshLin = AudioConstants.DbToLinear(threshDb - 5f); // 5 dB hysteresis avoids gate chatter!

        float glideMs = Math.Clamp(GetParameter(ParamGlideMs), 0f, 250f);
        int quantIdx = Math.Clamp((int)MathF.Round(GetParameter(ParamQuantizeScale)), 0, QuantizeMasks.Length - 1);
        int scaleMask = QuantizeMasks[quantIdx];
        int rootKey = Math.Clamp((int)MathF.Round(GetParameter(ParamRootKey)), 0, 11);
        int octShiftSemis = (int)MathF.Round(GetParameter(ParamOctaveShift)) * 12;
        float envGain = Math.Clamp(GetParameter(ParamEnvGain), 0.5f, 8f);

        float[] srcL = input.Left;
        float[] srcR = input.Right;
        float[] pDst = pitchOut.Values;
        float[] gDst = gateOut.Values;
        float[] eDst = envOut.Values;
        float[] tDst = trigOut.Values;
        float[] cDst = confOut.Values;

        float envAtk = 1f - MathF.Exp(-1f / (0.006f * ctx.SampleRate));
        float envRel = 1f - MathF.Exp(-1f / (0.085f * ctx.SampleRate));
        float glideAlpha = glideMs <= 0.5f
            ? 1f
            : 1f - MathF.Exp(-1f / (glideMs * 0.001f * ctx.SampleRate));

        int trigSamples = Math.Max(8, (int)(ctx.SampleRate * 0.005));
        float holdSamples = ctx.SampleRate * 0.045f; // 45 ms short hold prevents consonant gate flicker

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float mono = 0.5f * (srcL[i] + srcR[i]);
            float abs = MathF.Abs(mono);
            _voiceEnv += (abs > _voiceEnv ? envAtk : envRel) * (abs - _voiceEnv);

            bool updated = _yin.PushSample(mono, minRmsLinear: closeThreshLin * 0.6f);
            if (updated)
            {
                bool shouldOpen = _gateOpen
                    ? (_yin.RmsLevel >= closeThreshLin && (_yin.IsVoiced || _gateHoldRemaining > 0f))
                    : (_yin.RmsLevel >= openThreshLin && _yin.IsVoiced);

                if (_yin.IsVoiced && _yin.RmsLevel >= closeThreshLin)
                {
                    _gateHoldRemaining = holdSamples;
                }

                if (shouldOpen && !_gateOpen)
                {
                    _gateOpen = true;
                    _retrigRemainingSamples = trigSamples;
                }
                else if (!shouldOpen && _gateOpen && _gateHoldRemaining <= 0f)
                {
                    _gateOpen = false;
                    _lastQuantizedMidi = int.MinValue;
                }

                if (_yin.IsVoiced && _yin.RmsLevel >= closeThreshLin)
                {
                    float rawMidi = _yin.MidiNote;
                    if (scaleMask != 0)
                    {
                        int qMidi = QuantizerModule.QuantizeToMask(rawMidi, rootKey, scaleMask);
                        _heldMidi = qMidi;
                        if (_gateOpen && qMidi != _lastQuantizedMidi)
                        {
                            if (_lastQuantizedMidi != int.MinValue)
                            {
                                _retrigRemainingSamples = trigSamples;
                            }
                            _lastQuantizedMidi = qMidi;
                        }
                    }
                    else
                    {
                        _heldMidi = rawMidi;
                    }
                }
            }

            if (_gateHoldRemaining > 0f)
            {
                _gateHoldRemaining -= 1f;
            }

            float targetPitchCv = (_heldMidi + octShiftSemis - 60.0f) / 12.0f;
            _smoothedPitchCv += glideAlpha * (targetPitchCv - _smoothedPitchCv);

            pDst[i] = _smoothedPitchCv;
            gDst[i] = _gateOpen ? 1.0f : 0.0f;
            eDst[i] = Math.Clamp(_voiceEnv * envGain, 0f, 1f);
            cDst[i] = _yin.Confidence;

            if (_retrigRemainingSamples > 0)
            {
                tDst[i] = 1.0f;
                _retrigRemainingSamples--;
            }
            else
            {
                tDst[i] = 0.0f;
            }
        }

        float displayMidi = _heldMidi + octShiftSemis;
        float displayHz = 440.0f * MathF.Pow(2.0f, (displayMidi - 69.0f) / 12.0f);
        Volatile.Write(ref _liveMidi, displayMidi);
        Volatile.Write(ref _liveHz, _gateOpen ? displayHz : 0f);
        Volatile.Write(ref _liveConfidence, _yin.Confidence);
        Volatile.Write(ref _liveEnvelope, Math.Clamp(_voiceEnv * envGain, 0f, 1f));
        Volatile.Write(ref _liveGate, _gateOpen ? 1 : 0);
        UpdateCvMeter(pitchOut);
    }
}
