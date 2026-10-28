#pragma once
// Once-per-second system sampler: one NtQuerySystemInformation call for all
// processes, per-core CPU/DPC/ISR times, memory, and physical disk counters.

#include <windows.h>
#include <winioctl.h>

#include <cstddef>
#include <string>
#include <unordered_map>
#include <vector>

#include "metrics.h"
#include "model.h"
#include "util.h"

namespace hs {

class SystemSampler {
 public:
  SystemSampler();
  /// Fills the CPU, memory, disk and process fields of `sample`. Never throws on OS failure.
  void collect(Sample& sample);

 private:
  struct ProcessHistory {
    int64_t createTime = 0;
    uint64_t cpuTime = 0;
    uint64_t hardFaults = 0;
    uint64_t ioBytes = 0;
  };
  struct Disk {
    UniqueHandle handle;
    DISK_PERFORMANCE previous{};
    bool hasPrevious = false;
  };

  void collectProcesses(Sample& sample, double elapsedSeconds);
  void collectCpu(Sample& sample);
  void collectMemory(Sample& sample);
  void collectDisks(Sample& sample);
  void openDisks();

  std::vector<std::byte> processBuffer_;
  std::unordered_map<uint32_t, ProcessHistory> history_;
  std::unordered_map<uint32_t, ProcessHistory> nextHistory_;
  std::vector<ProcessorTimes> previousCpu_;
  std::vector<Disk> disks_;
  uint64_t ticksSinceDiskScan_ = 0;
  LARGE_INTEGER qpcFrequency_{};
  LARGE_INTEGER lastQpc_{};
  uint32_t logicalProcessors_ = 1;
  bool warnedProcessQuery_ = false;
};

}  // namespace hs
