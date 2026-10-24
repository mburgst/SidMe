#include "audio_output.h"

// Declarations only; miniaudio_impl.c is the one translation unit that
// compiles the implementation.
#include "miniaudio.h"

namespace sidfp::detail
{
    struct AudioOutput::Device
    {
        // miniaudio's worker thread holds &device from ma_device_init until
        // ma_device_uninit, so this lives on the heap at a fixed address.
        ma_device device{};
        bool initialized = false;
        Callback callback = nullptr;
        void* user = nullptr;

        static void onData(ma_device* device, void* output, const void* input, ma_uint32 frameCount)
        {
            (void)input;
            auto* self = static_cast<Device*>(device->pUserData);
            if (self != nullptr && self->callback != nullptr)
                self->callback(self->user, static_cast<int16_t*>(output), frameCount);
        }
    };

    AudioOutput::AudioOutput()
        : device_(std::make_unique<Device>())
    {
    }

    AudioOutput::~AudioOutput()
    {
        uninit();
    }

    int AudioOutput::init(const AudioFormat& format, Callback callback, void* user)
    {
        device_->callback = callback;
        device_->user = user;

        ma_device_config config = ma_device_config_init(ma_device_type_playback);
        config.playback.format = ma_format_s16;
        config.playback.channels = static_cast<ma_uint32>(format.channels);
        config.sampleRate = static_cast<ma_uint32>(format.sampleRate);
        config.dataCallback = &Device::onData;
        config.pUserData = device_.get();

        const ma_result result = ma_device_init(nullptr, &config, &device_->device);
        device_->initialized = result == MA_SUCCESS;
        return static_cast<int>(result);
    }

    int AudioOutput::start()
    {
        if (!device_->initialized)
            return static_cast<int>(MA_DEVICE_NOT_INITIALIZED);

        return static_cast<int>(ma_device_start(&device_->device));
    }

    void AudioOutput::stop()
    {
        if (device_->initialized)
            ma_device_stop(&device_->device);
    }

    void AudioOutput::uninit()
    {
        if (!device_->initialized)
            return;

        ma_device_uninit(&device_->device);
        device_->initialized = false;
    }
}
