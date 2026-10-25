#include "audio_output.h"

#include <chrono>
#include <mutex>

// Declarations only; miniaudio_impl.c is the one translation unit that
// compiles the implementation.
#include "miniaudio.h"

namespace sidfp::detail
{
    namespace
    {
        // PulseAudio's module-suspend-on-idle suspends a sink once nothing has
        // played on it for 5 s by default. A stream that sat corked through that
        // comes back barely consuming: under WSLg the first start after a pause
        // delivered about two callbacks a second, so playback stalled with a full
        // ring and a frozen clock, and only a second stop/start cycle recovered it.
        // A freshly created stream never shows this, so reopen one that has been
        // idle for a good part of that window. With the context kept open this is
        // only a stream creation, not a reconnect to the server.
        constexpr auto PulseReopenAfterIdle = std::chrono::seconds(3);
    }

    struct AudioOutput::Device
    {
        // Serialises init, start, stop and uninit. They are called from the
        // P/Invoke threads and from the render thread (which stops the device when
        // playback ends by itself), and a reopen must not race any of them. The
        // device callback never takes it, and ma_device_stop only waits for the
        // callback, so holding it across ma_device_stop cannot deadlock.
        std::mutex lock;

        ma_context context{};
        bool contextReady = false;

        // miniaudio's worker thread holds &device from ma_device_init until
        // ma_device_uninit, so this lives on the heap at a fixed address.
        ma_device device{};
        bool initialized = false;
        // When the stream last stopped playing, or was opened. Moves only on a
        // real started-to-stopped transition: the bridge calls stop() on an idle
        // device before every load, and that must not hide minutes of idling.
        std::chrono::steady_clock::time_point idleSince{};

        AudioFormat format{48000, 2};
        Callback callback = nullptr;
        void* user = nullptr;

        static void onData(ma_device* device, void* output, const void* input, ma_uint32 frameCount)
        {
            (void)input;
            auto* self = static_cast<Device*>(device->pUserData);
            if (self != nullptr && self->callback != nullptr)
                self->callback(self->user, static_cast<int16_t*>(output), frameCount);
        }

        ma_result open()
        {
            ma_device_config config = ma_device_config_init(ma_device_type_playback);
            config.playback.format = ma_format_s16;
            config.playback.channels = static_cast<ma_uint32>(format.channels);
            config.sampleRate = static_cast<ma_uint32>(format.sampleRate);
            config.dataCallback = &Device::onData;
            config.pUserData = this;

            const ma_result result = ma_device_init(&context, &config, &device);
            initialized = result == MA_SUCCESS;
            idleSince = std::chrono::steady_clock::now();
            return result;
        }

        void close()
        {
            if (!initialized)
                return;

            ma_device_uninit(&device);
            initialized = false;
        }

        bool shouldReopen() const
        {
            return context.backend == ma_backend_pulseaudio
                && std::chrono::steady_clock::now() - idleSince >= PulseReopenAfterIdle;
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
        std::lock_guard<std::mutex> guard(device_->lock);
        device_->format = format;
        device_->callback = callback;
        device_->user = user;

        if (!device_->contextReady)
        {
            const ma_result result = ma_context_init(nullptr, 0, nullptr, &device_->context);
            if (result != MA_SUCCESS)
                return static_cast<int>(result);
            device_->contextReady = true;
        }

        return static_cast<int>(device_->open());
    }

    int AudioOutput::start()
    {
        std::lock_guard<std::mutex> guard(device_->lock);
        if (!device_->initialized)
            return static_cast<int>(MA_DEVICE_NOT_INITIALIZED);

        // Asking miniaudio rather than keeping a flag: it can stop a device by
        // itself, for example when the output is lost.
        if (ma_device_is_started(&device_->device))
            return static_cast<int>(MA_SUCCESS);

        if (device_->shouldReopen())
        {
            device_->close();
            const ma_result reopened = device_->open();
            if (reopened != MA_SUCCESS)
                return static_cast<int>(reopened);
        }

        return static_cast<int>(ma_device_start(&device_->device));
    }

    void AudioOutput::stop()
    {
        std::lock_guard<std::mutex> guard(device_->lock);
        if (!device_->initialized || !ma_device_is_started(&device_->device))
            return;

        ma_device_stop(&device_->device);
        device_->idleSince = std::chrono::steady_clock::now();
    }

    void AudioOutput::uninit()
    {
        std::lock_guard<std::mutex> guard(device_->lock);
        device_->close();
        if (device_->contextReady)
        {
            ma_context_uninit(&device_->context);
            device_->contextReady = false;
        }
    }
}
