#include "filter_gate.h"

#include <residfp/residfp.h>

namespace sidfp::detail
{
    namespace
    {
        struct FilterValues
        {
            double range = -1.0;   // nothing set yet: the first one in sets its own
            int caps = -1;

            bool operator==(const FilterValues& other) const { return range == other.range && caps == other.caps; }
        };

        std::mutex gateMutex;
        std::condition_variable gateChanged;
        FilterValues inForce;
        int holders = 0;
        uint64_t nextTicket = 0;
        uint64_t serving = 0;

        void setShared(const FilterValues& values)
        {
            // Any chip sets them for all. This one plays nothing, and is never freed:
            // it would have to outlive every engine.
            static auto* const chip = new reSIDfp::residfp;
            chip->setFilter6581Range(values.range);
            chip->set6581caps(values.caps == 1 ? reSIDfp::CAPS2200
                : values.caps == 2 ? reSIDfp::CAPS330 : reSIDfp::CAPS470);
        }
    }

    FilterGate::FilterGate(const SidFpSettings& settings)
        : concerned_(settings.emulationEngine == 0)
    {
        if (!concerned_)
            return;

        const FilterValues wanted{settings.filter6581Range, settings.caps6581};
        std::unique_lock<std::mutex> lock(gateMutex);
        const uint64_t ticket = nextTicket++;
        gateChanged.wait(lock, [&] { return serving == ticket && (holders == 0 || inForce == wanted); });
        if (!(inForce == wanted))
        {
            setShared(wanted);
            inForce = wanted;
        }
        holders++;
        serving++;
        lock.unlock();
        gateChanged.notify_all();
    }

    FilterGate::~FilterGate()
    {
        if (!concerned_)
            return;
        {
            std::lock_guard<std::mutex> lock(gateMutex);
            holders--;
        }
        gateChanged.notify_all();
    }
}
