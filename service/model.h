#pragma once
// Data model shared by collectors, analyzer and protocol.

#include <cstdint>
#include <string>
#include <vector>

namespace hs {

/// Per-process rates over the last sampling interval.
struct ProcessStat {
  uint32_t pid = 0;
  std::string name;
  double cpuPercent = 0;        // % of all logical processors
  double hardFaultsPerSec = 0;  // page faults that had to read from disk
  double ioBytesPerSec = 0;     // read + write + other transfer bytes
  uint64_t privateBytes = 0;    // commit charge
  int64_t createTime = 0;       // FILETIME; with pid, identifies this process instance
  double gpuPercent = 0;        // share of the system's busiest GPU engine (the one in Sample::gpuPercent)
  int64_t privateWorkingSetBytes = -1;  // private pages currently in physical RAM, -1 if not measured
  double ioSharePercent = -1;   // share of measured process I/O counters, not disk-only; -1 = unavailable
  double ioReadBytesPerSec = 0;  // read transfer rate across all process I/O
  double ioWriteBytesPerSec = 0; // write transfer rate across all process I/O
};

/// Kernel DPC/ISR time attributed to one driver over the last interval.
struct DriverStat {
  std::string name;
  double dpcMs = 0;
  double isrMs = 0;
  double maxMs = 0;  // longest single DPC or ISR
  uint32_t count = 0;
};

/// One second of system state.
struct Sample {
  int64_t unixMs = 0;

  double cpuPercent = 0;
  double dpcPercent = 0;
  double isrPercent = 0;
  double maxCoreInterruptPercent = 0;  // worst single core DPC+ISR share
  double cpuPerformancePercent = -1;   // CPU speed as % of base clock (>100 = turbo), -1 = unknown
  double maxCoreCpuPercent = -1;       // busiest logical processor, -1 = no usable interval
  double cpuPerformanceLimitPercent = -1;  // guaranteed performance as % of nominal; not actual clock
  double cpuLimitFlags = -1;           // opaque Windows reason flags; -1 = unavailable
  double processorQueueLength = -1;    // threads ready to run, excluding those already running
  uint32_t logicalProcessors = 0;      // denominator for interpreting the system-wide queue
  double contextSwitchesPerSec = -1;   // system-wide thread switches per second
  double performanceCoreBusyPercent = -1;  // hybrid CPUs: average use of performance cores, -1 = not hybrid/unknown
  double efficiencyCoreBusyPercent = -1;   // hybrid CPUs: average use of efficiency cores, -1 = not hybrid/unknown
  std::string powerMode;               // Windows effective power mode (powerModeName), "" = unknown

  double gpuPercent = -1;  // busiest GPU engine, -1 = unknown
  std::string gpuEngine;   // that engine's type, e.g. "3d"
  double gpuMemoryUsedMb = -1;        // dedicated memory on the adapter closest to capacity
  double gpuMemoryCapacityMb = -1;    // physical capacity of that same adapter
  double gpuMemoryEngineBusy = -1;    // busiest engine on that adapter, not necessarily the system-wide busiest

  uint32_t memoryLoadPercent = 0;
  uint64_t availableMb = 0;
  uint64_t totalMemoryMb = 0;     // zero when physical memory size is unknown
  double nonpagedPoolMb = -1;    // kernel and driver allocations that must stay in RAM
  double modifiedPagesMb = -1;   // changed memory waiting to be written before Windows can reuse it
  double commitPercent = 0;
  double hardFaultsPerSec = -1;  // -1 = no usable process-rate sample
  double pagesInputPerSec = -1;   // pages read to resolve hard faults, including mapped files (not only pagefile)
  double pagesOutputPerSec = -1;  // pages written to free physical memory

  double diskLatencyMs = -1;  // worst disk average latency, -1 = unknown
  double diskQueueDepth = -1; // worst disk queue depth, -1 = unknown
  double diskWriteLatencyMs = -1;  // system-wide average write latency
  std::string windowsDrive;       // Windows volume, e.g. "C:", not a pagefile location
  double windowsDriveFreeMb = -1;
  double windowsDriveFreePercent = -1;
  double windowsDriveLatencyMs = -1;  // same volume's average read/write completion time

  double rtLatenessMs = 0;      // worst wake-up delay of a time-critical thread
  double normalLatenessMs = 0;  // worst wake-up delay of a normal-priority thread

  std::vector<ProcessStat> topCpu;
  std::vector<ProcessStat> topHardFaults;
  std::vector<ProcessStat> topIo;
  std::vector<ProcessStat> topMemory;
  std::vector<ProcessStat> topGpu;
  std::vector<DriverStat> topDrivers;
  bool driverTraceActive = false;
};

enum class Health { Good = 0, Warn = 1, Bad = 2 };

/// A suspected cause. `score` is severity plus strength past the warning threshold.
struct Finding {
  std::string category;  // driver, interrupts, cpu, memory, disk, latency, stall
  std::string culprit;   // process/driver name
  std::string detail;    // human-readable evidence
  Health severity = Health::Warn;
  double score = 0;
  uint32_t pid = 0;         // the blamed process instance, or 0 when the culprit is not one specific process
  int64_t createTime = 0;   // FILETIME of that instance, so a reused PID is never mistaken for it
  double processIoSharePercent = -1;  // process-I/O share on disk findings; -1 = unavailable
};

struct Assessment {
  Health health = Health::Good;
  bool stall = false;
  std::vector<Finding> findings;  // findings that can delay the late thread first, then by score, descending
  std::string summary;
};

/// A contiguous period of bad health and/or stalls.
struct Incident {
  int64_t startMs = 0;
  int64_t endMs = 0;
  bool stall = false;
  Health worst = Health::Good;
  double peakRtLatenessMs = 0;
  double peakNormalLatenessMs = 0;
  std::string summary;
  std::vector<Finding> findings;  // from the worst second of the episode
  bool marked = false;            // created by the user (Capture now) rather than detected
  std::string freeze;             // app or mouse, with precise timestamps rather than inclusive sample times
};

const char* healthName(Health health);

}  // namespace hs
