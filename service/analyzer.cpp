#include "analyzer.h"

#include <algorithm>
#include <format>

namespace hs {

const char* healthName(Health health) {
  switch (health) {
    case Health::Good: return "good";
    case Health::Warn: return "warn";
    case Health::Bad: return "bad";
  }
  return "good";
}

namespace {

constexpr double kSeverityWeight = 100;
constexpr double kMaxMagnitude = 99;
// Ranks an unexplained stall above the bare latency symptom (magnitude 0) so it becomes the headline.
constexpr double kUnexplainedStallMagnitude = 1;
// A power-saving mode ranks with a moderately slow clock: a likely reason, below strong measured pressure.
constexpr double kPowerModeMagnitude = 25;
constexpr double kResourceClueMagnitude = 20;
constexpr double kBytesPerMb = 1024.0 * 1024.0;
constexpr double kMbPerGb = 1024;

/// Returns Bad/Warn/Good by comparing `value` with two ascending thresholds.
Health grade(double value, double warn, double bad) {
  if (value >= bad) return Health::Bad;
  if (value >= warn) return Health::Warn;
  return Health::Good;
}

void add(std::vector<Finding>& out, Health severity, std::string category, std::string culprit, std::string detail,
         double magnitude) {
  if (severity == Health::Good) return;
  out.push_back({std::move(category), std::move(culprit), std::move(detail), severity,
                 static_cast<int>(severity) * kSeverityWeight + std::clamp(magnitude, 0.0, kMaxMagnitude)});
}

std::string topName(const std::vector<ProcessStat>& list, const char* fallback) {
  return list.empty() ? fallback : list.front().name;
}

/// Adds a finding that blames the top process of list by name and by instance (PID plus creation time), or "system" when none was ranked.
void addProcess(std::vector<Finding>& out, Health severity, std::string category, const std::vector<ProcessStat>& list,
                std::string detail, double magnitude) {
  const size_t before = out.size();
  add(out, severity, std::move(category), topName(list, "system"), std::move(detail), magnitude);
  if (out.size() == before || list.empty()) return;
  out.back().pid = list.front().pid;
  out.back().createTime = list.front().createTime;
}

void checkDrivers(const Sample& s, std::vector<Finding>& out) {
  for (const DriverStat& d : s.topDrivers) {
    const double total = d.dpcMs + d.isrMs;
    const Health h = std::max(grade(d.maxMs, limits::kDriverWarnMs, limits::kDriverBadMs),
                              grade(total, limits::kDriverTotalWarnMs, limits::kDriverTotalBadMs));
    add(out, h, "driver", d.name,
        std::format("Longest DPC/ISR: {:.2f} ms. Total: {:.0f} ms/s ({} calls).", d.maxMs, total, d.count), d.maxMs * 10);
  }
  const Health core = grade(s.maxCoreInterruptPercent, limits::kCoreInterruptWarnPercent, limits::kCoreInterruptBadPercent);
  add(out, core, "interrupts", s.topDrivers.empty() ? "kernel drivers" : s.topDrivers.front().name,
      std::format("One CPU core spends {:.0f}% in DPC/ISR.", s.maxCoreInterruptPercent), s.maxCoreInterruptPercent);
}

void checkCpu(const Sample& s, std::vector<Finding>& out) {
  const Health h = grade(s.cpuPercent, limits::kCpuWarnPercent, limits::kCpuBadPercent);
  const double top = s.topCpu.empty() ? 0 : s.topCpu.front().cpuPercent;
  addProcess(out, h, "cpu", s.topCpu,
      std::format("CPU is {:.0f}% busy. {}", s.cpuPercent,
                  s.topCpu.empty() ? "Top process not identified." : std::format("This process uses {:.0f}%.", top)), top);
}

void checkMemory(const Sample& s, std::vector<Finding>& out) {
  const double hogMb = s.topMemory.empty() ? 0 : s.topMemory.front().privateBytes / kBytesPerMb;
  addProcess(out, grade(s.memoryLoadPercent, limits::kMemoryWarnPercent, limits::kMemoryBadPercent), "memory", s.topMemory,
      std::format("RAM is {}% full ({} MB free).{}", s.memoryLoadPercent, s.availableMb,
                  s.topMemory.empty() ? "" : std::format(" Process private memory: {:.0f} MB.", hogMb)),
      s.memoryLoadPercent);
  addProcess(out, grade(s.commitPercent, limits::kCommitWarnPercent, limits::kCommitBadPercent), "memory", s.topMemory,
      std::format("Commit charge is {:.0f}% of its limit.", s.commitPercent), s.commitPercent);
  if (s.hardFaultsPerSec >= 0) {
    const double topFaults = s.topHardFaults.empty() ? 0 : s.topHardFaults.front().hardFaultsPerSec;
    addProcess(out, grade(s.hardFaultsPerSec, limits::kHardFaultsWarnPerSec, limits::kHardFaultsBadPerSec), "memory", s.topHardFaults,
        std::format("Hard page faults: {:.0f}/s. {}", s.hardFaultsPerSec,
                    s.topHardFaults.empty() ? "Top process not identified." : std::format("This process: {:.0f}/s.", topFaults)),
        s.hardFaultsPerSec / 100);
  }
}

void checkDisk(const Sample& s, std::vector<Finding>& out) {
  const Health h = std::max(grade(s.diskLatencyMs, limits::kDiskLatencyWarnMs, limits::kDiskLatencyBadMs),
                            grade(s.diskQueueDepth, limits::kDiskQueueWarn, limits::kDiskQueueBad));
  const double topMbps = s.topIo.empty() ? 0 : s.topIo.front().ioBytesPerSec / kBytesPerMb;
  addProcess(out, h, "disk", s.topIo,
      std::format("Disk latency: {:.0f} ms. Queue: {:.0f}. {}", s.diskLatencyMs, s.diskQueueDepth,
                  s.topIo.empty() ? "Top I/O process not identified." : std::format("This process: {:.1f} MB/s.", topMbps)),
      s.diskLatencyMs / 2);
}

/// True when a thread woke late enough to be felt, so GPU load or a slow clock can be offered as the reason.
bool lagging(const Sample& s) {
  return s.rtLatenessMs >= limits::kRtLateWarnMs || s.normalLatenessMs >= limits::kNormalLateWarnMs;
}

/// Paging is more meaningful when RAM or Windows' memory commitments are near their limit.
bool memoryPressured(const Sample& s) {
  return s.memoryLoadPercent >= limits::kMemoryWarnPercent || s.commitPercent >= limits::kCommitWarnPercent;
}

void checkGpu(const Sample& s, std::vector<Finding>& out) {
  if (!lagging(s) || s.gpuPercent < limits::kGpuWarnPercent) return;
  const double top = s.topGpu.empty() ? 0 : s.topGpu.front().gpuPercent;
  addProcess(out, Health::Warn, "gpu", s.topGpu,
      std::format("GPU is {:.0f}% busy ({} engine). {}", s.gpuPercent,
                  s.gpuEngine.empty() ? "unknown" : s.gpuEngine,
                  s.topGpu.empty() ? "Top process not identified." : std::format("This process uses {:.0f}%.", top)), s.gpuPercent);
}

void checkClock(const Sample& s, std::vector<Finding>& out) {
  if (lagging(s) && s.cpuPerformanceLimitPercent >= 0 &&
      s.cpuPerformanceLimitPercent < limits::kCpuUnrestrictedPercent) {
    add(out, Health::Warn, "cpu-limit", "CPU performance limit",
        std::format("Windows guarantees {:.0f}% of normal CPU performance. Heat is not confirmed.", s.cpuPerformanceLimitPercent),
        limits::kCpuUnrestrictedPercent - s.cpuPerformanceLimitPercent);
    return;
  }
  if (!lagging(s) || s.cpuPerformancePercent < 0 || s.cpuPerformancePercent >= limits::kCpuClockWarnPercent) return;
  add(out, Health::Warn, "power", "CPU clock",
      std::format("CPU at {:.0f}% of base speed. Power saving or heat may be a factor.", s.cpuPerformancePercent),
      limits::kCpuClockWarnPercent - s.cpuPerformancePercent);
}

/// Distinguishes local core saturation, queued runnable threads, and paging pressure without blaming an unrelated process.
void checkContention(const Sample& s, std::vector<Finding>& out) {
  if (!lagging(s)) return;
  if (s.maxCoreCpuPercent >= limits::kCoreBusyWarnPercent && s.cpuPercent < limits::kCpuWarnPercent) {
    add(out, Health::Warn, "cpu-core", "Busy logical CPU",
        std::format("Busiest logical CPU: {:.0f}%. Total CPU: {:.0f}%. Process not identified.",
                    s.maxCoreCpuPercent, s.cpuPercent), s.maxCoreCpuPercent);
  }
  if (s.logicalProcessors > 0 &&
      s.processorQueueLength > s.logicalProcessors * limits::kQueuePerCpuWarn) {
    add(out, Health::Warn, "cpu-queue", "CPU scheduler",
        std::format("{:.0f} ready threads were waiting across {} logical CPUs at the time of this sample.",
                    s.processorQueueLength, s.logicalProcessors),
        s.processorQueueLength / s.logicalProcessors);
  }
  if (memoryPressured(s) &&
      std::max(s.pagesInputPerSec, s.pagesOutputPerSec) >= limits::kPagingTrafficWarnPerSec) {
    const auto pages = [](double value) { return value < 0 ? std::string("not measured") : std::format("{:.0f}/s", value); };
    add(out, Health::Warn, "paging", "Memory paging",
        std::format("Pages read: {}. Written: {}. Reads include mapped files.",
                    pages(s.pagesInputPerSec), pages(s.pagesOutputPerSec)),
        std::max(s.pagesInputPerSec, s.pagesOutputPerSec) / limits::kPagingTrafficWarnPerSec);
  }
}

/// Power-saving mode and work held on efficiency cores are clues, not proof, so both need measured wake delay.
void checkPower(const Sample& s, std::vector<Finding>& out) {
  if (!lagging(s)) return;
  const char* mode = s.powerMode == "battery-saver" ? "Energy saver" : s.powerMode == "best-efficiency" ? "Best power efficiency" : nullptr;
  if (mode) {
    add(out, Health::Warn, "power-mode", "Power mode",
        std::format("Windows is using {}. This can slow the CPU to save power.", mode), kPowerModeMagnitude);
  }
  if (s.efficiencyCoreBusyPercent >= limits::kEfficiencyCoresBusyWarnPercent && s.performanceCoreBusyPercent >= 0 &&
      s.performanceCoreBusyPercent < limits::kPerformanceCoresIdlePercent) {
    add(out, Health::Warn, "core-type", "Efficiency cores",
        std::format("Efficiency cores: {:.0f}% busy. Performance cores: {:.0f}% busy.",
                    s.efficiencyCoreBusyPercent, s.performanceCoreBusyPercent),
        s.efficiencyCoreBusyPercent - s.performanceCoreBusyPercent);
  }
}

/// Adds low-ranked explanations only when the matching pressure and measured lag agree.
void checkResourceClues(const Sample& s, std::vector<Finding>& out) {
  if (!lagging(s)) return;
  if (s.gpuMemoryUsedMb >= 0 && s.gpuMemoryCapacityMb > 0 &&
      100 * s.gpuMemoryUsedMb / s.gpuMemoryCapacityMb >= limits::kGpuMemoryWarnPercent &&
      s.gpuMemoryEngineBusy >= limits::kGpuMemoryEngineActivePercent) {
    add(out, Health::Warn, "gpu-memory", "Graphics memory",
        std::format("{:.0f} of {:.0f} MB used. An engine on that GPU is {:.0f}% busy.",
                    s.gpuMemoryUsedMb, s.gpuMemoryCapacityMb, s.gpuMemoryEngineBusy), kResourceClueMagnitude);
  }
  if (s.normalLatenessMs >= limits::kNormalLateWarnMs && s.logicalProcessors > 0 &&
      s.processorQueueLength > s.logicalProcessors * limits::kQueuePerCpuWarn &&
      s.contextSwitchesPerSec >= s.logicalProcessors * limits::kContextSwitchesPerCpuWarn) {
    add(out, Health::Warn, "thread-switches", "CPU thread switching",
        std::format("{:.0f} switches/s across {} logical CPUs. {:.0f} threads ready but waiting.",
                    s.contextSwitchesPerSec, s.logicalProcessors, s.processorQueueLength), kResourceClueMagnitude);
  }
  if (s.totalMemoryMb == 0) return;
  if (s.memoryLoadPercent >= limits::kMemoryWarnPercent &&
      s.nonpagedPoolMb >= std::max(limits::kNonpagedPoolWarnMb, s.totalMemoryMb * limits::kNonpagedPoolWarnShare)) {
    add(out, Health::Warn, "kernel-ram", "Windows and drivers",
        std::format("{:.0f} MB cannot be moved out of RAM. RAM is {}% full.",
                    s.nonpagedPoolMb, s.memoryLoadPercent), kResourceClueMagnitude);
  }
  if (s.diskWriteLatencyMs >= limits::kDiskLatencyWarnMs &&
      s.modifiedPagesMb >= std::max(limits::kModifiedPagesWarnMb, s.totalMemoryMb * limits::kModifiedPagesWarnShare)) {
    add(out, Health::Warn, "pending-writes", "Slow disk writes",
        std::format("{:.0f} MB waiting to be written. Disk writes average {:.0f} ms.",
                    s.modifiedPagesMb, s.diskWriteLatencyMs), kResourceClueMagnitude);
  }
}

void checkLatency(const Sample& s, std::vector<Finding>& out) {
  // Zero magnitude so measured causes of equal severity rank above the symptom.
  add(out, grade(s.rtLatenessMs, limits::kRtLateWarnMs, limits::kRtLateStallMs), "latency", "system",
      std::format("Critical test thread woke {:.1f} ms late. Drivers or power saving may be involved.", s.rtLatenessMs), 0);
  add(out, grade(s.normalLatenessMs, limits::kNormalLateWarnMs, limits::kNormalLateStallMs), "latency", "system",
      std::format("App test thread woke {:.0f} ms late. It may have been waiting for CPU time.", s.normalLatenessMs), 0);
}

/// Low space is supporting evidence, not proof the paging counters came from the Windows volume.
void appendDiskSpaceClue(const Sample& s, std::vector<Finding>& out) {
  if (!lagging(s) || !memoryPressured(s) || s.windowsDrive.empty() ||
      !(s.windowsDriveFreeMb >= 0 && s.windowsDriveFreeMb <= limits::kWindowsDriveLowSpaceMb) ||
      !(s.windowsDriveFreePercent >= 0 && s.windowsDriveFreePercent <= limits::kWindowsDriveLowSpacePercent) ||
      s.windowsDriveLatencyMs < limits::kDiskLatencyWarnMs ||
      std::min(s.pagesInputPerSec, s.pagesOutputPerSec) < limits::kPagingTrafficWarnPerSec) return;
  add(out, Health::Warn, "disk-space", "Windows drive",
      std::format("{} has {:.1f} GB free ({:.1f}%). Disk requests average {:.0f} ms.",
                  s.windowsDrive, s.windowsDriveFreeMb / kMbPerGb, s.windowsDriveFreePercent, s.windowsDriveLatencyMs), 0);
}

}  // namespace

Assessment assess(const Sample& sample) {
  Assessment a;
  checkDrivers(sample, a.findings);
  checkCpu(sample, a.findings);
  checkMemory(sample, a.findings);
  checkDisk(sample, a.findings);
  checkGpu(sample, a.findings);
  checkClock(sample, a.findings);
  checkContention(sample, a.findings);
  checkPower(sample, a.findings);
  checkResourceClues(sample, a.findings);
  checkLatency(sample, a.findings);

  a.stall = sample.rtLatenessMs >= limits::kRtLateStallMs || sample.normalLatenessMs >= limits::kNormalLateStallMs;
  const bool explained = std::any_of(a.findings.begin(), a.findings.end(),
                                     [](const Finding& f) { return f.category != "latency"; });
  if (a.stall && !explained) {
    add(a.findings, Health::Bad, "stall", "unknown",
        "The system stalled. Hotspot did not measure what caused it.", kUnexplainedStallMagnitude);
  }

  std::stable_sort(a.findings.begin(), a.findings.end(),
                   [](const Finding& x, const Finding& y) { return x.score > y.score; });
  if (a.findings.size() > limits::kMaxFindings) a.findings.resize(limits::kMaxFindings);
  // Keep the clue visible without displacing a stronger measured finding or making it the headline.
  appendDiskSpaceClue(sample, a.findings);

  for (const Finding& f : a.findings) a.health = std::max(a.health, f.severity);
  if (a.stall) a.health = Health::Bad;
  a.summary = a.findings.empty() ? "OK" : a.findings.front().culprit + ": " + a.findings.front().detail;
  return a;
}

double severityScore(const Assessment& assessment) {
  double score = assessment.stall ? kSeverityWeight * 10 : 0;
  for (const Finding& f : assessment.findings) score += f.score;
  return score;
}

std::optional<Incident> EpisodeTracker::onTick(int64_t nowMs, const Sample& sample, const Assessment& assessment) {
  const bool troubled = assessment.stall || assessment.health == Health::Bad;
  std::optional<Incident> finished;

  if (current_ && (nowMs - current_->startMs) >= limits::kIncidentMaxMs) {
    finished = std::move(current_);
    current_.reset();
  }

  if (troubled) {
    quietTicks_ = 0;
    if (!current_) {
      current_ = Incident{};
      current_->startMs = nowMs;
      worstScore_ = -1;
    }
    Incident& inc = *current_;
    inc.endMs = nowMs;
    inc.stall = inc.stall || assessment.stall;
    inc.worst = std::max(inc.worst, assessment.health);
    inc.peakRtLatenessMs = std::max(inc.peakRtLatenessMs, sample.rtLatenessMs);
    inc.peakNormalLatenessMs = std::max(inc.peakNormalLatenessMs, sample.normalLatenessMs);
    const double score = severityScore(assessment);
    if (score > worstScore_) {
      worstScore_ = score;
      inc.findings = assessment.findings;
      inc.summary = assessment.summary;
    }
  } else if (current_ && ++quietTicks_ >= limits::kIncidentQuietSeconds) {
    finished = std::move(current_);
    current_.reset();
  }
  return finished;
}

}  // namespace hs
