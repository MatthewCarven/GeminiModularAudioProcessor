using ModularAudioRouter.Core.Dsp;
using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

/// <summary>
/// Real-Time 3D Binaural HRTF Headphone Spatializer.
/// Models physical human hearing cues in 360° Azimuth, Elevation (-90°..+90°), and Distance (0.5..12 m):
/// - Woodworth spherical-head fractional Interaural Time Delay (ITD up to ±0.66 ms via Hermite delay lines)
/// - Frequency-dependent contralateral Head-Shadow Low-Pass filtering &amp; ILD attenuation
/// - Pinna Elevation spectral notch (6.5–10.8 kHz) &amp; Front/Back spectral pinna dip (3.2 kHz)
/// - Distance air absorption + subtle early externalization room reflections + built-in 360° Auto-Orbit!
/// Zero allocations and zero locks on the real-time audio thread.
/// </summary>
public sealed class Binaural3DPannerModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InAzimuthCv = 1;
    public const int InElevationCv = 2;
    public const int InDistanceCv = 3;

    public const int OutAudio = 0;

    public const int ParamAzimuthDeg = 0;
    public const int ParamElevationDeg = 1;
    public const int ParamDistanceM = 2;
    public const int ParamOrbitHz = 3;
    public const int ParamHeadShadow = 4;
    public const int ParamRoomCue = 5;
    public const int ParamOutputDb = 6;

    // Average adult head radius (8.75 cm) / speed of sound (343 m/s) = 0.000255 s
    private const float HeadRadiusOverC = 0.0875f / 343.0f;

    private readonly FractionalDelayLine _itdDelayL = new(256);
    private readonly FractionalDelayLine _itdDelayR = new(256);
    private readonly FractionalDelayLine _roomDelayL = new(2048);
    private readonly FractionalDelayLine _roomDelayR = new(2048);

    private BiquadFilter _shadowLpL, _shadowLpR;
    private BiquadFilter _pinnaElevL, _pinnaElevR;
    private BiquadFilter _frontBackL, _frontBackR;
    private BiquadFilter _airLpL, _airLpR;

    private ParameterSmoother _delayLSmoother;
    private ParameterSmoother _delayRSmoother;
    private ParameterSmoother _gainLSmoother;
    private ParameterSmoother _gainRSmoother;

    private double _orbitPhaseDeg;
    private float _liveAzimuthDeg;
    private float _liveElevationDeg;
    private float _liveDistanceM = 1.5f;
    private float _liveItdMs;

    public override string TypeId => "binaural_3d";
    public override string DisplayName => "3D Binaural HRTF Panner";
    public override ModuleCategory Category => ModuleCategory.Effect;
    public override bool SupportsBypass => true;

    public float LiveAzimuthDeg => Volatile.Read(ref _liveAzimuthDeg);
    public float LiveElevationDeg => Volatile.Read(ref _liveElevationDeg);
    public float LiveDistanceM => Volatile.Read(ref _liveDistanceM);
    public float LiveItdMs => Volatile.Read(ref _liveItdMs);

    public Binaural3DPannerModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Audio source to orbit in 3D binaural headphone space"),
                new PortDescriptor(InAzimuthCv, "Azimuth CV", PortKind.Cv, PortDirection.Input, "Bipolar -1..+1 V spins source -180°..+180° around listener"),
                new PortDescriptor(InElevationCv, "Elevation CV", PortKind.Cv, PortDirection.Input, "Bipolar -1..+1 V lifts source -90°..+90° above/below head"),
                new PortDescriptor(InDistanceCv, "Distance CV", PortKind.Cv, PortDirection.Input, "Modulates source distance from listener"),
            ],
            [
                new PortDescriptor(OutAudio, "Binaural Out", PortKind.Audio, PortDirection.Output, "3D HRTF binaural stereo output (best experienced on headphones!)"),
            ],
            [
                new ParameterDescriptor(ParamAzimuthDeg, "azimuth_deg", "Azimuth", -180f, 180f, 0f, "deg"),
                new ParameterDescriptor(ParamElevationDeg, "elevation_deg", "Elevation", -90f, 90f, 10f, "deg"),
                new ParameterDescriptor(ParamDistanceM, "distance_m", "Distance", 0.5f, 12.0f, 1.5f, "m", ParameterScale.Logarithmic),
                new ParameterDescriptor(ParamOrbitHz, "orbit_hz", "Auto-Orbit", -2.0f, 2.0f, 0.0f, "Hz"),
                new ParameterDescriptor(ParamHeadShadow, "head_shadow", "Head Shadow", 0f, 1f, 0.85f),
                new ParameterDescriptor(ParamRoomCue, "room_cue", "Room Externalize", 0f, 1f, 0.25f),
                new ParameterDescriptor(ParamOutputDb, "output_db", "Output Gain", -12f, 6f, 0f, "dB"),
            ])
    {
        Prepare(SampleRate, BlockSize);
        Reset();
    }

    public override void Prepare(int sampleRate, int blockSize)
    {
        base.Prepare(sampleRate, blockSize);
        int itdCapacity = Math.Max(128, (int)(sampleRate * 0.005) + 16);
        int roomCapacity = Math.Max(1024, (int)(sampleRate * 0.045) + 16);
        _itdDelayL.Resize(itdCapacity);
        _itdDelayR.Resize(itdCapacity);
        _roomDelayL.Resize(roomCapacity);
        _roomDelayR.Resize(roomCapacity);

        _delayLSmoother.Prepare(sampleRate, 14f);
        _delayRSmoother.Prepare(sampleRate, 14f);
        _gainLSmoother.Prepare(sampleRate, 14f);
        _gainRSmoother.Prepare(sampleRate, 14f);
    }

    public override void Reset()
    {
        base.Reset();
        _itdDelayL.Clear();
        _itdDelayR.Clear();
        _roomDelayL.Clear();
        _roomDelayR.Clear();
        _shadowLpL.ResetState(); _shadowLpR.ResetState();
        _pinnaElevL.ResetState(); _pinnaElevR.ResetState();
        _frontBackL.ResetState(); _frontBackR.ResetState();
        _airLpL.ResetState(); _airLpR.ResetState();
        _orbitPhaseDeg = 0.0;
        _delayLSmoother.Reset(4f);
        _delayRSmoother.Reset(4f);
        _gainLSmoother.Reset(1f);
        _gainRSmoother.Reset(1f);
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer input = ctx.GetAudioIn(InAudio);
        AudioBuffer output = ctx.GetAudioOut(OutAudio);

        float[]? azCv = ctx.IsInputConnected(InAzimuthCv) ? ctx.GetCvIn(InAzimuthCv).Values : null;
        float[]? elCv = ctx.IsInputConnected(InElevationCv) ? ctx.GetCvIn(InElevationCv).Values : null;
        float[]? distCv = ctx.IsInputConnected(InDistanceCv) ? ctx.GetCvIn(InDistanceCv).Values : null;

        float baseAz = GetParameter(ParamAzimuthDeg);
        float baseEl = Math.Clamp(GetParameter(ParamElevationDeg), -90f, 90f);
        float baseDist = Math.Clamp(GetParameter(ParamDistanceM), 0.5f, 12.0f);
        float orbitHz = Math.Clamp(GetParameter(ParamOrbitHz), -2.0f, 2.0f);
        float headShadow = Math.Clamp(GetParameter(ParamHeadShadow), 0f, 1f);
        float roomCue = Math.Clamp(GetParameter(ParamRoomCue), 0f, 1f);
        float outGain = AudioConstants.DbToLinear(Math.Clamp(GetParameter(ParamOutputDb), -12f, 6f));

        // Advance continuous auto-orbit smoothly per block
        if (MathF.Abs(orbitHz) > 1e-4f)
        {
            _orbitPhaseDeg = (_orbitPhaseDeg + orbitHz * 360.0 * ((double)ctx.BlockSize / ctx.SampleRate)) % 360.0;
        }
        else
        {
            _orbitPhaseDeg = 0.0;
        }

        float effAzDeg = WrapDegrees(baseAz + (float)_orbitPhaseDeg + (azCv is not null ? azCv[0] * 180f : 0f));
        float effElDeg = Math.Clamp(baseEl + (elCv is not null ? elCv[0] * 90f : 0f), -90f, 90f);
        float effDist = Math.Clamp(baseDist * MathF.Pow(2f, distCv is not null ? distCv[0] * 1.5f : 0f), 0.5f, 12.0f);

        float azRad = effAzDeg * (MathF.PI / 180f);
        float elRad = effElDeg * (MathF.PI / 180f);
        float cosEl = MathF.Cos(elRad); // Horizontal projection shrinks ITD/ILD smoothly at zenith/nadir!

        // Lateral angle (-1 = full Left -90°, +1 = full Right +90°)
        float lateral = MathF.Sin(azRad) * cosEl;
        // Front/Back factor (+1 = straight ahead 0°, -1 = directly behind ±180°)
        float frontBack = MathF.Cos(azRad) * cosEl;

        // 1. Woodworth spherical-head ITD (seconds): positive -> Right ear leads, Left ear delayed
        float absAngle = MathF.Asin(Math.Clamp(MathF.Abs(lateral), 0f, 1f));
        float itdSec = HeadRadiusOverC * (MathF.Sin(absAngle) + absAngle) * MathF.Sign(lateral);
        float itdSamples = itdSec * ctx.SampleRate;

        // Keep minimum base delay of 4 samples for clean Cubic Hermite interpolation
        float targetDelayL = 4f + MathF.Max(0f, itdSamples);
        float targetDelayR = 4f + MathF.Max(0f, -itdSamples);

        // 2. Head-shadow ILD + contralateral acoustic low-pass cutoff
        // Far ear attenuates up to ~11 dB and rolls off highs down to ~1.4 kHz
        float farL = MathF.Max(0f, lateral) * headShadow;  // Left ear is far when source is on Right (+lateral)
        float farR = MathF.Max(0f, -lateral) * headShadow; // Right ear is far when source is on Left (-lateral)

        float distAtten = 1.0f / (0.65f + 0.35f * effDist);
        float targetGainL = AudioConstants.DbToLinear(-farL * 10.5f) * distAtten * outGain;
        float targetGainR = AudioConstants.DbToLinear(-farR * 10.5f) * distAtten * outGain;

        float cutShadowL = 17500f * MathF.Pow(1400f / 17500f, farL);
        float cutShadowR = 17500f * MathF.Pow(1400f / 17500f, farR);
        _shadowLpL.Configure(BiquadFilterType.LowPass, ctx.SampleRate, cutShadowL, 0.707);
        _shadowLpR.Configure(BiquadFilterType.LowPass, ctx.SampleRate, cutShadowR, 0.707);

        // 3. Pinna Elevation spectral notch (6.2 kHz below ear -> 10.8 kHz overhead)
        float elevNorm = (effElDeg + 90f) / 180f; // 0 = below, 0.5 = ear level, 1.0 = overhead
        float pinnaNotchHz = 6200f + elevNorm * 4600f;
        float pinnaDepthDb = -7.5f * (1f - MathF.Abs(elevNorm - 0.5f) * 0.45f) * (0.4f + 0.6f * headShadow);
        _pinnaElevL.Configure(BiquadFilterType.Peaking, ctx.SampleRate, pinnaNotchHz, 2.4, pinnaDepthDb);
        _pinnaElevR.Configure(BiquadFilterType.Peaking, ctx.SampleRate, pinnaNotchHz, 2.4, pinnaDepthDb);

        // 4. Front-Back pinna cue (subtle 3.2 kHz dip behind head, slight +1.8 dB presence in front)
        float fbGainDb = (frontBack * 3.0f - 1.2f) * headShadow;
        _frontBackL.Configure(BiquadFilterType.Peaking, ctx.SampleRate, 3200.0, 1.1, fbGainDb);
        _frontBackR.Configure(BiquadFilterType.Peaking, ctx.SampleRate, 3200.0, 1.1, fbGainDb);

        // 5. Distance air absorption rolloff
        float airCut = Math.Clamp(19000f - (effDist - 0.5f) * 950f, 5200f, 19000f);
        _airLpL.Configure(BiquadFilterType.LowPass, ctx.SampleRate, airCut, 0.707);
        _airLpR.Configure(BiquadFilterType.LowPass, ctx.SampleRate, airCut, 0.707);

        float roomDelSamplesL = 0.013f * ctx.SampleRate;
        float roomDelSamplesR = 0.019f * ctx.SampleRate;
        float roomMix = roomCue * (0.14f + 0.14f * Math.Clamp((effDist - 0.5f) / 8f, 0f, 1f));

        float[] srcL = input.Left, srcR = input.Right;
        float[] dstL = output.Left, dstR = output.Right;

        for (int i = 0; i < ctx.BlockSize; i++)
        {
            // Collapse input cleanly to virtual point source (preserving slight stereo spread when near)
            float mono = 0.5f * (srcL[i] + srcR[i]);
            float srcEarL = mono * 0.85f + srcL[i] * 0.15f;
            float srcEarR = mono * 0.85f + srcR[i] * 0.15f;

            float dL = _delayLSmoother.Next(targetDelayL);
            float dR = _delayRSmoother.Next(targetDelayR);
            float gL = _gainLSmoother.Next(targetGainL);
            float gR = _gainRSmoother.Next(targetGainR);

            float earL = _itdDelayL.Read(dL);
            float earR = _itdDelayR.Read(dR);
            _itdDelayL.Write(srcEarL);
            _itdDelayR.Write(srcEarR);

            earL = _airLpL.ProcessSample(_frontBackL.ProcessSample(_pinnaElevL.ProcessSample(_shadowLpL.ProcessSample(earL)))) * gL;
            earR = _airLpR.ProcessSample(_frontBackR.ProcessSample(_pinnaElevR.ProcessSample(_shadowLpR.ProcessSample(earR)))) * gR;

            if (roomMix > 0.001f)
            {
                float reflL = _roomDelayL.Read(roomDelSamplesL) * roomMix;
                float reflR = _roomDelayR.Read(roomDelSamplesR) * roomMix;
                _roomDelayL.Write(mono * 0.65f);
                _roomDelayR.Write(mono * 0.65f);
                earL += reflL + reflR * 0.35f;
                earR += reflR + reflL * 0.35f;
            }

            dstL[i] = AudioConstants.SoftLimit(earL);
            dstR[i] = AudioConstants.SoftLimit(earR);
        }

        Volatile.Write(ref _liveAzimuthDeg, effAzDeg);
        Volatile.Write(ref _liveElevationDeg, effElDeg);
        Volatile.Write(ref _liveDistanceM, effDist);
        Volatile.Write(ref _liveItdMs, itdSec * 1000f);
        UpdateAudioMeters(output);
    }

    private static float WrapDegrees(float deg)
    {
        float w = ((deg + 180f) % 360f + 360f) % 360f - 180f;
        return w;
    }
}
