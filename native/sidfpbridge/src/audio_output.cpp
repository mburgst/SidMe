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
        // idle for a good part of that window. That costs a new server connection
        // plus a stream (miniaudio gives every PulseAudio device its own
        // pa_context); keeping the ma_context only saves reloading libpulse and the
        // context-level connect.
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

        /// Opens the device on the current context.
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

        /// Opens the device on the first backend that can open one, in miniaudio's
        /// own order, ending with the null device. This is the fallback that
        /// ma_device_init(nullptr, ...) performs internally, and that a single
        /// ma_context_init loses: it settles on the first backend whose context
        /// comes up (WASAPI in a VM with no endpoint, PulseAudio with no server)
        /// even when no device can be opened on it, and the player then refused
        /// to start where it used to run silently.
        ma_result openOnAnyBackend()
        {
            close();
            releaseContext();

            ma_result result = MA_NO_BACKEND;
            for (int candidate = 0; candidate <= static_cast<int>(ma_backend_null); ++candidate)
            {
                const auto backend = static_cast<ma_backend>(candidate);
                if (backend == ma_backend_custom)
                    continue;

                if (ma_context_init(&backend, 1, nullptr, &context) != MA_SUCCESS)
                    continue;

                contextReady = true;
                result = open();
                if (result == MA_SUCCESS)
                    return result;

                releaseContext();
            }
            return result;
        }

        void close()
        {
            if (!initialized)
                return;

            ma_device_uninit(&device);
            initialized = false;
        }

        void releaseContext()
        {
            if (!contextReady)
                return;

            ma_context_uninit(&context);
            contextReady = false;
        }

        bool shouldReopen() const
        {
            if (!contextReady)
                return false;

            // The null device is the fallback for "no audio at all". Settling on it
            // for good meant that one start while the sound server was restarting,
            // or before WSLg's had come up, left the session silent until the app
            // was restarted, with the clock running as if all were well. Every
            // start from the stopped state tries the real backends again first.
            if (context.backend == ma_backend_null)
                return true;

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
        return static_cast<int>(device_->openOnAnyBackend());
    }

    int AudioOutput::start()
    {
        std::lock_guard<std::mutex> guard(device_->lock);

        // Asking miniaudio rather than keeping a flag: it can stop or restart a
        // device by itself, for example when the default output changes.
        if (device_->initialized && ma_device_is_started(&device_->device))
            return static_cast<int>(MA_SUCCESS);

        // A device that is closed, because an earlier reopen failed, is opened
        // again here rather than left dead for the life of the handle. If the
        // context itself has gone bad (a restarted sound server, a switched sink),
        // rebuild it and fall back across backends the way init does.
        if (!device_->initialized || device_->shouldReopen())
        {
            device_->close();
            // From the null device, back to the top of the backend list: open()
            // on the current context would only open the null device again.
            const bool onNull = device_->contextReady && device_->context.backend == ma_backend_null;
            ma_result opened = device_->contextReady && !onNull ? device_->open() : MA_DEVICE_NOT_INITIALIZED;
            if (opened != MA_SUCCESS)
                opened = device_->openOnAnyBackend();
            if (opened != MA_SUCCESS)
                return static_cast<int>(opened);
        }

        const ma_result started = ma_device_start(&device_->device);
        if (started == MA_SUCCESS)
            return static_cast<int>(started);

        // A device whose stream died under it fails to start: a restarted Windows
        // Audio service invalidates the WASAPI client, a restarted PulseAudio or
        // PipeWire server the stream. Nothing reopened it, so every later start
        // failed the same way for the rest of the session. Reopen once and retry.
        device_->close();
        ma_result reopened = device_->contextReady ? device_->open() : MA_DEVICE_NOT_INITIALIZED;
        if (reopened != MA_SUCCESS)
            reopened = device_->openOnAnyBackend();
        if (reopened != MA_SUCCESS)
            return static_cast<int>(reopened);

        return static_cast<int>(ma_device_start(&device_->device));
    }

    void AudioOutput::stop()
    {
        std::lock_guard<std::mutex> guard(device_->lock);
        if (!device_->initialized)
            return;

        // Anything but stopped, not just started: miniaudio's own notification
        // thread restarts a device after a default-device change, outside this
        // lock, and a stop that saw "starting" and returned left it playing
        // silence and holding the stream. ma_device_stop waits for an in-flight
        // start or stop to finish.
        if (ma_device_get_state(&device_->device) == ma_device_state_stopped)
            return;

        ma_device_stop(&device_->device);
        device_->idleSince = std::chrono::steady_clock::now();
    }

    void AudioOutput::uninit()
    {
        std::lock_guard<std::mutex> guard(device_->lock);
        device_->close();
        device_->releaseContext();
    }
}
