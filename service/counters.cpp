#include "counters.h"

#include <pdhmsg.h>

#include <algorithm>
#include <cmath>
#include <map>

#include "util.h"

namespace hs {

namespace {

constexpr std::wstring_view kPidPrefix = L"pid_";
constexpr std::wstring_view kTypeMarker = L"_engtype_";
constexpr double kMaxPercent = 100;
constexpr wchar_t kGpuPath[] = L"\\GPU Engine(*)\\Utilization Percentage";
// Above 100 when the CPU runs faster than its base clock (turbo); well below it when power saving or throttled.
constexpr wchar_t kCpuPerformancePath[] = L"\\Processor Information(_Total)\\% Processor Performance";

bool validValue(const PDH_FMT_COUNTERVALUE& value) {
  return value.CStatus == PDH_CSTATUS_VALID_DATA || value.CStatus == PDH_CSTATUS_NEW_DATA;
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

GpuSummary summarizeGpu(const std::vector<GpuEngineUse>& uses, size_t top) {
  std::map<std::wstring_view, std::pair<double, std::wstring_view>> engines;  // engine -> total, type
  std::map<std::pair<uint32_t, std::wstring_view>, double> perProcessEngine;
  for (const GpuEngineUse& use : uses) {
    if (use.percent <= 0) continue;
    auto& engine = engines[use.engine];
    engine.first += use.percent;
    engine.second = use.type;
    perProcessEngine[{use.pid, use.engine}] += use.percent;
  }
  GpuSummary summary;
  for (const auto& [name, engine] : engines) {
    if (engine.first > summary.busiestPercent) {
      summary.busiestPercent = engine.first;
      summary.busiestType = toUtf8(engine.second);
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
  if (PDH_STATUS status = PdhOpenQueryW(nullptr, 0, &query_); status != ERROR_SUCCESS) {
    logger::warn("performance counters unavailable (PdhOpenQuery 0x{:08X}); optional responsiveness counters not measured", static_cast<uint32_t>(status));
    query_ = nullptr;
    return;
  }
  addCounter(kGpuPath, gpu_);
  addCounter(kCpuPerformancePath, cpuPerformance_);
  addCounter(L"\\Processor Information(_Total)\\% Performance Limit", cpuLimit_);
  addCounter(L"\\Processor Information(_Total)\\Performance Limit Flags", cpuLimitFlags_);
  addCounter(L"\\System\\Processor Queue Length", processorQueue_);
  addCounter(L"\\Memory\\Pages Input/sec", pagesInput_);
  addCounter(L"\\Memory\\Pages Output/sec", pagesOutput_);
}

void PerfCounters::addCounter(const wchar_t* path, PDH_HCOUNTER& counter) {
  if (PDH_STATUS status = PdhAddEnglishCounterW(query_, path, 0, &counter); status != ERROR_SUCCESS) {
    logger::warn("performance counter {} unavailable (0x{:08X}); not measured", toUtf8(path), static_cast<uint32_t>(status));
    counter = nullptr;
  }
}

void PerfCounters::readCounter(PDH_HCOUNTER counter, double& result) {
  if (!counter) return;
  PDH_FMT_COUNTERVALUE value{};
  if (PdhGetFormattedCounterValue(counter, PDH_FMT_DOUBLE | PDH_FMT_NOCAP100, nullptr, &value) == ERROR_SUCCESS &&
      validValue(value) && std::isfinite(value.doubleValue) && value.doubleValue >= 0) {
    result = value.doubleValue;
  }
}

PerfCounters::~PerfCounters() {
  if (query_) PdhCloseQuery(query_);
}

std::vector<std::pair<uint32_t, double>> PerfCounters::collect(Sample& sample, size_t top) {
  sample.logicalProcessors = GetActiveProcessorCount(ALL_PROCESSOR_GROUPS);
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
  if (!gpu_) return {};

  // Rates need two collections, so the first call (and any call after a counter reset) reports nothing.
  DWORD size = static_cast<DWORD>(buffer_.size());
  DWORD count = 0;
  auto* items = reinterpret_cast<PDH_FMT_COUNTERVALUE_ITEM_W*>(buffer_.data());
  PDH_STATUS status = PdhGetFormattedCounterArrayW(gpu_, PDH_FMT_DOUBLE, &size, &count, buffer_.empty() ? nullptr : items);
  if (status == static_cast<PDH_STATUS>(PDH_MORE_DATA)) {
    buffer_.resize(size);
    items = reinterpret_cast<PDH_FMT_COUNTERVALUE_ITEM_W*>(buffer_.data());
    status = PdhGetFormattedCounterArrayW(gpu_, PDH_FMT_DOUBLE, &size, &count, items);
  }
  if (status != ERROR_SUCCESS) return {};
  uses_.resize(count);
  size_t used = 0;
  for (DWORD i = 0; i < count; ++i) {
    if (validValue(items[i].FmtValue) && items[i].szName &&
        parseGpuInstance(items[i].szName, items[i].FmtValue.doubleValue, uses_[used])) {
      ++used;
    }
  }
  uses_.resize(used);
  GpuSummary gpu = summarizeGpu(uses_, top);
  sample.gpuPercent = gpu.busiestPercent;
  sample.gpuEngine = std::move(gpu.busiestType);
  return std::move(gpu.topProcesses);
}

}  // namespace hs
