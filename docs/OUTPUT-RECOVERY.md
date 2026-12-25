# Output endpoint recovery

TwinSync checks for missing selected output routes every two seconds while the shared capture session is active.

When a selected route is absent, recovery:
1. Resolves a fresh Core Audio endpoint wrapper using the saved Windows endpoint ID.
2. Confirms that the endpoint is in the Active state.
3. Creates a new WASAPI route with the existing per-output profile.
4. Adds the route to the synchronized registry and starts playback.
5. Resets that output's queue observation so the new route warms up from fresh measurements.

The shared capture stream and other output routes are not restarted. If WASAPI is not ready immediately after Bluetooth reports Active, the attempt is disposed and retried on the next poll.

Recovery currently depends on the Windows endpoint ID remaining stable across disconnect/reconnect. Re-pairing that creates a different endpoint ID requires a stopped-session device refresh and profile remapping; it is intentionally not guessed.
