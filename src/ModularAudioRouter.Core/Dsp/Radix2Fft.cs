namespace ModularAudioRouter.Core.Dsp;

/// <summary>
/// Allocation-free in-place Radix-2 Cooley-Tukey FFT with Hann windowing
/// for real-time 20 Hz - 20 kHz spectrum analysis on the UI thread.
/// </summary>
public static class Radix2Fft
{
    public static void ComputeHannWindow(Span<float> window)
    {
        int n = window.Length;
        if (n <= 1)
        {
            if (n == 1) window[0] = 1f;
            return;
        }

        double factor = 2.0 * Math.PI / (n - 1);
        for (int i = 0; i < n; i++)
        {
            window[i] = (float)(0.5 * (1.0 - Math.Cos(factor * i)));
        }
    }

    /// <summary>
    /// Computes an in-place forward complex FFT. Length of <paramref name="real"/> and <paramref name="imag"/>
    /// must be an equal power of two.
    /// </summary>
    public static void Forward(Span<float> real, Span<float> imag)
    {
        int n = real.Length;
        if (n != imag.Length || n == 0 || (n & (n - 1)) != 0)
        {
            throw new ArgumentException("FFT buffer lengths must match and be a power of two.");
        }

        // Bit-reversal permutation
        int j = 0;
        for (int i = 0; i < n; i++)
        {
            if (i < j)
            {
                (real[i], real[j]) = (real[j], real[i]);
                (imag[i], imag[j]) = (imag[j], imag[i]);
            }

            int m = n >> 1;
            while (m >= 1 && j >= m)
            {
                j -= m;
                m >>= 1;
            }
            j += m;
        }

        // Iterative Cooley-Tukey butterfly stages
        for (int size = 2; size <= n; size <<= 1)
        {
            int half = size >> 1;
            double angleStep = -2.0 * Math.PI / size;
            double wStepRe = Math.Cos(angleStep);
            double wStepIm = Math.Sin(angleStep);

            for (int start = 0; start < n; start += size)
            {
                double wRe = 1.0;
                double wIm = 0.0;

                for (int k = 0; k < half; k++)
                {
                    int even = start + k;
                    int odd = even + half;

                    double oddRe = real[odd];
                    double oddIm = imag[odd];

                    double tRe = wRe * oddRe - wIm * oddIm;
                    double tIm = wRe * oddIm + wIm * oddRe;

                    double evenRe = real[even];
                    double evenIm = imag[even];

                    real[even] = (float)(evenRe + tRe);
                    imag[even] = (float)(evenIm + tIm);
                    real[odd] = (float)(evenRe - tRe);
                    imag[odd] = (float)(evenIm - tIm);

                    double nextWRe = wRe * wStepRe - wIm * wStepIm;
                    wIm = wRe * wStepIm + wIm * wStepRe;
                    wRe = nextWRe;
                }
            }
        }
    }

    /// <summary>
    /// Computes an in-place inverse complex FFT (normalized by 1/N). Zero heap allocations.
    /// </summary>
    public static void Inverse(Span<float> real, Span<float> imag)
    {
        int n = real.Length;
        for (int i = 0; i < n; i++)
        {
            imag[i] = -imag[i];
        }

        Forward(real, imag);

        float invN = 1.0f / n;
        for (int i = 0; i < n; i++)
        {
            real[i] *= invN;
            imag[i] *= -invN;
        }
    }

    /// <summary>
    /// Computes single-sided magnitude spectrum in dBFS (0 dBFS = full-scale sine) for bins 0..N/2-1,
    /// returning the dominant peak frequency in Hz (parabolically interpolated).
    /// </summary>
    public static float ComputeMagnitudeDb(
        ReadOnlySpan<float> timeSamples,
        ReadOnlySpan<float> hannWindow,
        Span<float> workReal,
        Span<float> workImag,
        Span<float> magnitudesDb,
        int sampleRate,
        out float peakDb)
    {
        int n = workReal.Length;
        for (int i = 0; i < n; i++)
        {
            workReal[i] = timeSamples[i] * hannWindow[i];
            workImag[i] = 0f;
        }

        Forward(workReal, workImag);

        // Hann coherent gain = 0.5, single-sided factor = 2 / N => total scale = 4 / N
        float normScale = 4.0f / n;
        int half = Math.Min(n / 2, magnitudesDb.Length);
        int peakBin = 1;
        float bestMag = 0f;

        for (int k = 0; k < half; k++)
        {
            float re = workReal[k];
            float im = workImag[k];
            float mag = MathF.Sqrt(re * re + im * im) * normScale;
            magnitudesDb[k] = mag > 1e-6f ? 20f * MathF.Log10(mag) : -120f;

            if (k >= 1 && mag > bestMag)
            {
                bestMag = mag;
                peakBin = k;
            }
        }

        peakDb = peakBin < half ? magnitudesDb[peakBin] : -120f;
        if (bestMag < 1e-4f || peakBin <= 0 || peakBin >= half - 1)
        {
            return 0f;
        }

        // Quadratic parabolic interpolation on log-magnitude around peak bin for sub-bin accuracy
        float alpha = magnitudesDb[peakBin - 1];
        float beta = magnitudesDb[peakBin];
        float gamma = magnitudesDb[peakBin + 1];
        float denom = alpha - 2f * beta + gamma;
        float delta = MathF.Abs(denom) > 1e-5f ? Math.Clamp(0.5f * (alpha - gamma) / denom, -0.5f, 0.5f) : 0f;
        return (peakBin + delta) * sampleRate / n;
    }

    public static string FormatFrequencyWithNote(float freqHz)
    {
        if (freqHz < 18f) return "-- Hz";
        double midiExact = 69.0 + 12.0 * Math.Log2(freqHz / 440.0);
        int midi = (int)Math.Round(midiExact);
        int noteIdx = ((midi % 12) + 12) % 12;
        int oct = (int)Math.Floor(midi / 12.0) - 1;
        string note = Modules.QuantizerModule.NoteNames[noteIdx];
        return freqHz >= 1000f
            ? $"{freqHz / 1000f:0.00} kHz ({note}{oct})"
            : $"{freqHz:0.0} Hz ({note}{oct})";
    }
}
