using System;

namespace TwinSync;

internal sealed class AudioEqualizer
{
    private static readonly double[] CenterFrequencies = { 80, 250, 1000, 4000, 10000 };
    private readonly PeakingFilter[,] filters;
    private readonly int[] currentLevels = new int[5];
    private readonly int channels;
    private readonly int sampleRate;

    public AudioEqualizer(int sampleRate, int channels)
    {
        this.sampleRate = sampleRate;
        this.channels = channels;
        filters = new PeakingFilter[5, channels];
        for (int band = 0; band < 5; band++)
            for (int channel = 0; channel < channels; channel++)
                filters[band, channel] = new PeakingFilter();
    }

    // Coefficients and filter state are updated on the audio thread only.
    public void SetLevels(int bass, int lowMid, int mid, int presence, int treble)
    {
        SetBand(0, bass); SetBand(1, lowMid); SetBand(2, mid);
        SetBand(3, presence); SetBand(4, treble);
    }

    private void SetBand(int band, int requestedLevel)
    {
        int level = Math.Clamp(requestedLevel, -12, 12);
        if (level == currentLevels[band]) return;
        currentLevels[band] = level;
        double frequency = Math.Min(CenterFrequencies[band], sampleRate * 0.45);
        for (int channel = 0; channel < channels; channel++)
            filters[band, channel].Configure(sampleRate, frequency, 0.9, level);
    }

    public float ProcessSample(float sample, int channel)
    {
        for (int band = 0; band < 5; band++)
            sample = filters[band, channel].Process(sample);
        return sample;
    }

    // Soft-knee limiter controls digital peaks after EQ and gain.
    public static float ApplyPeakLimiter(float sample)
    {
        if (!float.IsFinite(sample)) return 0f;
        float magnitude = Math.Abs(sample);
        if (magnitude <= 0.88f) return sample;
        float t = Math.Min(1f, (magnitude - 0.88f) / 0.32f);
        float limited = 0.88f + 0.11f * (t - (t * t * t / 3f));
        return sample < 0f ? -limited : limited;
    }

    private sealed class PeakingFilter
    {
        private double b0 = 1, b1, b2, a1, a2;
        private double state1, state2;

        public void Configure(int rate, double frequency, double q, double gainDb)
        {
            if (Math.Abs(gainDb) < 0.001)
            {
                b0 = 1; b1 = 0; b2 = 0; a1 = 0; a2 = 0;
                return;
            }
            double a = Math.Pow(10, gainDb / 40.0);
            double omega = 2.0 * Math.PI * frequency / rate;
            double cosine = Math.Cos(omega);
            double alpha = Math.Sin(omega) / (2.0 * q);
            double a0 = 1.0 + alpha / a;
            b0 = (1.0 + alpha * a) / a0;
            b1 = (-2.0 * cosine) / a0;
            b2 = (1.0 - alpha * a) / a0;
            a1 = (-2.0 * cosine) / a0;
            a2 = (1.0 - alpha / a) / a0;
        }

        public float Process(float input)
        {
            double output = b0 * input + state1;
            state1 = b1 * input - a1 * output + state2;
            state2 = b2 * input - a2 * output;
            return (float)output;
        }
    }
}
