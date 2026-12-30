#include "audio_output.h"

#include <atomic>
#include <chrono>
#include <cstdarg>
#include <initializer_list>
#include <mutex>

#if !defined(_WIN32)
#include <dlfcn.h>
#endif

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

#if !defined(_WIN32)
        // alsa-lib and JACK report every failed probe on stderr, which is the
        // TUI's terminal. With no sound server, each start from the stopped state
        // tries every backend again, and they printed some twenty lines over the
        // screen, scrolling it; the last column, which no row write reaches, kept
        // the rest. miniaudio loads both at run time and installs no handler, so
        // these are installed just before either backend is tried: a PulseAudio
        // or PipeWire setup never gets that far, and never loads either library.
        // Each library stays open for good, because the handler lives in its
        // globals and must outlast miniaudio's own dlclose. One gap is left on
        // purpose: an ALSA configuration that routes the default device to JACK
        // loads libjack through alsa-plugins during the ALSA probe, and with no
        // JACK server running it can print once before the JACK probe silences
        // it. Closing that would load libjack on every ALSA probe.
        void quietAlsaError(const char*, int, const char*, int, const char*, ...) {}
        void quietAlsaLog(int, int, const char*, int, const char*, int, const char*, va_list) {}
        void quietJack(const char*) {}

        /// The first of the names that loads, in miniaudio's own order, so both
        /// end up with the same library.
        void* openLibrary(std::initializer_list<const char*> names)
        {
            for (const char* name : names)
            {
                if (void* library = dlopen(name, RTLD_NOW | RTLD_LOCAL))
                    return library;
            }
            return nullptr;
        }

        template <typename Function>
        Function findSymbol(void* library, const char* name)
        {
            return reinterpret_cast<Function>(dlsym(library, name));
        }

        void quietBackendProbe(ma_backend backend)
        {
            static std::once_flag alsaOnce;
            static std::once_flag jackOnce;
            if (backend == ma_backend_alsa)
            {
                std::call_once(alsaOnce, [] {
                    void* alsa = openLibrary({"libasound.so.2", "libasound.so"});
                    if (alsa == nullptr)
                        return;

                    // The handler every alsa-lib has, which plugins built against
                    // older headers still call directly...
                    using ErrorHandler = void (*)(const char*, int, const char*, int, const char*, ...);
                    if (auto set = findSymbol<int (*)(ErrorHandler)>(alsa, "snd_lib_error_set_handler"))
                        set(&quietAlsaError);

                    // ...and the logger that alsa-lib 1.2.15 put in front of it.
                    using LogHandler = void (*)(int, int, const char*, int, const char*, int, const char*, va_list);
                    if (auto set = findSymbol<LogHandler (*)(LogHandler)>(alsa, "snd_lib_log_set_handler"))
                        set(&quietAlsaLog);
                });
            }
            else if (backend == ma_backend_jack)
            {
                std::call_once(jackOnce, [] {
                    void* jack = openLibrary({"libjack.so", "libjack.so.0"});
                    if (jack == nullptr)
                        return;

                    using SetFunction = void (*)(void (*)(const char*));
                    if (auto set = findSymbol<SetFunction>(jack, "jack_set_error_function"))
                        set(&quietJack);
                    if (auto set = findSymbol<SetFunction>(jack, "jack_set_info_function"))
                        set(&quietJack);
                });
            }
        }
#else
        // Windows has no ALSA, and miniaudio reaches JACK there only after
        // WASAPI, DirectSound and WinMM have all failed to come up.
        void quietBackendProbe(ma_backend) {}
#endif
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
        // The backend of the last device opened, for backendName() without the
        // lock: -1 before the first.
        std::atomic<int> openedBackend{-1};
        // When the stream last stopped playing, or was opened. Moves only on a
        // real started-to-stopped transition: the bridge calls stop() on an idle
        // device before every load, and that must not hide minutes of idling.
        std::chrono::steady_clock::time_point idleSince{};

        AudioFormat format{48000, 2, false};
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
            if (initialized)
                openedBackend.store(static_cast<int>(context.backend), std::memory_order_release);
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
            const int first = format.nullDevice ? static_cast<int>(ma_backend_null) : 0;
            for (int candidate = first; candidate <= static_cast<int>(ma_backend_null); ++candidate)
            {
                const auto backend = static_cast<ma_backend>(candidate);
                if (backend == ma_backend_custom)
                    continue;

                quietBackendProbe(backend);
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
                return !format.nullDevice;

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

    const char* AudioOutput::backendName() const
    {
        const int backend = device_ ? device_->openedBackend.load(std::memory_order_acquire) : -1;
        return backend < 0 ? "none" : ma_get_backend_name(static_cast<ma_backend>(backend));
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

    bool AudioOutput::restart()
    {
        std::lock_guard<std::mutex> guard(device_->lock);
        if (!device_->initialized || !ma_device_is_started(&device_->device))
            return false;

        device_->close();
        if (device_->open() != MA_SUCCESS && device_->openOnAnyBackend() != MA_SUCCESS)
            return false;
        return ma_device_start(&device_->device) == MA_SUCCESS;
    }

    void AudioOutput::uninit()
    {
        std::lock_guard<std::mutex> guard(device_->lock);
        device_->close();
        device_->releaseContext();
    }
}
