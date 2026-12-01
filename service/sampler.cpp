#include "sampler.h"

#include <winternl.h>

#include <algorithm>
#include <chrono>
#include <cstddef>
#include <exception>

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
// How long a tick waits for this second's process query before using the previous result.
constexpr auto kProcessWaitTime = std::chrono::milliseconds(250);
// Older process results are dropped rather than shown as current.
constexpr uint64_t kMaxProcessAgeMs = 3000;
// Process queries slower than this are logged, at most once per kSlowQueryLogIntervalMs.
constexpr uint64_t kSlowProcessQueryMs = 1000;
constexpr uint64_t kSlowQueryLogIntervalMs = 60'000;
constexpr uint64_t kSlowSystemSampleMs = 500;
constexpr uint64_t kSlowSampleLogIntervalMs = 60'000;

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

// Effective power mode API (powrprof.dll, Windows 10 1809+), loaded at run time so older Windows still starts.
// The mode argument is the EFFECTIVE_POWER_MODE enum value.
constexpr ULONG kEffectivePowerModeV2 = 2;
using PowerModeCallback = void(WINAPI*)(int mode, void* context);
using PowerModeRegister = HRESULT(WINAPI*)(ULONG version, PowerModeCallback callback, void* context, void** handle);
using PowerModeUnregister = HRESULT(WINAPI*)(void* handle);

struct Candidate {
  const SpiProcess* process;
  double cpu;
  double faults;
  double io;
  double ioSharePercent = -1;
  double ioRead;
  double ioWrite;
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
    ProcessStat stat{pid, processName(*c.process, pid), c.cpu, c.faults, c.io, c.privateBytes, c.process->CreateTime.QuadPart};
    stat.privateWorkingSetBytes = c.process->WorkingSetPrivateSize.QuadPart;
    stat.ioSharePercent = c.ioSharePercent;
    stat.ioReadBytesPerSec = c.ioRead;
    stat.ioWriteBytesPerSec = c.ioWrite;
    out.push_back(std::move(stat));
  }
}

}  // namespace

SystemSampler::SystemSampler() : processBuffer_(kInitialProcessBuffer) {
  QueryPerformanceFrequency(&qpcFrequency_);
  logicalProcessors_ = std::max<DWORD>(1, GetActiveProcessorCount(ALL_PROCESSOR_GROUPS));
  openDisks();
  readCoreTypes();
  watchPowerMode();
  processThread_ = std::thread([this] { processWorker(); });
}

SystemSampler::~SystemSampler() {
  if (powerModeRegistration_) {
    const auto unregister = reinterpret_cast<PowerModeUnregister>(
        GetProcAddress(powrprof_, "PowerUnregisterFromEffectivePowerModeNotifications"));
    if (unregister) unregister(powerModeRegistration_);
  }
  if (powrprof_) FreeLibrary(powrprof_);
  {
    std::lock_guard lock(processMutex_);
    stopping_ = true;
  }
  processChanged_.notify_all();
  processThread_.join();
}

void SystemSampler::readCoreTypes() {
  ULONG length = 0;
  GetSystemCpuSetInformation(nullptr, 0, &length, GetCurrentProcess(), 0);
  std::vector<std::byte> buffer(length);
  if (length == 0 || !GetSystemCpuSetInformation(reinterpret_cast<PSYSTEM_CPU_SET_INFORMATION>(buffer.data()), length,
                                                 &length, GetCurrentProcess(), 0)) {
    return;
  }
  std::vector<uint8_t> classes;
  for (ULONG offset = 0; offset + sizeof(SYSTEM_CPU_SET_INFORMATION) <= length;) {
    const auto* info = reinterpret_cast<const SYSTEM_CPU_SET_INFORMATION*>(buffer.data() + offset);
    if (info->Size == 0) break;
    // The per-core CPU query covers this process's processor group, which is group 0 on machines with up to 64 CPUs.
    if (info->Type == CpuSetInformation && info->CpuSet.Group == 0) {
      const size_t index = info->CpuSet.LogicalProcessorIndex;
      if (classes.size() <= index) classes.resize(index + 1);
      classes[index] = info->CpuSet.EfficiencyClass;
    }
    offset += info->Size;
  }
  efficiencyClass_ = std::move(classes);
}

void SystemSampler::watchPowerMode() {
  powrprof_ = LoadLibraryExW(L"powrprof.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
  if (!powrprof_) return;
  const auto subscribe = reinterpret_cast<PowerModeRegister>(
      GetProcAddress(powrprof_, "PowerRegisterForEffectivePowerModeNotifications"));
  if (!subscribe) return;  // Windows before 10 version 1809
  const auto onChange = [](int mode, void* context) {
    static_cast<std::atomic<int>*>(context)->store(mode, std::memory_order_relaxed);
  };
  if (FAILED(subscribe(kEffectivePowerModeV2, static_cast<PowerModeCallback>(onChange), &powerMode_,
                       &powerModeRegistration_))) {
    powerModeRegistration_ = nullptr;
    logger::error("power mode notifications unavailable");
  }
}

void SystemSampler::collect(Sample& sample) {
  const uint64_t started = GetTickCount64();
  collectCpu(sample);
  const uint64_t afterCpu = GetTickCount64();
  collectMemory(sample);
  const uint64_t afterMemory = GetTickCount64();
  const std::vector<std::pair<uint32_t, double>> gpu = counters_.collect(sample, kTopCount);
  const uint64_t afterCounters = GetTickCount64();
  collectProcesses(sample, gpu);
  const uint64_t afterProcesses = GetTickCount64();
  if (++ticksSinceDiskScan_ >= kDiskRescanTicks) openDisks();
  collectDisks(sample);
  const uint64_t finished = GetTickCount64();
  if (finished - started >= kSlowSystemSampleMs &&
      (lastSlowSampleLogMs_ == 0 || finished - lastSlowSampleLogMs_ >= kSlowSampleLogIntervalMs)) {
    lastSlowSampleLogMs_ = finished;
    logger::warn("slow system sample: CPU {} ms, memory {} ms, counters {} ms, processes {} ms, disks {} ms",
                 afterCpu - started, afterMemory - afterCpu, afterCounters - afterMemory, afterProcesses - afterCounters,
                 finished - afterProcesses);
  }
}

void SystemSampler::collectProcesses(Sample& sample, const std::vector<std::pair<uint32_t, double>>& gpu) {
  std::unique_lock lock(processMutex_);
  if (!processBusy_) {
    processBusy_ = true;
    processChanged_.notify_all();
  }
  processChanged_.wait_for(lock, kProcessWaitTime, [this] { return !processBusy_; });
  const ProcessSnapshot* latest = latestProcesses_ ? &*latestProcesses_ : nullptr;
  for (const auto& [pid, percent] : gpu) {
    ProcessStat stat;
    stat.pid = pid;
    stat.gpuPercent = percent;
    stat.name = pid == kSystemPid ? "System" : "pid " + std::to_string(pid);
    if (latest) {
      if (const auto identity = latest->identities.find(pid); identity != latest->identities.end()) {
        stat.name = identity->second.first;
        stat.createTime = identity->second.second;
      }
    }
    sample.topGpu.push_back(std::move(stat));
  }
  if (!latest || latestProcessesUsed_ || GetTickCount64() - latestProcessesAtMs_ > kMaxProcessAgeMs) return;
  latestProcessesUsed_ = true;
  sample.hardFaultsPerSec = latest->hardFaultsPerSec;
  sample.topCpu = latest->topCpu;
  sample.topHardFaults = latest->topHardFaults;
  sample.topIo = latest->topIo;
  sample.topMemory = latest->topMemory;
}

void SystemSampler::processWorker() {
  std::unique_lock lock(processMutex_);
  for (;;) {
    processChanged_.wait(lock, [this] { return processBusy_ || stopping_; });
    if (stopping_) return;
    lock.unlock();
    ProcessSnapshot snapshot;
    const uint64_t started = GetTickCount64();
    bool ok = false;
    try {
      ok = queryProcesses(snapshot);
    } catch (const std::exception& e) {
      logger::error("process sampling failed: {}", e.what());
    }
    const uint64_t finished = GetTickCount64();
    if (finished - started >= kSlowProcessQueryMs &&
        (lastSlowQueryLogMs_ == 0 || finished - lastSlowQueryLogMs_ >= kSlowQueryLogIntervalMs)) {
      logger::warn("slow process query: {} ms; process lists may lag", finished - started);
      lastSlowQueryLogMs_ = finished;
    }
    lock.lock();
    if (ok) {
      latestProcesses_ = std::move(snapshot);
      latestProcessesUsed_ = false;
      // Some process counters may have been read when the query began.
      latestProcessesAtMs_ = started;
    }
    processBusy_ = false;
    processChanged_.notify_all();
  }
}

bool SystemSampler::queryProcesses(ProcessSnapshot& out) {
  LARGE_INTEGER queryStarted;
  QueryPerformanceCounter(&queryStarted);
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
    return false;
  }
  warnedProcessQuery_ = false;
  const double elapsedSeconds =
      static_cast<double>(queryStarted.QuadPart - lastProcessQpc_.QuadPart) / static_cast<double>(qpcFrequency_.QuadPart);

  std::vector<Candidate> candidates;
  candidates.reserve(history_.size() + 16);
  out.identities.reserve(history_.size() + 16);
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
                                               p->OtherTransferCount.QuadPart),
                         static_cast<uint64_t>(p->ReadTransferCount.QuadPart),
                         static_cast<uint64_t>(p->WriteTransferCount.QuadPart)};
      const auto previous = history_.find(pid);
      if (previous != history_.end() && previous->second.createTime == now.createTime) {
        const ProcessHistory& was = previous->second;
        const double cpu = percentOf(static_cast<double>(now.cpuTime - std::min(now.cpuTime, was.cpuTime)), cpuCapacity);
        const double faults = ratePerSecond(now.hardFaults, was.hardFaults, elapsedSeconds);
        const double io = ratePerSecond(now.ioBytes, was.ioBytes, elapsedSeconds);
        const double ioRead = ratePerSecond(now.ioReadBytes, was.ioReadBytes, elapsedSeconds);
        const double ioWrite = ratePerSecond(now.ioWriteBytes, was.ioWriteBytes, elapsedSeconds);
        if (out.hardFaultsPerSec < 0) out.hardFaultsPerSec = 0;
        out.hardFaultsPerSec += faults;
        candidates.push_back({p, cpu, faults, io, -1, ioRead, ioWrite, p->PagefileUsage});
      }
      nextHistory_.emplace(pid, now);
      out.identities.emplace(pid, std::pair{processName(*p, pid), p->CreateTime.QuadPart});
    }
    if (p->NextEntryOffset == 0) break;
    offset += p->NextEntryOffset;
    if (offset + sizeof(SpiProcess) > processBuffer_.size()) break;
  }
  history_.swap(nextHistory_);
  lastProcessQpc_ = queryStarted;

  double totalIoRate = 0;
  for (const Candidate& candidate : candidates) totalIoRate += candidate.io;
  for (Candidate& candidate : candidates) candidate.ioSharePercent = percentOf(candidate.io, totalIoRate);

  selectTop(candidates, [](const Candidate& c) { return c.cpu; }, out.topCpu);
  selectTop(candidates, [](const Candidate& c) { return c.faults; }, out.topHardFaults);
  selectTop(candidates, [](const Candidate& c) { return c.io; }, out.topIo);
  selectTop(candidates, [](const Candidate& c) { return static_cast<double>(c.privateBytes); }, out.topMemory);
  return true;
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
  const CpuBreakdown cpu = computeCpu(previousCpu_, current, efficiencyClass_);
  sample.cpuPercent = cpu.busyPercent;
  sample.dpcPercent = cpu.dpcPercent;
  sample.isrPercent = cpu.interruptPercent;
  sample.maxCoreInterruptPercent = cpu.maxCoreInterruptPercent;
  sample.maxCoreCpuPercent = cpu.maxCoreBusyPercent;
  sample.performanceCoreBusyPercent = cpu.performanceCoreBusyPercent;
  sample.efficiencyCoreBusyPercent = cpu.efficiencyCoreBusyPercent;
  sample.powerMode = powerModeName(powerMode_.load(std::memory_order_relaxed));
  previousCpu_ = std::move(current);
}

void SystemSampler::collectMemory(Sample& sample) {
  MEMORYSTATUSEX memory{sizeof(memory)};
  if (!GlobalMemoryStatusEx(&memory)) return;
  sample.memoryLoadPercent = memory.dwMemoryLoad;
  sample.availableMb = memory.ullAvailPhys / kBytesPerMb;
  sample.totalMemoryMb = memory.ullTotalPhys / kBytesPerMb;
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
