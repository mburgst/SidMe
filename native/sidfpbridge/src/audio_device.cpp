#include "sidfp_audio.h"
#include "audio_output.h"

#include <memory>

struct SidFpAudioDevice
{
    SidFpFill fill;
    void* user;
    uint32_t channels;
    sidfp::detail::AudioOutput output;

    static void onFrames(void* context, int16_t* samples, uint32_t frames)
    {
        auto* device = static_cast<SidFpAudioDevice*>(context);
        device->fill(device->user, samples, frames * device->channels);
    }
};

SidFpAudioDevice* sidfp_audio_open(int rate, int channels, int nullDevice, SidFpFill fill, void* user)
{
    if (rate <= 0 || (channels != 1 && channels != 2) || !fill)
        return nullptr;
    try
    {
        auto device = std::make_unique<SidFpAudioDevice>();
        device->fill = fill;
        device->user = user;
        device->channels = static_cast<uint32_t>(channels);
        if (device->output.init({rate, channels, nullDevice != 0}, SidFpAudioDevice::onFrames, device.get()) != 0)
            return nullptr;
        return device.release();
    }
    catch (...)
    {
        return nullptr;
    }
}

int sidfp_audio_start(SidFpAudioDevice* device)
{
    try
    {
        return device ? device->output.start() : -1;
    }
    catch (...)
    {
        return -1;
    }
}

void sidfp_audio_stop(SidFpAudioDevice* device)
{
    if (device)
        device->output.stop();
}

int sidfp_audio_restart(SidFpAudioDevice* device)
{
    try
    {
        return device && device->output.restart() ? 1 : 0;
    }
    catch (...)
    {
        return 0;
    }
}

const char* sidfp_audio_backend(SidFpAudioDevice* device)
{
    return device ? device->output.backendName() : "none";
}

void sidfp_audio_close(SidFpAudioDevice* device)
{
    delete device;
}
