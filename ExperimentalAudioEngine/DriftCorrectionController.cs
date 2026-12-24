using System;

namespace TwinSync.ExperimentalAudioEngine;

internal readonly record struct DriftCorrection(double RequestedPpm, double AppliedPpm, bool Enabled, string Status);

/// <summary>Confidence-gated, bounded and slew-limited correction controller.</summary>
internal sealed class DriftCorrectionController
{
    private readonly double maxCorrectionPpm;
    private readonly double maxSlewPpmPerSecond;
    private double appliedPpm;

    public DriftCorrectionController(double maxCorrectionPpm = 500, double maxSlewPpmPerSecond = 50)
    {
        if (maxCorrectionPpm <= 0) throw new ArgumentOutOfRangeException(nameof(maxCorrectionPpm));
        if (maxSlewPpmPerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(maxSlewPpmPerSecond));
        this.maxCorrectionPpm = maxCorrectionPpm;
        this.maxSlewPpmPerSecond = maxSlewPpmPerSecond;
    }

    public DriftCorrection Update(DriftEstimate estimate, double elapsedSeconds, bool enabled)
    {
        if (elapsedSeconds <= 0 || double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds))
            return new(0, appliedPpm, false, "invalid controller interval");

        if (!enabled || !estimate.IsValid || estimate.Confidence < 0.25)
        {
            appliedPpm = MoveTowards(appliedPpm, 0, maxSlewPpmPerSecond * elapsedSeconds);
            return new(0, appliedPpm, false, enabled ? "insufficient drift data" : "automatic correction disabled");
        }

        // Positive measured drift means the endpoint consumes frames faster than nominal.
        double requested = Math.Clamp(estimate.DriftPpm, -maxCorrectionPpm, maxCorrectionPpm);
        appliedPpm = MoveTowards(appliedPpm, requested, maxSlewPpmPerSecond * elapsedSeconds);
        return new(requested, appliedPpm, true, "bounded correction applied");
    }

    public void Reset() => appliedPpm = 0;

    private static double MoveTowards(double current, double target, double maxDelta)
    {
        if (Math.Abs(target - current) <= maxDelta) return target;
        return current + Math.Sign(target - current) * maxDelta;
    }
}
