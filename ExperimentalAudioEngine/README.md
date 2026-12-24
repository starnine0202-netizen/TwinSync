# Experimental Audio Engine (Phase 1)

This namespace is intentionally isolated from the production `AudioRoute` implementation.
It is not wired into WASAPI and cannot be selected by users yet.

## Primitives

- `MasterAudioClock`: monotonic software timeline advanced by captured frame counts.
- `ClockDriftEstimator`: estimates rendered-frame consumption rate against elapsed monotonic time. Queue occupancy is not an input.
- `DriftCorrectionController`: confidence-gated, bounded correction with a slew limit.
- `SmoothResamplingRatio`: bounded, gradual ratio target transitions for a future asynchronous sample-rate converter.

## Important limits

- These primitives do not measure physical speaker presentation time.
- A render-frame count alone estimates the rate of the software render-consumption path. It is not proof of endpoint hardware-clock drift unless the count is tied to reliable endpoint clock/position telemetry.
- The ratio helper is not a resampler. A high-quality ASRC and endpoint-clock integration remain later phases.
- No production routing path, WASAPI lifecycle, manual control, or existing engine behavior is changed in this phase.
