#include "counters.h"

#include <dxgi.h>
#include <pdhmsg.h>
#include <wrl/client.h>

#include <algorithm>
#include <cmath>
#include <format>
#include <map>

#include "util.h"

namespace hs {

namespace {

constexpr std::wstring_view kPidPrefix = L"pid_";
constexpr std::wstring_view kTypeMarker = L"_engtype_";
constexpr double kMaxPercent = 100;
constexpr double kMbPerByte = 1.0 / (1024 * 1024);
constexpr double kMsPerSecond = 1000;
constexpr wchar_t kGpuPath[] = L"\\GPU Engine(*)\\Utilization Percentage";
// Above 100 when the CPU runs faster than its base clock (turbo); well below it when power saving or throttled.
constexpr wchar_t kCpuPerformancePath[] = L"\\Processor Information(_Total)\\% Processor Performance";

bool validValue(const PDH_FMT_COUNTERVALUE& value) {
  return (value.CStatus == PDH_CSTATUS_VALID_DATA || value.CStatus == PDH_CSTATUS_NEW_DATA) &&
         std::isfinite(value.doubleValue) && value.doubleValue >= 0;
}

/// PDH and DXGI can spell the hexadecimal LUID with different letter case.
bool sameAdapter(std::wstring_view first, std::wstring_view second) {
  return first.size() == second.size() &&
         CompareStringOrdinal(first.data(), static_cast<int>(first.size()), second.data(), static_cast<int>(second.size()), TRUE) == CSTR_EQUAL;
}

bool engineOnAdapter(std::wstring_view engine, std::wstring_view adapter) {
  return !adapter.empty() && sameAdapter(engine.substr(0, engine.rfind(L"_eng_")), adapter);
}

}  // namespace

bool parseGpuInstance(std::wstring_view instance, double percent, GpuEngineUse& out) {
  if (!instance.starts_with(kPidPrefix)) return false;
  instance.remove_prefix(kPidPrefix.size());
  uint64_t pid = 0;
  size_t digits = 0;
  for (; digits < instance.size() && instance[digits] >= L'0' && instance[digits] <= L'9'; ++digits) {
    pid = pid * 10 + static_cast<uint64_t>(instance[digits] - L'0');
    if (pid > UINT32_MAX) return false;
  }
  if (digits == 0 || digits >= instance.size() || instance[digits] != L'_') return false;
  instance.remove_prefix(digits + 1);
  const size_t marker = instance.find(kTypeMarker);
  if (marker == 0 || marker == std::wstring_view::npos || marker + kTypeMarker.size() >= instance.size()) return false;
  out.pid = static_cast<uint32_t>(pid);
  out.engine.assign(instance.substr(0, marker));
  out.type.assign(instance.substr(marker + kTypeMarker.size()));
  out.percent = percent;
  return true;
}

GpuSummary summarizeGpu(const std::vector<GpuEngineUse>& uses, size_t top, std::wstring_view memoryAdapter) {
  std::map<std::wstring_view, std::pair<double, std::wstring_view>> engines;  // engine -> total, type
  std::map<std::pair<uint32_t, std::wstring_view>, double> perProcessEngine;
  GpuSummary summary;
  for (const GpuEngineUse& use : uses) {
    if (use.percent <= 0) {
      if (summary.memoryAdapterBusy < 0 && engineOnAdapter(use.engine, memoryAdapter)) summary.memoryAdapterBusy = 0;
      continue;
    }
    auto& engine = engines[use.engine];
    engine.first += use.percent;
    engine.second = use.type;
    perProcessEngine[{use.pid, use.engine}] += use.percent;
  }
  for (const auto& [name, engine] : engines) {
    if (engine.first > summary.busiestPercent) {
      summary.busiestPercent = engine.first;
      summary.busiestType = toUtf8(engine.second);
    }
    if (engineOnAdapter(name, memoryAdapter)) {
      summary.memoryAdapterBusy = std::min(std::max(summary.memoryAdapterBusy, engine.first), kMaxPercent);
    }
  }
  summary.busiestPercent = std::min(summary.busiestPercent, kMaxPercent);
  std::map<uint32_t, double> perProcess;
  for (const auto& [key, percent] : perProcessEngine) {
    double& busiest = perProcess[key.first];
    busiest = std::min(std::max(busiest, percent), kMaxPercent);
  }
  summary.topProcesses.assign(perProcess.begin(), perProcess.end());
  const size_t n = std::min(top, summary.topProcesses.size());
  std::partial_sort(summary.topProcesses.begin(), summary.topProcesses.begin() + static_cast<ptrdiff_t>(n),
                    summary.topProcesses.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
  summary.topProcesses.resize(n);
  return summary;
}

PerfCounters::PerfCounters() {
  wchar_t directory[MAX_PATH]{};
  const UINT length = GetSystemWindowsDirectoryW(directory, MAX_PATH);
  if (length >= 3 && length < MAX_PATH && directory[1] == L':' && directory[2] == L'\\') {
    windowsDriveRoot_.assign(directory, 3);
  } else {
    logger::warn("Windows drive not identified; free space and volume latency not measured");
  }
  if (PDH_STATUS status = PdhOpenQueryW(nullptr, 0, &query_); status != ERROR_SUCCESS) {
    logger::warn("performance counters unavailable (PdhOpenQuery 0x{:08X}); optional responsiveness counters not measured", static_cast<uint32_t>(status));
    query_ = nullptr;
    return;
  }
  addCounter(kGpuPath, gpu_);
  addCounter(L"\\GPU Adapter Memory(*)\\Dedicated Usage", gpuMemory_);
  if (gpuMemory_) readGpuCapacities();
  addCounter(kCpuPerformancePath, cpuPerformance_);
  addCounter(L"\\Processor Information(_Total)\\% Performance Limit", cpuLimit_);
  addCounter(L"\\Processor Information(_Total)\\Performance Limit Flags", cpuLimitFlags_);
  addCounter(L"\\System\\Processor Queue Length", processorQueue_);
  addCounter(L"\\Memory\\Pages Input/sec", pagesInput_);
  addCounter(L"\\Memory\\Pages Output/sec", pagesOutput_);
  addCounter(L"\\System\\Context Switches/sec", contextSwitches_);
  addCounter(L"\\Memory\\Pool Nonpaged Bytes", nonpagedPool_);
  addCounter(L"\\Memory\\Modified Page List Bytes", modifiedPages_);
  addCounter(L"\\PhysicalDisk(_Total)\\Avg. Disk sec/Write", diskWriteLatency_);
  if (!windowsDriveRoot_.empty()) {
    const auto path = std::format(L"\\LogicalDisk({})\\Avg. Disk sec/Transfer", windowsDriveRoot_.substr(0, 2));
    addCounter(path.c_str(), windowsDriveLatency_);
  }
}

void PerfCounters::readGpuCapacities() {
  Microsoft::WRL::ComPtr<IDXGIFactory1> factory;
  if (const HRESULT status = CreateDXGIFactory1(IID_PPV_ARGS(factory.GetAddressOf())); FAILED(status)) {
    logger::warn("GPU memory capacities unavailable (CreateDXGIFactory1 0x{:08X}); not measured", static_cast<uint32_t>(status));
    return;
  }
  for (UINT i = 0; ; ++i) {
    Microsoft::WRL::ComPtr<IDXGIAdapter1> adapter;
    const HRESULT status = factory->EnumAdapters1(i, adapter.GetAddressOf());
    if (status == DXGI_ERROR_NOT_FOUND) break;
    if (FAILED(status)) {
      logger::warn("GPU memory adapter enumeration stopped (0x{:08X})", static_cast<uint32_t>(status));
      break;
    }
    DXGI_ADAPTER_DESC1 description{};
    if (const HRESULT descStatus = adapter->GetDesc1(&description); FAILED(descStatus)) {
      logger::warn("GPU memory capacity unavailable for adapter {} (0x{:08X})", i, static_cast<uint32_t>(descStatus));
      continue;
    }
    if ((description.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) || description.DedicatedVideoMemory == 0) continue;
    // Both PDH providers use this LUID and physical-adapter prefix. Never pair one GPU's use with another's capacity.
    const LUID id = description.AdapterLuid;
    gpuMemoryCapacities_.emplace_back(std::format(L"luid_0x{:08x}_0x{:08x}_phys_0", static_cast<uint32_t>(id.HighPart), id.LowPart),
                                     description.DedicatedVideoMemory * kMbPerByte);
  }
}

void PerfCounters::addCounter(const wchar_t* path, PDH_HCOUNTER& counter) {
  if (PDH_STATUS status = PdhAddEnglishCounterW(query_, path, 0, &counter); status != ERROR_SUCCESS) {
    logger::warn("performance counter {} unavailable (0x{:08X}); not measured", toUtf8(path), static_cast<uint32_t>(status));
    counter = nullptr;
  }
}

void PerfCounters::readCounter(PDH_HCOUNTER counter, double& result, double scale) {
  if (!counter) return;
  PDH_FMT_COUNTERVALUE value{};
  if (PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, nullptr, &value) == ERROR_SUCCESS &&
      validValue(value)) {
    result = value.doubleValue * scale;
  }
}

void PerfCounters::readWindowsDriveSpace(Sample& sample) {
  if (windowsDriveRoot_.empty()) return;
  sample.windowsDrive = toUtf8(std::wstring_view(windowsDriveRoot_).substr(0, 2));
  ULARGE_INTEGER available{}, capacity{};
  if (!GetDiskFreeSpaceExW(windowsDriveRoot_.c_str(), &available, &capacity, nullptr)) {
    if (!warnedDriveSpace_) logger::warn("Windows drive free space unavailable (error {}); not measured", GetLastError());
    warnedDriveSpace_ = true;
    return;
  }
  if (capacity.QuadPart == 0) {
    if (!warnedDriveSpace_) logger::warn("Windows drive reports zero capacity; free space not measured");
    warnedDriveSpace_ = true;
    return;
  }
  warnedDriveSpace_ = false;
  sample.windowsDriveFreeMb = available.QuadPart * kMbPerByte;
  sample.windowsDriveFreePercent = kMaxPercent * static_cast<double>(available.QuadPart) / static_cast<double>(capacity.QuadPart);
}

std::optional<std::span<const PDH_FMT_COUNTERVALUE_ITEM_W>> PerfCounters::readArray(PDH_HCOUNTER counter) {
  if (!counter) return std::nullopt;
  DWORD size = static_cast<DWORD>(buffer_.size());
  DWORD count = 0;
  auto* items = reinterpret_cast<PDH_FMT_COUNTERVALUE_ITEM_W*>(buffer_.data());
  constexpr DWORD flags = PDH_FMT_DOUBLE | PDH_FMT_NOCAP100;
  PDH_STATUS status = PdhGetFormattedCounterArrayW(counter, flags, &size, &count, buffer_.empty() ? nullptr : items);
  if (status == static_cast<PDH_STATUS>(PDH_MORE_DATA)) {
    buffer_.resize(size);
    items = reinterpret_cast<PDH_FMT_COUNTERVALUE_ITEM_W*>(buffer_.data());
    status = PdhGetFormattedCounterArrayW(counter, flags, &size, &count, items);
  }
  if (status != ERROR_SUCCESS) return std::nullopt;
  return std::span<const PDH_FMT_COUNTERVALUE_ITEM_W>(items, count);
}

std::wstring_view PerfCounters::readGpuMemory(Sample& sample) {
  if (gpuMemoryCapacities_.empty()) return {};
  const auto items = readArray(gpuMemory_);
  if (!items) return {};
  double peakFill = -1;
  std::wstring_view selected;
  for (const auto& item : *items) {
    if (!item.szName || !validValue(item.FmtValue)) continue;
    const auto capacity = std::find_if(gpuMemoryCapacities_.begin(), gpuMemoryCapacities_.end(),
                                       [&](const auto& entry) { return sameAdapter(entry.first, item.szName); });
    if (capacity == gpuMemoryCapacities_.end()) continue;
    const double usedMb = item.FmtValue.doubleValue * kMbPerByte;
    const double fill = usedMb / capacity->second;
    if (fill <= peakFill) continue;
    peakFill = fill;
    selected = capacity->first;
    sample.gpuMemoryUsedMb = usedMb;
    sample.gpuMemoryCapacityMb = capacity->second;
  }
  return selected;
}

PerfCounters::~PerfCounters() {
  if (query_) PdhCloseQuery(query_);
}

std::vector<std::pair<uint32_t, double>> PerfCounters::collect(Sample& sample, size_t top) {
  sample.logicalProcessors = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
  readWindowsDriveSpace(sample);
  if (!query_) return {};
  if (PDH_STATUS status = PdhCollectQueryData(query_); status != ERROR_SUCCESS) {
    if (!warnedCollect_) logger::warn("PdhCollectQueryData failed: 0x{:08X}", static_cast<uint32_t>(status));
    warnedCollect_ = true;
    return {};
  }
  warnedCollect_ = false;

  readCounter(cpuPerformance_, sample.cpuPerformancePercent);
  readCounter(cpuLimit_, sample.cpuPerformanceLimitPercent);
  readCounter(cpuLimitFlags_, sample.cpuLimitFlags);
  readCounter(processorQueue_, sample.processorQueueLength);
  readCounter(pagesInput_, sample.pagesInputPerSec);
  readCounter(pagesOutput_, sample.pagesOutputPerSec);
  readCounter(contextSwitches_, sample.contextSwitchesPerSec);
  readCounter(nonpagedPool_, sample.nonpagedPoolMb, kMbPerByte);
  readCounter(modifiedPages_, sample.modifiedPagesMb, kMbPerByte);
  readCounter(diskWriteLatency_, sample.diskWriteLatencyMs, kMsPerSecond);
  readCounter(windowsDriveLatency_, sample.windowsDriveLatencyMs, kMsPerSecond);

  // Rates need two collections, so the first call (and any call after a counter reset) reports nothing.
  const std::wstring_view memoryAdapter = readGpuMemory(sample);
  const auto items = readArray(gpu_);
  if (!items) return {};
  uses_.resize(items->size());
  size_t used = 0;
  for (const auto& item : *items) {
    if (validValue(item.FmtValue) && item.szName &&
        parseGpuInstance(item.szName, item.FmtValue.doubleValue, uses_[used])) {
      ++used;
    }
  }
  uses_.resize(used);
  if (!items->empty() && uses_.empty()) return {};
  GpuSummary gpu = summarizeGpu(uses_, top, memoryAdapter);
  sample.gpuPercent = gpu.busiestPercent;
  sample.gpuEngine = std::move(gpu.busiestType);
  sample.gpuMemoryEngineBusy = gpu.memoryAdapterBusy;
  return std::move(gpu.topProcesses);
}

}  // namespace hs
