namespace ModularAudioRouter.Core.Dsp;

public struct ParameterSmoother
{
    private float _current;
    private float _target;
    private float _coeff;

    public float Current => _current;
    public float Target => _target;

    public void Prepare(int sampleRate, float smoothingTimeMs = 10f)
    {
        if (smoothingTimeMs <= 0f || sampleRate <= 0)
        {
            _coeff = 1f;
            return;
        }

        double samples = sampleRate * (smoothingTimeMs * 0.001);
        _coeff = (float)(1.0 - Math.Exp(-1.0 / Math.Max(1.0, samples)));
    }

    public void Reset(float value)
    {
        _current = value;
        _target = value;
    }

    public void SetTarget(float target) => _target = target;

    public float Next()
    {
        _current += _coeff * (_target - _current);
        return _current;
    }

    public float Next(float target)
    {
        _target = target;
        _current += _coeff * (_target - _current);
        return _current;
    }
}
