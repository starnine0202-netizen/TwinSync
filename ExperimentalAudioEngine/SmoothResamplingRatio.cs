using System;

namespace TwinSync.ExperimentalAudioEngine;

/// <summary>
/// Smoothly slews a source-frames-per-output-frame ratio. This is a control primitive,
/// not an ASRC implementation; a production resampler must consume this ratio continuously.
/// </summary>
internal sealed class SmoothResamplingRatio
{
    private readonly double minimumRatio;
    private readonly double maximumRatio;
    private readonly double maxRatioChangePerSecond;
    private double currentRatio;
    private double targetRatio;

    public SmoothResamplingRatio(double initialRatio = 1.0, double minimumRatio = 0.995,
        double maximumRatio = 1.005, double maxRatioChangePerSecond = 0.0005)
    {
        if (minimumRatio <= 0 || maximumRatio < minimumRatio) throw new ArgumentOutOfRangeException(nameof(minimumRatio));
        if (initialRatio < minimumRatio || initialRatio > maximumRatio) throw new ArgumentOutOfRangeException(nameof(initialRatio));
        if (maxRatioChangePerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(maxRatioChangePerSecond));
        this.minimumRatio = minimumRatio;
        this.maximumRatio = maximumRatio;
        this.maxRatioChangePerSecond = maxRatioChangePerSecond;
        currentRatio = targetRatio = initialRatio;
    }

    public double CurrentRatio => currentRatio;
    public double TargetRatio => targetRatio;

    public void SetTargetFromCorrectionPpm(double correctionPpm)
    {
        double ratio = 1.0 + correctionPpm / 1_000_000.0;
        targetRatio = Math.Clamp(ratio, minimumRatio, maximumRatio);
    }

    public double Advance(double elapsedSeconds)
    {
        if (elapsedSeconds < 0 || double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds))
            throw new ArgumentOutOfRangeException(nameof(elapsedSeconds));
        double maxDelta = maxRatioChangePerSecond * elapsedSeconds;
        if (Math.Abs(targetRatio - currentRatio) <= maxDelta)
            currentRatio = targetRatio;
        else
            currentRatio += Math.Sign(targetRatio - currentRatio) * maxDelta;
        return currentRatio;
    }

    public void Reset(double ratio = 1.0)
    {
        if (ratio < minimumRatio || ratio > maximumRatio) throw new ArgumentOutOfRangeException(nameof(ratio));
        currentRatio = targetRatio = ratio;
    }
}
