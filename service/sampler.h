#pragma once
// Once-per-second system sampler: one NtQuerySystemInformation call for all
// processes, per-core CPU/DPC/ISR times, memory, physical disk counters, and GPU and CPU-clock counters.
// The process query runs on its own thread: with hundreds of processes and thousands of threads
// under heavy CPU load it can take over a second, and it must not delay the rest of the sample.

#include <windows.h>
#include <winioctl.h>

#include <atomic>
#include <condition_variable>
#include <cstddef>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <unordered_map>
#include <vector>

#include "counters.h"
#include "metrics.h"
#include "model.h"
#include "util.h"

namespace hs {

class SystemSampler {
 public:
  SystemSampler();
  SystemSampler(const SystemSampler&) = delete;
  SystemSampler& operator=(const SystemSampler&) = delete;
  /// Stops the process-query thread.
  ~SystemSampler();
  /// Fills the CPU, memory, disk, GPU and process fields of `sample`. Never throws on OS failure.
  /// Process fields come from a process query that finished since the last call; they are left empty otherwise.
  void collect(Sample& sample);

 private:
  /// The per-process part of a sample, from one process query.
  struct ProcessSnapshot {
    double hardFaultsPerSec = -1;
    std::vector<ProcessStat> topCpu;
    std::vector<ProcessStat> topHardFaults;
    std::vector<ProcessStat> topIo;
    std::vector<ProcessStat> topMemory;
    /// Name and creation time of every process seen, so GPU users (known only by PID) can be named.
    std::unordered_map<uint32_t, std::pair<std::string, int64_t>> identities;
  };
  struct ProcessHistory {
    int64_t createTime = 0;
    uint64_t cpuTime = 0;
    uint64_t hardFaults = 0;
    uint64_t ioBytes = 0;
    uint64_t ioReadBytes = 0;
    uint64_t ioWriteBytes = 0;
  };
  struct Disk {
    UniqueHandle handle;
    DISK_PERFORMANCE previous{};
    bool hasPrevious = false;
  };

  /// Starts a process query and copies in the latest result, waiting only briefly for this one.
  /// Each result is used for one second only, so a slow query leaves a second unmeasured instead of repeating the last one.
  /// Names the GPU users in `gpu` from the latest process list.
  void collectProcesses(Sample& sample, const std::vector<std::pair<uint32_t, double>>& gpu);
  /// Runs queries on request until the sampler is destroyed.
  void processWorker();
  /// One process query; rates cover the time since the previous query. Process thread only.
  bool queryProcesses(ProcessSnapshot& out);
  void collectCpu(Sample& sample);
  void collectMemory(Sample& sample);
  void collectDisks(Sample& sample);
  void openDisks();
  /// Reads each logical processor's core type (efficiency class) for the P-core/E-core split.
  void readCoreTypes();
  /// Subscribes to Windows effective power mode changes; on older Windows the mode stays unknown.
  void watchPowerMode();

  // Owned by the process thread.
  std::vector<std::byte> processBuffer_;
  std::unordered_map<uint32_t, ProcessHistory> history_;
  std::unordered_map<uint32_t, ProcessHistory> nextHistory_;
  LARGE_INTEGER lastProcessQpc_{};
  uint64_t lastSlowQueryLogMs_ = 0;
  bool warnedProcessQuery_ = false;

  // Shared between the tick and the process thread, guarded by processMutex_.
  std::mutex processMutex_;
  std::condition_variable processChanged_;
  bool processBusy_ = false;
  bool stopping_ = false;
  std::optional<ProcessSnapshot> latestProcesses_;
  uint64_t latestProcessesAtMs_ = 0;
  bool latestProcessesUsed_ = false;

  PerfCounters counters_;

  std::vector<ProcessorTimes> previousCpu_;
  std::vector<uint8_t> efficiencyClass_;
  // Written by a Windows notification thread; -1 until the first notification.
  std::atomic<int> powerMode_{-1};
  HMODULE powrprof_ = nullptr;
  void* powerModeRegistration_ = nullptr;
  std::vector<Disk> disks_;
  uint64_t ticksSinceDiskScan_ = 0;
  /// Rate-limits detailed diagnostics when system calls are slow.
  uint64_t lastSlowSampleLogMs_ = 0;
  LARGE_INTEGER qpcFrequency_{};
  uint32_t logicalProcessors_ = 1;
  // Last, so it starts after, and is joined before, everything it uses.
  std::thread processThread_;
};

}  // namespace hs
