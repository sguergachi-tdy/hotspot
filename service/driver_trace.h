#pragma once
// Per-driver DPC/ISR latency via a private ETW SystemTraceProvider session
// (no kernel driver, no TDH). Requires administrator/LocalSystem; when not
// available the trace stays inactive and retries periodically.

#include <windows.h>
#include <evntcons.h>
#include <evntrace.h>

#include <atomic>
#include <cstdint>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "model.h"
#include "util.h"

namespace hs {

/// Sorted kernel module bases; maps a code address to the module containing it.
class DriverTable {
 public:
  static constexpr size_t kNotFound = static_cast<size_t>(-1);
  /// Replaces contents with (base address, name) pairs; zero bases are dropped.
  void assign(std::vector<std::pair<uint64_t, std::string>> modules);
  /// Index of the module whose base is the greatest one <= address, or kNotFound.
  size_t find(uint64_t address) const;
  const std::string& name(size_t index) const { return modules_[index].second; }
  size_t size() const { return modules_.size(); }

 private:
  std::vector<std::pair<uint64_t, std::string>> modules_;
};

class DriverLatencyTrace {
 public:
  DriverLatencyTrace();
  ~DriverLatencyTrace();
  DriverLatencyTrace(const DriverLatencyTrace&) = delete;
  DriverLatencyTrace& operator=(const DriverLatencyTrace&) = delete;

  void start();
  void stop();
  bool active() const { return active_.load(); }
  /// Stops tracing for `milliseconds` (self-governor), then resumes automatically.
  void pauseFor(int64_t milliseconds);
  /// Reloads the kernel module list (new drivers load at runtime).
  void refreshDrivers();
  /// Returns the top drivers by DPC+ISR time since the last call and resets counters.
  std::vector<DriverStat> drain(size_t topCount);

 private:
  struct Accumulator {
    int64_t dpcTicks = 0;
    int64_t isrTicks = 0;
    int64_t maxTicks = 0;
    uint32_t count = 0;
  };

  static void WINAPI onEvent(PEVENT_RECORD record);
  void handle(const EVENT_RECORD& record);
  void run();
  /// Starts the kernel session; returns the StartTrace status (ERROR_SUCCESS on success).
  ULONG startSession();
  void stopSession();

  SRWLOCK lock_ = SRWLOCK_INIT;
  DriverTable table_;
  std::vector<Accumulator> accumulators_;  // table_.size() + 1 (last = unknown)

  LARGE_INTEGER frequency_{};
  UniqueHandle wakeEvent_;
  std::atomic<bool> stopping_{false};
  std::atomic<bool> active_{false};
  std::atomic<int64_t> pausedUntilMs_{0};
  std::thread thread_;
};

}  // namespace hs
