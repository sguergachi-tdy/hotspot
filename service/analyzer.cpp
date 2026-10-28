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
constexpr double kBytesPerMb = 1024.0 * 1024.0;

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

void checkDrivers(const Sample& s, std::vector<Finding>& out) {
  for (const DriverStat& d : s.topDrivers) {
    const double total = d.dpcMs + d.isrMs;
    const Health h = std::max(grade(d.maxMs, limits::kDriverWarnMs, limits::kDriverBadMs),
                              grade(total, limits::kDriverTotalWarnMs, limits::kDriverTotalBadMs));
    add(out, h, "driver", d.name,
        std::format("longest DPC/ISR {:.2f} ms, {:.0f} ms/s total ({} calls)", d.maxMs, total, d.count), d.maxMs * 10);
  }
  const Health core = grade(s.maxCoreInterruptPercent, limits::kCoreInterruptWarnPercent, limits::kCoreInterruptBadPercent);
  add(out, core, "interrupts", s.topDrivers.empty() ? "kernel drivers" : s.topDrivers.front().name,
      std::format("one CPU core spends {:.0f}% in DPC/ISR", s.maxCoreInterruptPercent), s.maxCoreInterruptPercent);
}

void checkCpu(const Sample& s, std::vector<Finding>& out) {
  const Health h = grade(s.cpuPercent, limits::kCpuWarnPercent, limits::kCpuBadPercent);
  const double top = s.topCpu.empty() ? 0 : s.topCpu.front().cpuPercent;
  add(out, h, "cpu", topName(s.topCpu, "system"), std::format("CPU {:.0f}% total, top process {:.0f}%", s.cpuPercent, top),
      top);
}

void checkMemory(const Sample& s, std::vector<Finding>& out) {
  const std::string hog = topName(s.topMemory, "system");
  const double hogMb = s.topMemory.empty() ? 0 : s.topMemory.front().privateBytes / kBytesPerMb;
  add(out, grade(s.memoryLoadPercent, limits::kMemoryWarnPercent, limits::kMemoryBadPercent), "memory", hog,
      std::format("RAM {}% used ({} MB free); largest user {:.0f} MB", s.memoryLoadPercent, s.availableMb, hogMb),
      s.memoryLoadPercent);
  add(out, grade(s.commitPercent, limits::kCommitWarnPercent, limits::kCommitBadPercent), "memory", hog,
      std::format("commit charge at {:.0f}% of limit", s.commitPercent), s.commitPercent);
  const double topFaults = s.topHardFaults.empty() ? 0 : s.topHardFaults.front().hardFaultsPerSec;
  add(out, grade(s.hardFaultsPerSec, limits::kHardFaultsWarnPerSec, limits::kHardFaultsBadPerSec), "memory",
      topName(s.topHardFaults, "system"),
      std::format("{:.0f} hard page faults/s (top process {:.0f}/s)", s.hardFaultsPerSec, topFaults),
      s.hardFaultsPerSec / 100);
}

void checkDisk(const Sample& s, std::vector<Finding>& out) {
  const Health h = std::max(grade(s.diskLatencyMs, limits::kDiskLatencyWarnMs, limits::kDiskLatencyBadMs),
                            grade(s.diskQueueDepth, limits::kDiskQueueWarn, limits::kDiskQueueBad));
  const double topMbps = s.topIo.empty() ? 0 : s.topIo.front().ioBytesPerSec / kBytesPerMb;
  add(out, h, "disk", topName(s.topIo, "system"),
      std::format("disk latency {:.0f} ms, queue {:.0f}; top I/O {:.1f} MB/s", s.diskLatencyMs, s.diskQueueDepth, topMbps),
      s.diskLatencyMs / 2);
}

void checkLatency(const Sample& s, std::vector<Finding>& out) {
  // Zero magnitude so measured causes of equal severity rank above the symptom.
  add(out, grade(s.rtLatenessMs, limits::kRtLateWarnMs, limits::kRtLateStallMs), "latency", "system",
      std::format("high-priority thread woke {:.1f} ms late (drivers / power state)", s.rtLatenessMs), 0);
  add(out, grade(s.normalLatenessMs, limits::kNormalLateWarnMs, limits::kNormalLateStallMs), "latency", "system",
      std::format("normal thread woke {:.0f} ms late (CPU contention)", s.normalLatenessMs), 0);
}

}  // namespace

Assessment assess(const Sample& sample) {
  Assessment a;
  checkDrivers(sample, a.findings);
  checkCpu(sample, a.findings);
  checkMemory(sample, a.findings);
  checkDisk(sample, a.findings);
  checkLatency(sample, a.findings);

  a.stall = sample.rtLatenessMs >= limits::kRtLateStallMs || sample.normalLatenessMs >= limits::kNormalLateStallMs;
  const bool explained = std::any_of(a.findings.begin(), a.findings.end(),
                                     [](const Finding& f) { return f.category != "latency"; });
  if (a.stall && !explained) {
    add(a.findings, Health::Bad, "stall", "unknown",
        "system stalled with no measured cause (GPU, power state, or untraced driver)", kUnexplainedStallMagnitude);
  }

  std::stable_sort(a.findings.begin(), a.findings.end(),
                   [](const Finding& x, const Finding& y) { return x.score > y.score; });
  if (a.findings.size() > limits::kMaxFindings) a.findings.resize(limits::kMaxFindings);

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
