#include "metrics.h"

#include <algorithm>
#include <iterator>

namespace hs {

double percentOf(double part, double whole) {
  if (whole <= 0) return 0;
  return std::clamp(part * 100.0 / whole, 0.0, 100.0);
}

double ratePerSecond(uint64_t current, uint64_t previous, double elapsedSeconds) {
  if (current < previous || elapsedSeconds <= 0) return 0;
  return static_cast<double>(current - previous) / elapsedSeconds;
}

CpuBreakdown computeCpu(const std::vector<ProcessorTimes>& previous, const std::vector<ProcessorTimes>& current,
                        const std::vector<uint8_t>& efficiencyClass) {
  CpuBreakdown result;
  if (previous.size() != current.size() || current.empty()) return result;

  const bool hybrid = efficiencyClass.size() == current.size() &&
                      std::ranges::min(efficiencyClass) != std::ranges::max(efficiencyClass);
  const uint8_t slowest = hybrid ? std::ranges::min(efficiencyClass) : 0;
  const uint8_t fastest = hybrid ? std::ranges::max(efficiencyClass) : 0;
  double total = 0, busy = 0, dpc = 0, interrupt = 0;
  double fastTotal = 0, fastBusy = 0, slowTotal = 0, slowBusy = 0;
  for (size_t i = 0; i < current.size(); ++i) {
    const ProcessorTimes& a = previous[i];
    const ProcessorTimes& b = current[i];
    const double coreTotal = static_cast<double>((b.kernel - a.kernel) + (b.user - a.user));
    const double coreIdle = static_cast<double>(b.idle - a.idle);
    const double coreDpc = static_cast<double>(b.dpc - a.dpc);
    const double coreInterrupt = static_cast<double>(b.interrupt - a.interrupt);
    if (coreTotal <= 0) continue;
    result.maxCoreBusyPercent = std::max(result.maxCoreBusyPercent, percentOf(coreTotal - coreIdle, coreTotal));
    total += coreTotal;
    busy += coreTotal - coreIdle;
    dpc += coreDpc;
    interrupt += coreInterrupt;
    result.maxCoreInterruptPercent =
        std::max(result.maxCoreInterruptPercent, percentOf(coreDpc + coreInterrupt, coreTotal));
    if (hybrid && efficiencyClass[i] == fastest) {
      fastTotal += coreTotal;
      fastBusy += coreTotal - coreIdle;
    } else if (hybrid && efficiencyClass[i] == slowest) {
      slowTotal += coreTotal;
      slowBusy += coreTotal - coreIdle;
    }
  }
  result.busyPercent = percentOf(busy, total);
  result.dpcPercent = percentOf(dpc, total);
  result.interruptPercent = percentOf(interrupt, total);
  if (fastTotal > 0 && slowTotal > 0) {
    result.performanceCoreBusyPercent = percentOf(fastBusy, fastTotal);
    result.efficiencyCoreBusyPercent = percentOf(slowBusy, slowTotal);
  }
  return result;
}

const char* powerModeName(int mode) {
  // Order of the Windows EFFECTIVE_POWER_MODE enum (powersetting.h).
  constexpr const char* kNames[] = {"battery-saver", "best-efficiency", "balanced", "high-performance",
                                    "max-performance", "game", "mixed-reality"};
  return mode >= 0 && mode < static_cast<int>(std::size(kNames)) ? kNames[mode] : "";
}

}  // namespace hs
