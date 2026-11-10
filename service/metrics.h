#pragma once
// Pure arithmetic helpers used by the sampler (kept separate so they are testable).

#include <cstdint>
#include <vector>

namespace hs {

/// Cumulative per-processor times in 100 ns units (layout matches the kernel's).
struct ProcessorTimes {
  int64_t idle = 0;
  int64_t kernel = 0;  // includes idle, DPC and interrupt time
  int64_t user = 0;
  int64_t dpc = 0;
  int64_t interrupt = 0;
};

struct CpuBreakdown {
  double busyPercent = 0;
  double dpcPercent = 0;
  double interruptPercent = 0;
  double maxCoreInterruptPercent = 0;
  double maxCoreBusyPercent = -1;  // unavailable until a positive-length per-core interval exists
};

/// Computes CPU usage between two snapshots. Mismatched sizes leave usage at zero and busiest core unavailable.
CpuBreakdown computeCpu(const std::vector<ProcessorTimes>& previous, const std::vector<ProcessorTimes>& current);

/// Rate of a monotonically increasing counter; a reset (current < previous) yields 0.
double ratePerSecond(uint64_t current, uint64_t previous, double elapsedSeconds);

/// part / whole as a percentage, clamped to [0, 100]; 0 when whole is 0.
double percentOf(double part, double whole);

}  // namespace hs
