# Experimental Audio Engine (Phase 2)

This namespace remains isolated from correction and resampling decisions. The production route is still the fallback and no experimental drift estimate is applied to its playback ratio.

## Phase 1 primitives

- `MasterAudioClock`: monotonic software timeline advanced by captured frame counts.
- `ClockDriftEstimator`: estimates a frame clock rate against monotonic elapsed time. Queue occupancy is not an input.
- `DriftCorrectionController`: confidence-gated, bounded correction with a slew limit.
- `SmoothResamplingRatio`: bounded, gradual ratio target transitions for a future asynchronous sample-rate converter.

## Phase 2 telemetry

- Capture callbacks are stamped with a monotonically increasing master-frame position and a Stopwatch timestamp.
- Each route records the most recently received master-frame range and capture packet timestamp.
- Queue counters distinguish input frames received, frames enqueued, overflow frames, WASAPI frames requested, and source frames dequeued.
- `EndpointClockMonitor` consumes the byte position from NAudio `WasapiOut.GetPosition()`, converts it using the initialized endpoint output format, and estimates endpoint clock rate against a monotonic timestamp.
- Endpoint clock sampling runs only from diagnostics sampling. It does not run inside the render callback and does not feed the existing PI queue servo.

## Important limits

- `WasapiOut.GetPosition()` exposes endpoint output position in bytes; this is stronger telemetry than queue occupancy or source-reader consumption, but it is still not acoustic presentation time at the speaker.
- The returned position is sampled through NAudio and bracketed with Stopwatch timestamps. It is not a raw `IAudioClock::GetPosition` plus native QPC tuple; sampling uncertainty must be retained.
- Capture packet callback timestamps describe delivery to the application, not necessarily the hardware capture instant. They are diagnostic timing markers, not proof of a physical capture clock.
- Queue frames dequeued from the ring and endpoint frames reported by WASAPI are deliberately logged as separate counters.
- No experimental correction, new resampler, WASAPI restart, queue clear, or production audio-path replacement is enabled in this phase.
- No acoustic synchronization claim is made. Physical end-to-end measurement is still required.
