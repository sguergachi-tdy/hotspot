#include "metrics.h"

#include <algorithm>

namespace hs {

double percentOf(double part, double whole) {
  if (whole <= 0) return 0;
  return std::clamp(part * 100.0 / whole, 0.0, 100.0);
}

double ratePerSecond(uint64_t current, uint64_t previous, double elapsedSeconds) {
  if (current < previous || elapsedSeconds <= 0) return 0;
  return static_cast<double>(current - previous) / elapsedSeconds;
}

CpuBreakdown computeCpu(const std::vector<ProcessorTimes>& previous, const std::vector<ProcessorTimes>& current) {
  CpuBreakdown result;
  if (previous.size() != current.size() || current.empty()) return result;

  double total = 0, busy = 0, dpc = 0, interrupt = 0;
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
  }
  result.busyPercent = percentOf(busy, total);
  result.dpcPercent = percentOf(dpc, total);
  result.interruptPercent = percentOf(interrupt, total);
  return result;
}

}  // namespace hs
