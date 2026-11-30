#pragma once
// Windows performance counters (PDH) that need no admin rights: how busy each GPU engine is and
// which processes use it, CPU speed/limits, runnable threads and paging traffic.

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
  /// PID and that process's share of the busiest engine, highest first; only processes above zero on that engine.
  std::vector<std::pair<uint32_t, double>> topProcesses;
};

/// Totals each engine across processes and ranks processes by their share of the busiest one, keeping at most `top`.
GpuSummary summarizeGpu(const std::vector<GpuEngineUse>& uses, size_t top);

/// Reads the counters once per call. Counters that are unavailable leave their Sample fields at -1.
class PerfCounters {
 public:
  PerfCounters();
  PerfCounters(const PerfCounters&) = delete;
  PerfCounters& operator=(const PerfCounters&) = delete;
  ~PerfCounters();
  /// Fills GPU, CPU speed/limits, processor queue and paging fields; returns at most `top` GPU processes by PID
  /// (named by the caller, which knows the process list). Never throws on OS failure.
  std::vector<std::pair<uint32_t, double>> collect(Sample& sample, size_t top);

 private:
  PDH_HQUERY query_ = nullptr;
  PDH_HCOUNTER gpu_ = nullptr;
  PDH_HCOUNTER cpuPerformance_ = nullptr;
  PDH_HCOUNTER cpuLimit_ = nullptr;
  PDH_HCOUNTER cpuLimitFlags_ = nullptr;
  PDH_HCOUNTER processorQueue_ = nullptr;
  PDH_HCOUNTER pagesInput_ = nullptr;
  PDH_HCOUNTER pagesOutput_ = nullptr;
  /// Adds an optional counter, logging once on failure; unavailable counters keep their fields at -1.
  void addCounter(const wchar_t* path, PDH_HCOUNTER& counter);
  /// Reads a nonnegative finite value, or leaves the field unavailable on failure or counter warm-up.
  static void readCounter(PDH_HCOUNTER counter, double& value);
  std::vector<std::byte> buffer_;
  std::vector<GpuEngineUse> uses_;
  bool warnedCollect_ = false;
};

}  // namespace hs
