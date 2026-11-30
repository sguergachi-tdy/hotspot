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
constexpr double kMaxStrength = 99;
// Strength of a reading exactly at its warning threshold, so readings in different units rank by how far past it they are.
constexpr double kStrengthAtWarn = 10;
constexpr double kBytesPerMb = 1024.0 * 1024.0;

// Fixed slot widths for numbers inside evidence text. The UI font is monospaced, so a space is one digit wide:
// padded numbers act as tabular figures and a sentence keeps its length and wrapping as values change.
constexpr int kPercentWidth = 3;   // 100
constexpr int kMsWidth = 4;        // 9999 ms
constexpr int kTenthMsWidth = 5;   // 999.9 ms
constexpr int kHundredthMsWidth = 6;  // 999.99 ms
constexpr int kCountWidth = 5;     // 99999 calls or faults/s
constexpr int kMbWidth = 6;        // 999999 MB
constexpr int kMbpsWidth = 6;      // 9999.9 MB/s
constexpr int kQueueWidth = 3;     // 999 requests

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

/// Right-aligns `value` in a slot of `width` characters with `decimals` places; wider values grow the slot rather than truncate.
std::string fixed(double value, int width, int decimals = 0) { return std::format("{:>{}.{}f}", value, width, decimals); }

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
        std::format("longest DPC/ISR {} ms, {} ms/s total ({} calls)", fixed(d.maxMs, kHundredthMsWidth, 2), fixed(total, kMsWidth),
                    fixed(d.count, kCountWidth)),
        std::max(overWarn(d.maxMs, limits::kDriverWarnMs), overWarn(total, limits::kDriverTotalWarnMs)));
  }
  const Health core = grade(s.maxCoreInterruptPercent, limits::kCoreInterruptWarnPercent, limits::kCoreInterruptBadPercent);
  add(out, core, Reach::AllThreads, "interrupts", s.topDrivers.empty() ? "kernel drivers" : s.topDrivers.front().name,
      std::format("one CPU core spends {}% in DPC/ISR", fixed(s.maxCoreInterruptPercent, kPercentWidth)),
      overWarn(s.maxCoreInterruptPercent, limits::kCoreInterruptWarnPercent));
}

void checkCpu(const Sample& s, std::vector<Candidate>& out) {
  const Health h = grade(s.cpuPercent, limits::kCpuWarnPercent, limits::kCpuBadPercent);
  const double top = s.topCpu.empty() ? 0 : s.topCpu.front().cpuPercent;
  addProcess(out, h, Reach::NormalThreads, "cpu", s.topCpu,
      std::format("CPU {}% total, top process {}", fixed(s.cpuPercent, kPercentWidth),
                  s.topCpu.empty() ? "not identified" : fixed(top, kPercentWidth) + "%"),
      overWarn(s.cpuPercent, limits::kCpuWarnPercent));
}

/// RAM and commit use are system-wide totals: the largest allocation is named as context, never blamed.
/// Hard faults delay threads only when memory is short, so they explain lag only alongside that pressure.
void checkMemory(const Sample& s, std::vector<Candidate>& out) {
  const std::string largest =
      topContext(s.topMemory, fixed(s.topMemory.empty() ? 0 : s.topMemory.front().privateBytes / kBytesPerMb, kMbWidth) + " MB");
  add(out, grade(s.memoryLoadPercent, limits::kMemoryWarnPercent, limits::kMemoryBadPercent), Reach::None, "memory",
      "System memory",
      std::format("RAM {}% used ({} MB free); largest commit {}", fixed(s.memoryLoadPercent, kPercentWidth),
                  fixed(static_cast<double>(s.availableMb), kMbWidth), largest),
      overWarn(s.memoryLoadPercent, limits::kMemoryWarnPercent));
  add(out, grade(s.commitPercent, limits::kCommitWarnPercent, limits::kCommitBadPercent), Reach::None, "memory",
      "System memory", std::format("commit charge at {}% of limit; largest commit {}", fixed(s.commitPercent, kPercentWidth), largest),
      overWarn(s.commitPercent, limits::kCommitWarnPercent));
  if (s.hardFaultsPerSec >= 0) {
    const bool pressure = s.memoryLoadPercent >= limits::kMemoryWarnPercent || s.commitPercent >= limits::kCommitWarnPercent;
    const double topFaults = s.topHardFaults.empty() ? 0 : s.topHardFaults.front().hardFaultsPerSec;
    addProcess(out, grade(s.hardFaultsPerSec, limits::kHardFaultsWarnPerSec, limits::kHardFaultsBadPerSec),
        pressure ? Reach::AllThreads : Reach::None, "memory", s.topHardFaults,
        std::format("hard page faults {}/s (top process {}/s)", fixed(s.hardFaultsPerSec, kCountWidth), fixed(topFaults, kCountWidth)),
        overWarn(s.hardFaultsPerSec, limits::kHardFaultsWarnPerSec));
  }
}

/// Disk latency is per drive while process I/O counts every device (network included), so the busiest process is context only.
void checkDisk(const Sample& s, std::vector<Candidate>& out) {
  const Health h = std::max(grade(s.diskLatencyMs, limits::kDiskLatencyWarnMs, limits::kDiskLatencyBadMs),
                            grade(s.diskQueueDepth, limits::kDiskQueueWarn, limits::kDiskQueueBad));
  const double topMbps = s.topIo.empty() ? 0 : s.topIo.front().ioBytesPerSec / kBytesPerMb;
  add(out, h, Reach::None, "disk", "Storage",
      std::format("disk latency {} ms, queue {}; top process I/O {}", fixed(s.diskLatencyMs, kMsWidth),
                  fixed(s.diskQueueDepth, kQueueWidth), topContext(s.topIo, fixed(topMbps, kMbpsWidth, 1) + " MB/s (all devices)")),
      std::max(overWarn(s.diskLatencyMs, limits::kDiskLatencyWarnMs), overWarn(s.diskQueueDepth, limits::kDiskQueueWarn)));
}

/// True when a thread woke late enough to be felt, so GPU load or a slow clock can be offered as the reason.
bool lagging(const Sample& s) {
  return s.rtLatenessMs >= limits::kRtLateWarnMs || s.normalLatenessMs >= limits::kNormalLateWarnMs;
}

/// The headline load and the blamed process both come from the busiest engine, so the share matches the load it explains.
void checkGpu(const Sample& s, std::vector<Candidate>& out) {
  if (!lagging(s) || s.gpuPercent < limits::kGpuWarnPercent) return;
  const double top = s.topGpu.empty() ? 0 : s.topGpu.front().gpuPercent;
  addProcess(out, Health::Warn, Reach::None, "gpu", s.topGpu,
      std::format("GPU {}% busy ({} engine), top process {}", fixed(s.gpuPercent, kPercentWidth),
                  s.gpuEngine.empty() ? "unknown" : s.gpuEngine,
                  s.topGpu.empty() ? "not identified" : fixed(top, kPercentWidth) + "%"),
      overWarn(s.gpuPercent, limits::kGpuWarnPercent));
}

void checkClock(const Sample& s, std::vector<Candidate>& out) {
  if (lagging(s) && s.cpuPerformanceLimitPercent >= 0 &&
      s.cpuPerformanceLimitPercent < limits::kCpuUnrestrictedPercent) {
    add(out, Health::Warn, Reach::AllThreads, "cpu-limit", "CPU performance limit",
        std::format("Windows guarantees {}% of nominal CPU performance (policy or hardware limit; thermal cause unconfirmed)",
                    fixed(s.cpuPerformanceLimitPercent, kPercentWidth)),
        overWarn(limits::kCpuUnrestrictedPercent, s.cpuPerformanceLimitPercent));
    return;
  }
  if (!lagging(s) || s.cpuPerformancePercent < 0 || s.cpuPerformancePercent >= limits::kCpuClockWarnPercent) return;
  add(out, Health::Warn, Reach::AllThreads, "power", "CPU clock",
      std::format("CPU at {}% of base speed (power saving or thermal throttling)", fixed(s.cpuPerformancePercent, kPercentWidth)),
      overWarn(limits::kCpuClockWarnPercent, s.cpuPerformancePercent));
}

/// Distinguishes local core saturation, queued runnable threads, and paging pressure without blaming an unrelated process.
void checkContention(const Sample& s, std::vector<Candidate>& out) {
  if (!lagging(s)) return;
  if (s.maxCoreCpuPercent >= limits::kCoreBusyWarnPercent && s.cpuPercent < limits::kCpuWarnPercent) {
    add(out, Health::Warn, Reach::NormalThreads, "cpu-core", "Busy logical CPU",
        std::format("busiest logical CPU {}% busy while total CPU is {}% (process not identified)",
                    fixed(s.maxCoreCpuPercent, kPercentWidth), fixed(s.cpuPercent, kPercentWidth)),
        overWarn(s.maxCoreCpuPercent, limits::kCoreBusyWarnPercent));
  }
  if (s.logicalProcessors > 0 &&
      s.processorQueueLength > s.logicalProcessors * limits::kQueuePerCpuWarn) {
    add(out, Health::Warn, Reach::NormalThreads, "cpu-queue", "CPU scheduler",
        std::format("{} ready threads waiting across {} logical CPUs (instantaneous queue)",
                    fixed(s.processorQueueLength, kCountWidth), s.logicalProcessors),
        overWarn(s.processorQueueLength / s.logicalProcessors, limits::kQueuePerCpuWarn));
  }
  if ((s.memoryLoadPercent >= limits::kMemoryWarnPercent || s.commitPercent >= limits::kCommitWarnPercent) &&
      std::max(s.pagesInputPerSec, s.pagesOutputPerSec) >= limits::kPagingTrafficWarnPerSec) {
    const auto pages = [](double value) { return value < 0 ? std::string("not measured") : fixed(value, kCountWidth) + "/s"; };
    add(out, Health::Warn, Reach::AllThreads, "paging", "Memory paging",
        std::format("pages read {}, written {} during memory pressure (reads include mapped files)",
                    pages(s.pagesInputPerSec), pages(s.pagesOutputPerSec)),
        overWarn(std::max(s.pagesInputPerSec, s.pagesOutputPerSec), limits::kPagingTrafficWarnPerSec));
  }
}

void checkLatency(const Sample& s, std::vector<Candidate>& out) {
  add(out, grade(s.rtLatenessMs, limits::kRtLateWarnMs, limits::kRtLateStallMs), Reach::None, "latency", "system",
      std::format("high-priority thread woke {} ms late (drivers / power state)", fixed(s.rtLatenessMs, kTenthMsWidth, 1)), 0);
  add(out, grade(s.normalLatenessMs, limits::kNormalLateWarnMs, limits::kNormalLateStallMs), Reach::None, "latency", "system",
      std::format("normal thread woke {} ms late (CPU contention)", fixed(s.normalLatenessMs, kMsWidth)), 0);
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
  checkLatency(sample, candidates);

  Assessment a;
  const bool rtStall = sample.rtLatenessMs >= limits::kRtLateStallMs;
  const bool normalStall = sample.normalLatenessMs >= limits::kNormalLateStallMs;
  a.stall = rtStall || normalStall;
  const bool explained = std::any_of(candidates.begin(), candidates.end(),
                                     [&](const Candidate& c) { return reaches(c.reach, rtStall, normalStall); });
  if (a.stall && !explained) {
    add(candidates, Health::Bad, Reach::None, "stall", "unknown",
        "system stalled with no confirmed cause (untraced driver, firmware, or power state)", 0);
  }

  // Findings that can delay the late thread lead; load that cannot is listed after an unexplained stall, as context.
  std::stable_sort(candidates.begin(), candidates.end(), [&](const Candidate& x, const Candidate& y) {
    const Evidence ex = evidenceOf(x, sample), ey = evidenceOf(y, sample);
    return ex != ey ? ex > ey : x.finding.score > y.finding.score;
  });
  if (candidates.size() > limits::kMaxFindings) candidates.resize(limits::kMaxFindings);

  for (Candidate& c : candidates) {
    a.health = std::max(a.health, c.finding.severity);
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
