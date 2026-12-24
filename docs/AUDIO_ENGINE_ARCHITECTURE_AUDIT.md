# TwinSync Audio Engine Architecture Audit

Date: 2026-12-24
Audited branch: `feature/multi-output-optimization`
Audited HEAD: `3d89b14323d650ee5d62a2b92c72f0b5e3f9e6cf`
Protected reference branch: `stable/v0.4.0-working` (read-only; do not modify)

## Executive summary

The current application has a working shared-capture / independent-output routing architecture. It must remain the production fallback. The current drift controller is a queue-centering controller, not a measured common master clock. The current implementation does not yet provide enough clock-domain telemetry to claim sample-clock synchronization or acoustic synchronization.

No production audio code was changed as part of this audit.

## Existing architecture

1. `MainWindow.Start_Click` creates one `ConfigurableLoopbackCapture` from the selected render endpoint.
2. Each selected output gets its own `AudioRoute`, `FloatQueueProvider`, bounded float ring, EQ, gain, delay/buffer settings, and `WasapiOut`.
3. `Capture_DataAvailable` applies capture gain and fans the same captured packet to every route.
4. `FloatQueueProvider.Read` is called by each WASAPI renderer and consumes from its route's ring.
5. The UI samples queue occupancy every 250 ms; Auto Queue aggregates callback telemetry and adjusts effective buffer.
6. Auto Re-Sync runs every 5 seconds and requests a temporary queue re-centering pulse. It does not restart WASAPI clients.
7. Profiles and learning are persisted under the current user's AppData. JSONL diagnostics are written under LocalAppData.

## Existing files inspected

- `AudioRoute.cs`: route lifecycle, per-output ring queue, rendering, linear interpolation, PI queue servo, soft-sync pulse.
- `ConfigurableLoopbackCapture.cs`: shared-mode WASAPI loopback capture.
- `MainWindow.xaml.cs`: device enumeration, route startup/shutdown, fan-out, timers, manual controls, learning.
- `MainWindow.xaml`: existing user controls and layout.
- `OutputDeviceViewModel.cs`: per-device settings and queue presentation.
- `QueueAutoTuner.cs`: callback-level queue windows and gradual effective-buffer decisions.
- `LearningEngine.cs`: persistent profiles, stable-session scoring, recommendations.
- `DiagnosticsLogging.cs`: JSONL session and periodic telemetry.
- `TwinSync.csproj`: .NET 8 WPF, NAudio 2.2.1.
- Windows build and self-contained publish GitHub Actions workflows.
- README files and license.

## Confirmed strengths to preserve

- One shared loopback capture source.
- Independent bounded output queues and independent WASAPI render clients.
- Existing per-output manual Delay, Buffer, Volume, EQ, Drift Correction and Auto Queue settings.
- Capture Gain and requested capture buffer settings.
- Existing device selection checkboxes and source/output feedback prevention.
- Existing local profile persistence and explicit user-approved learning recommendations.
- Existing Auto Queue telemetry, fault reporting, test tone, diagnostics logging and Windows publish workflow.
- Existing continuous playback behavior below the target queue once primed.

## Technical gaps and risks

### 1. No explicit master audio timeline

Captured packets are fanned out as byte buffers. There is no shared frame sequence/timestamp abstraction, capture-clock observation, or per-output consumed-frame timeline tied to a common monotonic clock.

### 2. Queue occupancy is not clock drift measurement

The current PI controller estimates correction from instantaneous queue error relative to `Delay + Buffer`. Queue error also includes startup fill, callback scheduling jitter, device buffering, capture delivery jitter, and recovery events. Its reported ppm is therefore the controller's applied trim, not a validated physical clock-drift measurement.

### 3. Current resampling is linear interpolation

The current renderer uses linear interpolation and a variable source-frame consumption ratio. This is a useful minimal interpolator, but it is not a high-quality asynchronous sample-rate converter and does not provide pitch-neutral time-stretch guarantees. Ratio changes must be bounded and smoothed; a higher-quality ASRC must be evaluated separately.

### 4. Real-time lock contention

Capture writes and WASAPI reads take the same per-route monitor lock. The ring is bounded and the callbacks avoid much allocation, but a blocked audio callback remains a crackle/dropout risk. Any lock-free replacement must be separately tested and must not replace the fallback queue prematurely.

### 5. Overflow and underrun observability

The ring currently drops oldest frames on overflow. Underruns are tracked as cumulative starved frames, while explicit overflow counters, recovery-event counters, variance, and detailed correction confidence are not fully represented in the route diagnostics.

### 6. Auto Queue timebase

Auto Queue collects real queue samples from output callbacks, but its decision windows are accumulated using four UI monitor ticks rather than a monotonic one-second interval. The learning telemetry should distinguish sampled queue occupancy from actual endpoint presentation.

### 7. Diagnostics and UI thread

The diagnostics timer serializes and flushes JSONL samples from the WPF dispatcher. This is outside the audio callback, but filesystem stalls can affect UI responsiveness. A bounded background diagnostics writer is preferable for the experimental engine.

### 8. Test coverage

The repository tree currently contains no dedicated automated test project. GitHub Actions currently provides Windows .NET 8 build and publish workflows; successful compilation is not evidence of multi-device synchronization, audio quality, or long-duration stability.

## Experimental architecture proposal

Keep the existing `AudioRoute` path unchanged as `Existing Engine`. Add new types under a separate namespace/folder, initially disabled and not selected by default.

Proposed conceptual pipeline:

`Shared Capture` -> `Timestamped Master Frame Stream` -> `Per-output bounded queue` -> `Per-output ASRC` -> `Existing independent WASAPI render endpoint`

The master timeline must use a monotonic high-resolution timebase and capture frame position. Each output must report rendered frame counts and available endpoint clock/position observations where NAudio/WASAPI exposes them. Measurements must include confidence and stale/invalid states.

The drift estimator must separate:
- capture packet arrival jitter;
- queue occupancy and queue target error;
- rendered frame consumption;
- endpoint audio clock rate/position;
- software scheduling delay.

Queue occupancy may be used for reserve/health control, but it must not be presented as proof of clock drift or acoustic presentation time.

The ASRC must maintain a per-output ratio, smooth ratio transitions, preserve continuity across blocks, and have explicit bounds. Evaluate a windowed-sinc/polyphase implementation or a well-tested ASRC dependency before selecting an implementation. Do not silently use queue frame dropping as a synchronization correction.

The experimental engine must expose confidence and correction status. If the endpoint clock data is unavailable or insufficient, report drift as unavailable and disable automatic correction rather than inventing a value.

## Staged implementation plan

### Phase 0 — Baseline and audit
- Preserve the current routing implementation.
- Record baseline build and workflow state.
- Add isolated architecture and test documentation.

### Phase 1 — Testable primitives
- Add deterministic unit tests for monotonic clock mapping, frame counters, queue telemetry, drift estimator confidence, controller bounds, and ratio ramping.
- Add a dedicated experimental namespace without changing production route selection.
- Add a fake clock and synthetic output-clock drift harness.

### Phase 2 — Master timeline and telemetry
- Add timestamped capture frame blocks and a common monotonic master clock.
- Add per-output rendered-frame counters and independent bounded queues.
- Add diagnostic labels distinguishing queue, clock, and acoustic synchronization.

### Phase 3 — ASRC and controller
- Implement and validate high-quality per-output ASRC.
- Add a filtered drift estimator with confidence gating, anti-windup, bounded slew, and no correction on insufficient data.
- Keep queue target control independent from clock-rate estimation.

### Phase 4 — Experimental route integration
- Add safe engine selection and explicit stop/restart warning if switching requires it.
- Keep existing engine as default and fallback.
- Preserve all current controls and profiles.

### Phase 5 — Auto Queue, learning and diagnostics
- Add queue variance, underrun/overflow/recovery counters, correction status, and explanations.
- Learn only from sufficient stable session telemetry.
- Never overwrite manual settings without explicit approval.
- Move experimental JSONL writes to a bounded background writer.

### Phase 6 — Hardware validation
- Run two- and three-output tests, mixed Bluetooth/wired, different sample rates, 10/30-minute sessions, disconnect/reconnect, load, and underrun recovery.
- Compare both engines using repeatable telemetry.
- Do not claim acoustic alignment without a physical end-to-end measurement setup.

## Branch and delivery safeguards

- All development commits must target `feature/multi-output-optimization`.
- Never create commits, update refs, or push to `stable/v0.4.0-working`.
- Do not make the experimental engine the default until automated and hardware acceptance criteria pass.
- Report actual commit SHAs, Windows build/publish workflow results, artifacts, and untested hardware scenarios.
- A CI build is a compile check only; it is not a substitute for real-time Windows audio tests.
