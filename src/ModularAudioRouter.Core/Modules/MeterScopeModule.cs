using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Core.Modules;

public sealed class MeterScopeModule : ModuleBase
{
    public const int InAudio = 0;
    public const int InCv = 1;
    public const int OutAudioThru = 0;
    public const int OutCvThru = 1;

    public const int ScopeLength = 1024;

    private readonly float[] _audioRing = new float[ScopeLength];
    private readonly float[] _cvRing = new float[ScopeLength];
    private int _writeIndex;

    private float _rmsLeft;
    private float _rmsRight;
    private float _peakHoldLeft;
    private float _peakHoldRight;
    private float _cvMin;
    private float _cvMax;
    private volatile bool _clipped;

    public override string TypeId => "meter_scope";
    public override string DisplayName => "Meter & Scope";
    public override ModuleCategory Category => ModuleCategory.Monitor;

    public float RmsLeft => Volatile.Read(ref _rmsLeft);
    public float RmsRight => Volatile.Read(ref _rmsRight);
    public float PeakHoldLeft => Volatile.Read(ref _peakHoldLeft);
    public float PeakHoldRight => Volatile.Read(ref _peakHoldRight);
    public float CvMin => Volatile.Read(ref _cvMin);
    public float CvMax => Volatile.Read(ref _cvMax);
    public bool Clipped => _clipped;

    public void ResetPeakHoldAndClip()
    {
        Volatile.Write(ref _peakHoldLeft, 0f);
        Volatile.Write(ref _peakHoldRight, 0f);
        _clipped = false;
    }

    public MeterScopeModule(int id)
        : base(
            id,
            [
                new PortDescriptor(InAudio, "Audio In", PortKind.Audio, PortDirection.Input, "Stereo audio to meter and scope"),
                new PortDescriptor(InCv, "CV In", PortKind.Cv, PortDirection.Input, "Control voltage to monitor on oscilloscope"),
            ],
            [
                new PortDescriptor(OutAudioThru, "Audio Thru", PortKind.Audio, PortDirection.Output, "Unmodified audio pass-through"),
                new PortDescriptor(OutCvThru, "CV Thru", PortKind.Cv, PortDirection.Output, "Unmodified CV pass-through"),
            ],
            [])
    { }

    public override void Reset()
    {
        base.Reset();
        Array.Clear(_audioRing);
        Array.Clear(_cvRing);
        Volatile.Write(ref _writeIndex, 0);
        ResetPeakHoldAndClip();
    }

    public override void Process(in ProcessContext ctx)
    {
        AudioBuffer audioIn = ctx.GetAudioIn(InAudio);
        CvBuffer cvIn = ctx.GetCvIn(InCv);
        AudioBuffer audioOut = ctx.GetAudioOut(OutAudioThru);
        CvBuffer cvOut = ctx.GetCvOut(OutCvThru);

        audioOut.CopyFrom(audioIn);
        cvOut.CopyFrom(cvIn);

        float[] l = audioIn.Left;
        float[] r = audioIn.Right;
        float[] cv = cvIn.Values;

        double sumSqL = 0.0;
        double sumSqR = 0.0;
        float peakL = 0f;
        float peakR = 0f;
        float minCv = float.MaxValue;
        float maxCv = float.MinValue;

        int w = Volatile.Read(ref _writeIndex);
        for (int i = 0; i < ctx.BlockSize; i++)
        {
            float sl = l[i];
            float sr = r[i];
            float scv = cv[i];

            sumSqL += sl * sl;
            sumSqR += sr * sr;
            float al = MathF.Abs(sl);
            float ar = MathF.Abs(sr);
            if (al > peakL) peakL = al;
            if (ar > peakR) peakR = ar;
            if (al >= 0.999f || ar >= 0.999f) _clipped = true;

            if (scv < minCv) minCv = scv;
            if (scv > maxCv) maxCv = scv;

            _audioRing[w] = 0.5f * (sl + sr);
            _cvRing[w] = scv;
            w = (w + 1) & (ScopeLength - 1);
        }

        Volatile.Write(ref _writeIndex, w);

        float rmsL = (float)Math.Sqrt(sumSqL / Math.Max(1, ctx.BlockSize));
        float rmsR = (float)Math.Sqrt(sumSqR / Math.Max(1, ctx.BlockSize));
        Volatile.Write(ref _rmsLeft, rmsL);
        Volatile.Write(ref _rmsRight, rmsR);

        float holdL = MathF.Max(peakL, Volatile.Read(ref _peakHoldLeft) * 0.992f);
        float holdR = MathF.Max(peakR, Volatile.Read(ref _peakHoldRight) * 0.992f);
        Volatile.Write(ref _peakHoldLeft, holdL);
        Volatile.Write(ref _peakHoldRight, holdR);

        if (minCv <= maxCv)
        {
            Volatile.Write(ref _cvMin, minCv);
            Volatile.Write(ref _cvMax, maxCv);
        }

        UpdateAudioMeters(audioIn);
        UpdateCvMeter(cvIn);
    }

    /// <summary>
    /// Copies the latest 1024 samples in chronological order (oldest -> newest) for UI oscilloscope rendering.
    /// </summary>
    public void CopyScopeSnapshots(Span<float> audioDest, Span<float> cvDest)
    {
        int count = Math.Min(ScopeLength, Math.Min(audioDest.Length, cvDest.Length));
        int head = Volatile.Read(ref _writeIndex);
        int start = (head - count) & (ScopeLength - 1);

        for (int i = 0; i < count; i++)
        {
            int idx = (start + i) & (ScopeLength - 1);
            audioDest[i] = _audioRing[idx];
            cvDest[i] = _cvRing[idx];
        }
    }
}
