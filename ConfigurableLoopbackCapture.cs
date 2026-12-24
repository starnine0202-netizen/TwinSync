using System;
using NAudio.CoreAudioApi;

namespace TwinSync;

// Configurable shared-mode WASAPI loopback capture.
internal sealed class ConfigurableLoopbackCapture : WasapiCapture
{
    public ConfigurableLoopbackCapture(MMDevice device, int bufferMilliseconds)
        : base(device, false, Math.Clamp(bufferMilliseconds, 40, 250))
    {
    }

    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}
