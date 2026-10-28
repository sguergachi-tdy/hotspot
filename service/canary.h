#pragma once
// Stall canary: a thread that sleeps on a high-resolution timer and records
// how late it wakes up. Lateness at TIME_CRITICAL priority means the CPU was
// taken by DPC/ISR or power-state transitions; at NORMAL priority it reflects
// the CPU contention ordinary applications experience.

#include <windows.h>

#include <atomic>
#include <cstdint>
#include <thread>

#include "util.h"

namespace hs {

class StallCanary {
 public:
  /// `priority` is a THREAD_PRIORITY_* value; `periodMs` the wake-up interval.
  StallCanary(const char* name, int priority, uint32_t periodMs);
  ~StallCanary();
  StallCanary(const StallCanary&) = delete;
  StallCanary& operator=(const StallCanary&) = delete;

  void start();
  void stop();
  /// Worst lateness (ms) since the previous call; resets the accumulator.
  double takeWorstLatenessMs();

 private:
  void run();

  const char* name_;
  int priority_;
  uint32_t periodMs_;
  LARGE_INTEGER frequency_{};
  UniqueHandle stopEvent_;
  std::atomic<int64_t> worstTicks_{0};
  std::thread thread_;
};

}  // namespace hs
