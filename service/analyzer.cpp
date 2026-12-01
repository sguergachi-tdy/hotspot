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
constexpr double kPowerModeMagnitude = 25;
constexpr double kResourceClueMagnitude = 20;
constexpr double kBytesPerMb = 1024.0 * 1024.0;
constexpr double kMbPerGb = 1024;
constexpr double kMaxStrength = 99;
// Strength of a reading exactly at its warning threshold, so readings in different units rank by how far past it they are.
constexpr double kStrengthAtWarn = 10;

/// Which wake canaries a mechanism can delay. Windows always runs the highest-priority ready thread, so ordinary
/// CPU contention delays the NORMAL canary but not the TIME_CRITICAL one; DPC/ISR time, paging under memory
/// pressure and a limited clock delay both. Load that never stops a thread from waking (RAM or commit use, disk
/// latency, GPU engines) reaches neither.
enum class Reach { None, NormalThreads, AllThreads };

/// How directly a finding accounts for the measured lag; ranks findings before severity does.
enum class Evidence { Symptom, Unconfirmed, UnexplainedStall, ExplainsLag };

struct Candidate {
  Finding finding;
  Reach reach = Reach::None;
};

/// Returns Bad/Warn/Good by comparing `value` with two ascending thresholds.
Health grade(double value, double warn, double bad) {
  if (value >= bad) return Health::Bad;
  if (value >= warn) return Health::Warn;
  return Health::Good;
}

/// Strength of `value` relative to its warning threshold `warn`: kStrengthAtWarn at the threshold, double at twice it.
double overWarn(double value, double warn) { return warn > 0 ? kStrengthAtWarn * value / warn : 0; }

void add(std::vector<Candidate>& out, Health severity, Reach reach, std::string category, std::string culprit,
         std::string detail, double strength) {
  if (severity == Health::Good) return;
  out.push_back({{std::move(category), std::move(culprit), std::move(detail), severity,
                  static_cast<int>(severity) * kSeverityWeight + std::clamp(strength, 0.0, kMaxStrength)},
                 reach});
}

std::string topName(const std::vector<ProcessStat>& list, const char* fallback) {
  return list.empty() ? fallback : list.front().name;
}

/// Names the top process of `list` with its formatted `amount` as context, without blaming it.
std::string topContext(const std::vector<ProcessStat>& list, const std::string& amount) {
  return list.empty() ? "not identified" : list.front().name + " " + amount;
}

/// Adds a finding that blames the top process of list by name and by instance (PID plus creation time), or "system" when none was ranked.
void addProcess(std::vector<Candidate>& out, Health severity, Reach reach, std::string category,
                const std::vector<ProcessStat>& list, std::string detail, double strength) {
  const size_t before = out.size();
  add(out, severity, reach, std::move(category), topName(list, "system"), std::move(detail), strength);
  if (out.size() == before || list.empty()) return;
  out.back().finding.pid = list.front().pid;
  out.back().finding.createTime = list.front().createTime;
}

void checkDrivers(const Sample& s, std::vector<Candidate>& out) {
  for (const DriverStat& d : s.topDrivers) {
    const double total = d.dpcMs + d.isrMs;
    const Health h = std::max(grade(d.maxMs, limits::kDriverWarnMs, limits::kDriverBadMs),
                              grade(total, limits::kDriverTotalWarnMs, limits::kDriverTotalBadMs));
    add(out, h, Reach::AllThreads, "driver", d.name,
        std::format("Longest DPC/ISR: {:.2f} ms. Total: {:.0f} ms/s ({} calls).", d.maxMs, total, d.count),
        std::max(overWarn(d.maxMs, limits::kDriverWarnMs), overWarn(total, limits::kDriverTotalWarnMs)));
  }
  const Health core = grade(s.maxCoreInterruptPercent, limits::kCoreInterruptWarnPercent, limits::kCoreInterruptBadPercent);
  add(out, core, Reach::AllThreads, "interrupts", s.topDrivers.empty() ? "kernel drivers" : s.topDrivers.front().name,
      std::format("One CPU core spends {:.0f}% in DPC/ISR.", s.maxCoreInterruptPercent),
      overWarn(s.maxCoreInterruptPercent, limits::kCoreInterruptWarnPercent));
}

void checkCpu(const Sample& s, std::vector<Candidate>& out) {
  const Health h = grade(s.cpuPercent, limits::kCpuWarnPercent, limits::kCpuBadPercent);
  const double top = s.topCpu.empty() ? 0 : s.topCpu.front().cpuPercent;
  addProcess(out, h, Reach::NormalThreads, "cpu", s.topCpu,
      std::format("CPU is {:.0f}% busy. {}", s.cpuPercent,
                  s.topCpu.empty() ? "Top process not identified." : std::format("This process uses {:.0f}%.", top)),
      overWarn(s.cpuPercent, limits::kCpuWarnPercent));
}

/// RAM and commit use are system-wide totals: the largest allocation is context, never a confirmed cause.
void checkMemory(const Sample& s, std::vector<Candidate>& out) {
  const double hogMb = s.topMemory.empty() ? 0 : s.topMemory.front().privateBytes / kBytesPerMb;
  const std::string largest = topContext(s.topMemory, std::format("{:.0f} MB", hogMb));
  add(out, grade(s.memoryLoadPercent, limits::kMemoryWarnPercent, limits::kMemoryBadPercent), Reach::None, "memory",
      "System memory",
      std::format("RAM is {}% full ({} MB free). Largest commit: {}.", s.memoryLoadPercent, s.availableMb, largest),
      overWarn(s.memoryLoadPercent, limits::kMemoryWarnPercent));
  add(out, grade(s.commitPercent, limits::kCommitWarnPercent, limits::kCommitBadPercent), Reach::None, "memory",
      "System memory", std::format("Commit charge is {:.0f}% of its limit. Largest commit: {}.", s.commitPercent, largest),
      overWarn(s.commitPercent, limits::kCommitWarnPercent));
  if (s.hardFaultsPerSec >= 0) {
    const bool pressure = s.memoryLoadPercent >= limits::kMemoryWarnPercent || s.commitPercent >= limits::kCommitWarnPercent;
    const double topFaults = s.topHardFaults.empty() ? 0 : s.topHardFaults.front().hardFaultsPerSec;
    addProcess(out, grade(s.hardFaultsPerSec, limits::kHardFaultsWarnPerSec, limits::kHardFaultsBadPerSec),
        pressure ? Reach::AllThreads : Reach::None, "memory", s.topHardFaults,
        std::format("Hard page faults: {:.0f}/s. {}", s.hardFaultsPerSec,
                    s.topHardFaults.empty() ? "Top process not identified." : std::format("This process: {:.0f}/s.", topFaults)),
        overWarn(s.hardFaultsPerSec, limits::kHardFaultsWarnPerSec));
  }
}

/// Disk latency is per drive while process I/O counts every device (network included), so the busiest process is context only.
void checkDisk(const Sample& s, std::vector<Candidate>& out) {
  const Health h = std::max(grade(s.diskLatencyMs, limits::kDiskLatencyWarnMs, limits::kDiskLatencyBadMs),
                            grade(s.diskQueueDepth, limits::kDiskQueueWarn, limits::kDiskQueueBad));
  const std::string processIo = s.topIo.empty() ? "not identified" :
      std::format("read {:.1f} MB/s, write {:.1f} MB/s (all devices)", s.topIo.front().ioReadBytesPerSec / kBytesPerMb,
                  s.topIo.front().ioWriteBytesPerSec / kBytesPerMb);
  const size_t before = out.size();
  addProcess(out, h, Reach::None, "disk", s.topIo,
      std::format("Disk latency: {:.0f} ms. Queue: {:.0f}. Top process I/O: {}.", s.diskLatencyMs, s.diskQueueDepth, processIo),
      std::max(overWarn(s.diskLatencyMs, limits::kDiskLatencyWarnMs), overWarn(s.diskQueueDepth, limits::kDiskQueueWarn)));
  if (out.size() > before && !s.topIo.empty()) out.back().finding.processIoSharePercent = s.topIo.front().ioSharePercent;
}

/// True when a thread woke late enough to report supporting resource and clock readings.
bool lagging(const Sample& s) {
  return s.rtLatenessMs >= limits::kRtLateWarnMs || s.normalLatenessMs >= limits::kNormalLateWarnMs;
}

/// Paging is more meaningful when RAM or Windows' memory commitments are near their limit.
bool memoryPressured(const Sample& s) {
  return s.memoryLoadPercent >= limits::kMemoryWarnPercent || s.commitPercent >= limits::kCommitWarnPercent;
}

void checkGpu(const Sample& s, std::vector<Candidate>& out) {
  if (!lagging(s) || s.gpuPercent < limits::kGpuWarnPercent) return;
  const double top = s.topGpu.empty() ? 0 : s.topGpu.front().gpuPercent;
  addProcess(out, Health::Warn, Reach::None, "gpu", s.topGpu,
      std::format("GPU is {:.0f}% busy ({} engine). {}", s.gpuPercent,
                  s.gpuEngine.empty() ? "unknown" : s.gpuEngine,
                  s.topGpu.empty() ? "Top process not identified." : std::format("This process uses {:.0f}%.", top)),
      overWarn(s.gpuPercent, limits::kGpuWarnPercent));
}

void checkClock(const Sample& s, std::vector<Candidate>& out) {
  if (lagging(s) && s.cpuPerformanceLimitPercent >= 0 &&
      s.cpuPerformanceLimitPercent < limits::kCpuUnrestrictedPercent) {
    add(out, Health::Warn, Reach::AllThreads, "cpu-limit", "CPU performance limit",
        std::format("Windows guarantees {:.0f}% of normal CPU performance. Heat is not confirmed.", s.cpuPerformanceLimitPercent),
        overWarn(limits::kCpuUnrestrictedPercent, s.cpuPerformanceLimitPercent));
    return;
  }
  if (!lagging(s) || s.cpuPerformancePercent < 0 || s.cpuPerformancePercent >= limits::kCpuClockWarnPercent) return;
  add(out, Health::Warn, Reach::AllThreads, "power", "CPU clock",
      std::format("CPU at {:.0f}% of base speed. Power saving or heat may be a factor.", s.cpuPerformancePercent),
      overWarn(limits::kCpuClockWarnPercent, s.cpuPerformancePercent));
}

/// Distinguishes local core saturation, queued runnable threads, and paging pressure without blaming an unrelated process.
void checkContention(const Sample& s, std::vector<Candidate>& out) {
  if (!lagging(s)) return;
  if (s.maxCoreCpuPercent >= limits::kCoreBusyWarnPercent && s.cpuPercent < limits::kCpuWarnPercent) {
    add(out, Health::Warn, Reach::NormalThreads, "cpu-core", "Busy logical CPU",
        std::format("Busiest logical CPU: {:.0f}%. Total CPU: {:.0f}%. Process not identified.",
                    s.maxCoreCpuPercent, s.cpuPercent), overWarn(s.maxCoreCpuPercent, limits::kCoreBusyWarnPercent));
  }
  if (s.logicalProcessors > 0 &&
      s.processorQueueLength > s.logicalProcessors * limits::kQueuePerCpuWarn) {
    add(out, Health::Warn, Reach::NormalThreads, "cpu-queue", "CPU scheduler",
        std::format("{:.0f} ready threads were waiting across {} logical CPUs at the time of this sample.",
                    s.processorQueueLength, s.logicalProcessors),
        overWarn(s.processorQueueLength / s.logicalProcessors, limits::kQueuePerCpuWarn));
  }
  if (memoryPressured(s) &&
      std::max(s.pagesInputPerSec, s.pagesOutputPerSec) >= limits::kPagingTrafficWarnPerSec) {
    const auto pages = [](double value) { return value < 0 ? std::string("not measured") : std::format("{:.0f}/s", value); };
    add(out, Health::Warn, Reach::AllThreads, "paging", "Memory paging",
        std::format("Pages read: {}. Written: {}. Reads include mapped files.",
                    pages(s.pagesInputPerSec), pages(s.pagesOutputPerSec)),
        overWarn(std::max(s.pagesInputPerSec, s.pagesOutputPerSec), limits::kPagingTrafficWarnPerSec));
  }
}

/// Power-saving mode and work held on efficiency cores are clues, not proof, so both need measured wake delay.
void checkPower(const Sample& s, std::vector<Candidate>& out) {
  if (!lagging(s)) return;
  const char* mode = s.powerMode == "battery-saver" ? "Energy saver" : s.powerMode == "best-efficiency" ? "Best power efficiency" : nullptr;
  if (mode) {
    add(out, Health::Warn, Reach::None, "power-mode", "Power mode",
        std::format("Windows is using {}. This can slow the CPU to save power.", mode), kPowerModeMagnitude);
  }
  if (s.efficiencyCoreBusyPercent >= limits::kEfficiencyCoresBusyWarnPercent && s.performanceCoreBusyPercent >= 0 &&
      s.performanceCoreBusyPercent < limits::kPerformanceCoresIdlePercent) {
    add(out, Health::Warn, Reach::NormalThreads, "core-type", "Efficiency cores",
        std::format("Efficiency cores: {:.0f}% busy. Performance cores: {:.0f}% busy.",
                    s.efficiencyCoreBusyPercent, s.performanceCoreBusyPercent),
        overWarn(s.efficiencyCoreBusyPercent, limits::kEfficiencyCoresBusyWarnPercent));
  }
}

/// Adds supporting clues only when the matching pressure and measured lag agree.
void checkResourceClues(const Sample& s, std::vector<Candidate>& out) {
  if (!lagging(s)) return;
  if (s.gpuMemoryUsedMb >= 0 && s.gpuMemoryCapacityMb > 0 &&
      100 * s.gpuMemoryUsedMb / s.gpuMemoryCapacityMb >= limits::kGpuMemoryWarnPercent &&
      s.gpuMemoryEngineBusy >= limits::kGpuMemoryEngineActivePercent) {
    add(out, Health::Warn, Reach::None, "gpu-memory", "Graphics memory",
        std::format("{:.0f} of {:.0f} MB used. An engine on that GPU is {:.0f}% busy.",
                    s.gpuMemoryUsedMb, s.gpuMemoryCapacityMb, s.gpuMemoryEngineBusy), kResourceClueMagnitude);
  }
  if (s.normalLatenessMs >= limits::kNormalLateWarnMs && s.logicalProcessors > 0 &&
      s.processorQueueLength > s.logicalProcessors * limits::kQueuePerCpuWarn &&
      s.contextSwitchesPerSec >= s.logicalProcessors * limits::kContextSwitchesPerCpuWarn) {
    add(out, Health::Warn, Reach::NormalThreads, "thread-switches", "CPU thread switching",
        std::format("{:.0f} switches/s across {} logical CPUs. {:.0f} threads ready but waiting.",
                    s.contextSwitchesPerSec, s.logicalProcessors, s.processorQueueLength), kResourceClueMagnitude);
  }
  if (s.totalMemoryMb == 0) return;
  if (s.memoryLoadPercent >= limits::kMemoryWarnPercent &&
      s.nonpagedPoolMb >= std::max(limits::kNonpagedPoolWarnMb, s.totalMemoryMb * limits::kNonpagedPoolWarnShare)) {
    add(out, Health::Warn, Reach::None, "kernel-ram", "Windows and drivers",
        std::format("{:.0f} MB cannot be moved out of RAM. RAM is {}% full.",
                    s.nonpagedPoolMb, s.memoryLoadPercent), kResourceClueMagnitude);
  }
  if (s.diskWriteLatencyMs >= limits::kDiskLatencyWarnMs &&
      s.modifiedPagesMb >= std::max(limits::kModifiedPagesWarnMb, s.totalMemoryMb * limits::kModifiedPagesWarnShare)) {
    add(out, Health::Warn, Reach::None, "pending-writes", "Slow disk writes",
        std::format("{:.0f} MB waiting to be written. Disk writes average {:.0f} ms.",
                    s.modifiedPagesMb, s.diskWriteLatencyMs), kResourceClueMagnitude);
  }
}

void checkLatency(const Sample& s, std::vector<Candidate>& out) {
  add(out, grade(s.rtLatenessMs, limits::kRtLateWarnMs, limits::kRtLateStallMs), Reach::None, "latency", "system",
      std::format("Critical test thread woke {:.1f} ms late. Drivers or power saving may be involved.", s.rtLatenessMs), 0);
  add(out, grade(s.normalLatenessMs, limits::kNormalLateWarnMs, limits::kNormalLateStallMs), Reach::None, "latency", "system",
      std::format("App test thread woke {:.0f} ms late. It may have been waiting for CPU time.", s.normalLatenessMs), 0);
}

/// Low space is supporting evidence, not proof the paging counters came from the Windows volume.
void appendDiskSpaceClue(const Sample& s, std::vector<Candidate>& out) {
  if (!lagging(s) || !memoryPressured(s) || s.windowsDrive.empty() ||
      !(s.windowsDriveFreeMb >= 0 && s.windowsDriveFreeMb <= limits::kWindowsDriveLowSpaceMb) ||
      !(s.windowsDriveFreePercent >= 0 && s.windowsDriveFreePercent <= limits::kWindowsDriveLowSpacePercent) ||
      s.windowsDriveLatencyMs < limits::kDiskLatencyWarnMs ||
      std::min(s.pagesInputPerSec, s.pagesOutputPerSec) < limits::kPagingTrafficWarnPerSec) return;
  add(out, Health::Warn, Reach::None, "disk-space", "Windows drive",
      std::format("{} has {:.1f} GB free ({:.1f}%). Disk requests average {:.0f} ms.",
                  s.windowsDrive, s.windowsDriveFreeMb / kMbPerGb, s.windowsDriveFreePercent, s.windowsDriveLatencyMs), 0);
}

/// True when a mechanism with `reach` can delay a late canary: `rtLate` for the TIME_CRITICAL one, `normalLate` for the NORMAL one.
bool reaches(Reach reach, bool rtLate, bool normalLate) {
  return (reach == Reach::AllThreads && (rtLate || normalLate)) || (reach == Reach::NormalThreads && normalLate);
}

Evidence evidenceOf(const Candidate& c, const Sample& s) {
  if (c.finding.category == "latency") return Evidence::Symptom;
  if (c.finding.category == "stall") return Evidence::UnexplainedStall;
  return reaches(c.reach, s.rtLatenessMs >= limits::kRtLateWarnMs, s.normalLatenessMs >= limits::kNormalLateWarnMs)
             ? Evidence::ExplainsLag : Evidence::Unconfirmed;
}

}  // namespace

Assessment assess(const Sample& sample) {
  std::vector<Candidate> candidates;
  checkDrivers(sample, candidates);
  checkCpu(sample, candidates);
  checkMemory(sample, candidates);
  checkDisk(sample, candidates);
  checkGpu(sample, candidates);
  checkClock(sample, candidates);
  checkContention(sample, candidates);
  checkPower(sample, candidates);
  checkResourceClues(sample, candidates);
  checkLatency(sample, candidates);

  Assessment a;
  const bool rtStall = sample.rtLatenessMs >= limits::kRtLateStallMs;
  const bool normalStall = sample.normalLatenessMs >= limits::kNormalLateStallMs;
  a.stall = rtStall || normalStall;
  const bool explained = std::any_of(candidates.begin(), candidates.end(),
                                     [&](const Candidate& c) { return reaches(c.reach, rtStall, normalStall); });
  if (a.stall && !explained) {
    add(candidates, Health::Bad, Reach::None, "stall", "unknown",
        "The system stalled. Hotspot has not confirmed what caused it.", 0);
  }

  for (const Candidate& c : candidates) a.health = std::max(a.health, c.finding.severity);
  // Findings that can delay the late thread lead; load that cannot is listed after an unexplained stall, as context.
  std::stable_sort(candidates.begin(), candidates.end(), [&](const Candidate& x, const Candidate& y) {
    const Evidence ex = evidenceOf(x, sample), ey = evidenceOf(y, sample);
    return ex != ey ? ex > ey : x.finding.score > y.finding.score;
  });
  if (candidates.size() > limits::kMaxFindings) candidates.resize(limits::kMaxFindings);
  // Keep the clue visible without displacing a stronger measured finding or making it the headline.
  appendDiskSpaceClue(sample, candidates);

  for (Candidate& c : candidates) {
    a.findings.push_back(std::move(c.finding));
  }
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
