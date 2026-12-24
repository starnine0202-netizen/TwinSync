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
- A 500 ms background timer samples `WasapiOut.GetPosition()`; the WPF diagnostics timer only reads the cached result. Endpoint COM calls are kept off both the dispatcher and the real-time render callback.
- In NAudio 2.2.1, `WasapiOut.GetPosition()` is based on `IAudioClock` and uses an internally QPC-adjusted position. NAudio converts the clock position into bytes using `OutputWaveFormat`; in shared mode this is the provider stream format and Windows may convert it to the endpoint mix format.
- The reported playback-position bytes are converted back to frames using that mapped stream format, then compared with Stopwatch elapsed time by `EndpointClockMonitor`.
- Endpoint samples are diagnostic only. They do not feed the existing PI queue servo or the experimental correction controller.

## Important limits

- This is hardware audio-clock telemetry exposed through NAudio, not a raw `IAudioClock::GetPosition` / `IAudioClock::GetFrequency` / QPC tuple captured directly by this application. The NAudio wrapper internally applies QPC adjustment and returns a mapped byte position.
- The capture callback timestamp describes packet delivery to the application, not the physical ADC capture instant.
- Queue frames dequeued from the ring and playback-position frames reported through WASAPI are deliberately logged as separate counters.
- The sample is not speaker acoustic presentation time. Driver buffering, Bluetooth codecs, DSP, amplifier and transducer latency are not measured.
- No experimental correction, new resampler, WASAPI restart, queue clear, or production audio-path replacement is enabled in this phase.
- No acoustic synchronization claim is made. Physical end-to-end measurement is still required.


## Phase 3: per-output master-frame consumption

- Every capture packet is written to each output ring with its original master-frame index.
- Each ring maintains a parallel frame-tag array. The render callback updates the latest tagged source frame actually dequeued by that output.
- Synthetic test-tone frames remain untagged and do not masquerade as captured master frames.
- Diagnostics record each output's latest consumed master-frame index and the monotonic timestamp of that render callback.
- `MasterFrameSkewCalculator` reports the spread between output read positions only when at least two valid snapshots are within 50 ms of one another and are no older than 500 ms.
- The reported value is the spread in source frames consumed by the WASAPI provider callbacks. It includes the effects of the configured per-output queue delay/buffer and is not a measurement of samples currently reaching the speakers.
- This remains passive telemetry: it does not alter playback, queue targets, manual settings, drift correction, or WASAPI lifecycle.
