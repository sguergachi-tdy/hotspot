#pragma once
// Windows performance counters (PDH) that need no admin rights: how busy each GPU engine is and
// which processes use it, GPU memory, CPU speed/limits, scheduling and memory/storage activity.

#include <windows.h>
#include <pdh.h>

#include <cstddef>
#include <cstdint>
#include <optional>
#include <span>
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
  double memoryAdapterBusy = -1;  // busiest engine on the requested adapter, -1 when not seen
  /// PID and that process's share of the busiest engine, highest first; only processes above zero on that engine.
  std::vector<std::pair<uint32_t, double>> topProcesses;
};

/// Totals each engine, ranks GPU processes, and optionally measures engine use on one memory adapter.
GpuSummary summarizeGpu(const std::vector<GpuEngineUse>& uses, size_t top, std::wstring_view memoryAdapter = {});

/// Reads the counters once per call. Counters that are unavailable leave their Sample fields at -1.
class PerfCounters {
 public:
  PerfCounters();
  PerfCounters(const PerfCounters&) = delete;
  PerfCounters& operator=(const PerfCounters&) = delete;
  ~PerfCounters();
  /// Fills optional GPU, CPU, memory and storage fields; returns at most `top` GPU processes by PID
  /// (named by the caller, which knows the process list). Never throws on OS failure.
  std::vector<std::pair<uint32_t, double>> collect(Sample& sample, size_t top);

 private:
  PDH_HQUERY query_ = nullptr;
  PDH_HCOUNTER gpu_ = nullptr;
  PDH_HCOUNTER gpuMemory_ = nullptr;
  PDH_HCOUNTER cpuPerformance_ = nullptr;
  PDH_HCOUNTER cpuLimit_ = nullptr;
  PDH_HCOUNTER cpuLimitFlags_ = nullptr;
  PDH_HCOUNTER processorQueue_ = nullptr;
  PDH_HCOUNTER pagesInput_ = nullptr;
  PDH_HCOUNTER pagesOutput_ = nullptr;
  PDH_HCOUNTER contextSwitches_ = nullptr;
  PDH_HCOUNTER nonpagedPool_ = nullptr;
  PDH_HCOUNTER modifiedPages_ = nullptr;
  PDH_HCOUNTER diskWriteLatency_ = nullptr;
  PDH_HCOUNTER windowsDriveLatency_ = nullptr;
  std::wstring windowsDriveRoot_;
  bool warnedDriveSpace_ = false;
  std::vector<std::pair<std::wstring, double>> gpuMemoryCapacities_;
  /// Adds an optional counter, logging once on failure; unavailable counters keep their fields at -1.
  void addCounter(const wchar_t* path, PDH_HCOUNTER& counter);
  /// Reads a nonnegative finite value, or leaves the field unavailable on failure or counter warm-up.
  static void readCounter(PDH_HCOUNTER counter, double& value, double scale = 1);
  /// Samples space available to the collector on the Windows volume, without a PDH dependency.
  void readWindowsDriveSpace(Sample& sample);
  /// Reads a wildcard counter; the returned items are valid until the next array read.
  std::optional<std::span<const PDH_FMT_COUNTERVALUE_ITEM_W>> readArray(PDH_HCOUNTER counter);
  /// Caches dedicated capacities by adapter LUID; software and shared-only adapters are omitted.
  void readGpuCapacities();
  /// Records the GPU closest to dedicated capacity and returns its identity for the engine check.
  std::wstring_view readGpuMemory(Sample& sample);
  std::vector<std::byte> buffer_;
  std::vector<GpuEngineUse> uses_;
  bool warnedCollect_ = false;
};

}  // namespace hs
