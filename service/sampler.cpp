#include "sampler.h"

#include <winternl.h>

#include <algorithm>
#include <cstddef>

namespace hs {

namespace {

constexpr NTSTATUS kStatusInfoLengthMismatch = static_cast<NTSTATUS>(0xC0000004L);
constexpr size_t kInitialProcessBuffer = 512 * 1024;
constexpr size_t kMaxProcessBuffer = 64 * 1024 * 1024;
constexpr size_t kBufferSlack = 64 * 1024;
constexpr int kQueryAttempts = 4;
constexpr size_t kTopCount = 5;
constexpr uint32_t kMaxPhysicalDrives = 32;
constexpr uint64_t kDiskRescanTicks = 300;
constexpr double k100nsPerSecond = 1e7;
constexpr double k100nsPerMillisecond = 1e4;
constexpr uint64_t kBytesPerMb = 1024 * 1024;
constexpr uint32_t kSystemPid = 4;

// SYSTEM_PROCESS_INFORMATION (x64), complete through the I/O counters.
struct SpiProcess {
  ULONG NextEntryOffset;
  ULONG NumberOfThreads;
  LARGE_INTEGER WorkingSetPrivateSize;
  ULONG HardFaultCount;
  ULONG NumberOfThreadsHighWatermark;
  ULONGLONG CycleTime;
  LARGE_INTEGER CreateTime;
  LARGE_INTEGER UserTime;
  LARGE_INTEGER KernelTime;
  UNICODE_STRING ImageName;
  LONG BasePriority;
  HANDLE UniqueProcessId;
  HANDLE InheritedFromUniqueProcessId;
  ULONG HandleCount;
  ULONG SessionId;
  ULONG_PTR UniqueProcessKey;
  SIZE_T PeakVirtualSize;
  SIZE_T VirtualSize;
  ULONG PageFaultCount;
  SIZE_T PeakWorkingSetSize;
  SIZE_T WorkingSetSize;
  SIZE_T QuotaPeakPagedPoolUsage;
  SIZE_T QuotaPagedPoolUsage;
  SIZE_T QuotaPeakNonPagedPoolUsage;
  SIZE_T QuotaNonPagedPoolUsage;
  SIZE_T PagefileUsage;
  SIZE_T PeakPagefileUsage;
  SIZE_T PrivatePageCount;
  LARGE_INTEGER ReadOperationCount;
  LARGE_INTEGER WriteOperationCount;
  LARGE_INTEGER OtherOperationCount;
  LARGE_INTEGER ReadTransferCount;
  LARGE_INTEGER WriteTransferCount;
  LARGE_INTEGER OtherTransferCount;
};
static_assert(sizeof(void*) == 8, "x64 only");
static_assert(offsetof(SpiProcess, UniqueProcessId) == 0x50);
static_assert(sizeof(SpiProcess) == 0x100);

// SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION.
struct SppiEntry {
  LARGE_INTEGER IdleTime;
  LARGE_INTEGER KernelTime;
  LARGE_INTEGER UserTime;
  LARGE_INTEGER DpcTime;
  LARGE_INTEGER InterruptTime;
  ULONG InterruptCount;
};
static_assert(sizeof(SppiEntry) == 48);

struct Candidate {
  const SpiProcess* process;
  double cpu;
  double faults;
  double io;
  uint64_t privateBytes;
};

std::string processName(const SpiProcess& p, uint32_t pid) {
  if (p.ImageName.Buffer && p.ImageName.Length > 0) {
    return toUtf8(std::wstring_view(p.ImageName.Buffer, p.ImageName.Length / sizeof(wchar_t)));
  }
  return pid == kSystemPid ? "System" : "pid " + std::to_string(pid);
}

/// Copies the top-N candidates by `metric` (only those with a positive value) into `out`.
template <class Metric>
void selectTop(std::vector<Candidate>& candidates, Metric metric, std::vector<ProcessStat>& out) {
  const size_t n = std::min(kTopCount, candidates.size());
  std::partial_sort(candidates.begin(), candidates.begin() + static_cast<ptrdiff_t>(n), candidates.end(),
                    [&](const Candidate& a, const Candidate& b) { return metric(a) > metric(b); });
  out.clear();
  for (size_t i = 0; i < n && metric(candidates[i]) > 0; ++i) {
    const Candidate& c = candidates[i];
    const auto pid = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(c.process->UniqueProcessId));
    out.push_back({pid, processName(*c.process, pid), c.cpu, c.faults, c.io, c.privateBytes, c.process->CreateTime.QuadPart});
  }
}

}  // namespace

SystemSampler::SystemSampler() : processBuffer_(kInitialProcessBuffer) {
  QueryPerformanceFrequency(&qpcFrequency_);
  QueryPerformanceCounter(&lastQpc_);
  logicalProcessors_ = std::max<DWORD>(1, GetActiveProcessorCount(ALL_PROCESSOR_GROUPS));
  openDisks();
}

void SystemSampler::collect(Sample& sample) {
  LARGE_INTEGER now;
  QueryPerformanceCounter(&now);
  const double elapsed = static_cast<double>(now.QuadPart - lastQpc_.QuadPart) / static_cast<double>(qpcFrequency_.QuadPart);
  lastQpc_ = now;

  collectCpu(sample);
  collectMemory(sample);
  collectProcesses(sample, elapsed);
  if (++ticksSinceDiskScan_ >= kDiskRescanTicks) openDisks();
  collectDisks(sample);
}

void SystemSampler::collectProcesses(Sample& sample, double elapsedSeconds) {
  NTSTATUS status = kStatusInfoLengthMismatch;
  for (int attempt = 0; attempt < kQueryAttempts; ++attempt) {
    ULONG needed = 0;
    status = NtQuerySystemInformation(SystemProcessInformation, processBuffer_.data(),
                                      static_cast<ULONG>(processBuffer_.size()), &needed);
    if (status != kStatusInfoLengthMismatch) break;
    const size_t grown = std::max<size_t>(needed + kBufferSlack, processBuffer_.size() * 2);
    if (grown > kMaxProcessBuffer) break;
    processBuffer_.assign(grown, std::byte{0});
  }
  if (!NT_SUCCESS(status)) {
    if (!warnedProcessQuery_) logger::error("NtQuerySystemInformation(processes) failed: 0x{:08X}", static_cast<uint32_t>(status));
    warnedProcessQuery_ = true;
    return;
  }

  std::vector<Candidate> candidates;
  candidates.reserve(history_.size() + 16);
  nextHistory_.clear();
  const double cpuCapacity = elapsedSeconds * k100nsPerSecond * logicalProcessors_;

  size_t offset = 0;
  for (;;) {
    const auto* p = reinterpret_cast<const SpiProcess*>(processBuffer_.data() + offset);
    const auto pid = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(p->UniqueProcessId));
    if (pid != 0) {
      ProcessHistory now{p->CreateTime.QuadPart,
                         static_cast<uint64_t>(p->UserTime.QuadPart + p->KernelTime.QuadPart), p->HardFaultCount,
                         static_cast<uint64_t>(p->ReadTransferCount.QuadPart + p->WriteTransferCount.QuadPart +
                                               p->OtherTransferCount.QuadPart)};
      const auto previous = history_.find(pid);
      if (previous != history_.end() && previous->second.createTime == now.createTime) {
        const ProcessHistory& was = previous->second;
        const double cpu = percentOf(static_cast<double>(now.cpuTime - std::min(now.cpuTime, was.cpuTime)), cpuCapacity);
        const double faults = ratePerSecond(now.hardFaults, was.hardFaults, elapsedSeconds);
        const double io = ratePerSecond(now.ioBytes, was.ioBytes, elapsedSeconds);
        sample.hardFaultsPerSec += faults;
        candidates.push_back({p, cpu, faults, io, p->PagefileUsage});
      }
      nextHistory_.emplace(pid, now);
    }
    if (p->NextEntryOffset == 0) break;
    offset += p->NextEntryOffset;
    if (offset + sizeof(SpiProcess) > processBuffer_.size()) break;
  }
  history_.swap(nextHistory_);

  selectTop(candidates, [](const Candidate& c) { return c.cpu; }, sample.topCpu);
  selectTop(candidates, [](const Candidate& c) { return c.faults; }, sample.topHardFaults);
  selectTop(candidates, [](const Candidate& c) { return c.io; }, sample.topIo);
  selectTop(candidates, [](const Candidate& c) { return static_cast<double>(c.privateBytes); }, sample.topMemory);
}

void SystemSampler::collectCpu(Sample& sample) {
  SppiEntry entries[64];
  ULONG returned = 0;
  if (!NT_SUCCESS(NtQuerySystemInformation(SystemProcessorPerformanceInformation, entries, sizeof(entries), &returned))) {
    return;
  }
  std::vector<ProcessorTimes> current(returned / sizeof(SppiEntry));
  for (size_t i = 0; i < current.size(); ++i) {
    current[i] = {entries[i].IdleTime.QuadPart, entries[i].KernelTime.QuadPart, entries[i].UserTime.QuadPart,
                  entries[i].DpcTime.QuadPart, entries[i].InterruptTime.QuadPart};
  }
  const CpuBreakdown cpu = computeCpu(previousCpu_, current);
  sample.cpuPercent = cpu.busyPercent;
  sample.dpcPercent = cpu.dpcPercent;
  sample.isrPercent = cpu.interruptPercent;
  sample.maxCoreInterruptPercent = cpu.maxCoreInterruptPercent;
  previousCpu_ = std::move(current);
}

void SystemSampler::collectMemory(Sample& sample) {
  MEMORYSTATUSEX memory{sizeof(memory)};
  if (!GlobalMemoryStatusEx(&memory)) return;
  sample.memoryLoadPercent = memory.dwMemoryLoad;
  sample.availableMb = memory.ullAvailPhys / kBytesPerMb;
  sample.commitPercent = percentOf(static_cast<double>(memory.ullTotalPageFile - memory.ullAvailPageFile),
                                   static_cast<double>(memory.ullTotalPageFile));
}

void SystemSampler::openDisks() {
  ticksSinceDiskScan_ = 0;
  disks_.clear();
  for (uint32_t i = 0; i < kMaxPhysicalDrives; ++i) {
    const std::wstring path = L"\\\\.\\PhysicalDrive" + std::to_wstring(i);
    UniqueHandle handle(CreateFileW(path.c_str(), 0, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING, 0, nullptr));
    if (handle) disks_.push_back({std::move(handle), {}, false});
  }
}

void SystemSampler::collectDisks(Sample& sample) {
  for (Disk& disk : disks_) {
    DISK_PERFORMANCE now{};
    DWORD bytes = 0;
    if (!DeviceIoControl(disk.handle.get(), IOCTL_DISK_PERFORMANCE, nullptr, 0, &now, sizeof(now), &bytes, nullptr)) {
      continue;
    }
    sample.diskQueueDepth = std::max(sample.diskQueueDepth, static_cast<double>(now.QueueDepth));
    if (disk.hasPrevious) {
      const int64_t ios = (static_cast<int64_t>(now.ReadCount) + now.WriteCount) -
                          (static_cast<int64_t>(disk.previous.ReadCount) + disk.previous.WriteCount);
      const int64_t time = (now.ReadTime.QuadPart + now.WriteTime.QuadPart) -
                           (disk.previous.ReadTime.QuadPart + disk.previous.WriteTime.QuadPart);
      const double latency = ios > 0 && time >= 0 ? static_cast<double>(time) / static_cast<double>(ios) / k100nsPerMillisecond : 0;
      sample.diskLatencyMs = std::max(sample.diskLatencyMs, latency);
    }
    disk.previous = now;
    disk.hasPrevious = true;
  }
}

}  // namespace hs
