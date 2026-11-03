#pragma once
// Windows performance counters (PDH) that need no admin rights: how busy each GPU engine is and
// which processes use it (as in Task Manager), and the CPU's current speed relative to its base clock.

#include <windows.h>
#include <pdh.h>

#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>
#include <utility>
#include <vector>

#include "model.h"

namespace hs {

/// One "GPU Engine" counter instance: one process's use of one engine of one adapter.
struct GpuEngineUse {
  uint32_t pid = 0;
  std::wstring engine;  // adapter, physical GPU and engine index, e.g. "luid_0x00000000_0x000215ed_phys_0_eng_0"
  std::wstring type;    // engine type, e.g. "3d", "videodecode"
  double percent = 0;
};

/// Splits a "pid_<pid>_luid_<high>_<low>_phys_<n>_eng_<n>_engtype_<type>" instance name. False when it does not match.
bool parseGpuInstance(std::wstring_view instance, double percent, GpuEngineUse& out);

/// One second of GPU engine use, added up the way Task Manager does.
struct GpuSummary {
  double busiestPercent = 0;  // the busiest engine's total across processes, capped at 100
  std::string busiestType;    // that engine's type, or empty when nothing was busy
  /// PID and that process's busiest-engine share, highest first; only processes above zero.
  std::vector<std::pair<uint32_t, double>> topProcesses;
};

/// Totals each engine across processes and ranks processes by their busiest engine, keeping at most `top`.
GpuSummary summarizeGpu(const std::vector<GpuEngineUse>& uses, size_t top);

/// Reads the counters once per call. Counters that are unavailable leave their Sample fields at -1.
class PerfCounters {
 public:
  PerfCounters();
  PerfCounters(const PerfCounters&) = delete;
  PerfCounters& operator=(const PerfCounters&) = delete;
  ~PerfCounters();
  /// Fills gpuPercent, gpuEngine and cpuPerformancePercent, and returns at most `top` GPU processes by PID
  /// (named by the caller, which knows the process list). Never throws on OS failure.
  std::vector<std::pair<uint32_t, double>> collect(Sample& sample, size_t top);

 private:
  PDH_HQUERY query_ = nullptr;
  PDH_HCOUNTER gpu_ = nullptr;
  PDH_HCOUNTER cpuPerformance_ = nullptr;
  std::vector<std::byte> buffer_;
  std::vector<GpuEngineUse> uses_;
  bool warnedCollect_ = false;
};

}  // namespace hs
