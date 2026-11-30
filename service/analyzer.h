#pragma once
// Turns a Sample into a health verdict with ranked suspects, and groups bad
// seconds into incidents. Pure logic: no OS calls.

#include <optional>

#include "model.h"

namespace hs {

namespace limits {
// Wake-up lateness of a TIME_CRITICAL thread: only DPC/ISR, other real-time work
// or power-state exits can delay it, so even small values matter.
constexpr double kRtLateWarnMs = 4;
constexpr double kRtLateStallMs = 16;
// Wake-up lateness of a NORMAL thread: reflects CPU contention felt by apps.
constexpr double kNormalLateWarnMs = 30;
constexpr double kNormalLateStallMs = 100;
// Single DPC/ISR duration (Microsoft guidance: well under 100 us).
constexpr double kDriverWarnMs = 1;
constexpr double kDriverBadMs = 4;
// DPC+ISR time per driver per second.
constexpr double kDriverTotalWarnMs = 100;
constexpr double kDriverTotalBadMs = 300;
constexpr double kCoreInterruptWarnPercent = 20;
constexpr double kCoreInterruptBadPercent = 50;
constexpr double kCpuWarnPercent = 85;
constexpr double kCpuBadPercent = 95;
constexpr uint32_t kMemoryWarnPercent = 90;
constexpr uint32_t kMemoryBadPercent = 95;
constexpr double kCommitWarnPercent = 90;
constexpr double kCommitBadPercent = 97;
constexpr double kHardFaultsWarnPerSec = 500;
constexpr double kHardFaultsBadPerSec = 2000;
constexpr double kDiskLatencyWarnMs = 25;
constexpr double kDiskLatencyBadMs = 100;
constexpr double kDiskQueueWarn = 4;
constexpr double kDiskQueueBad = 16;
// GPU load and CPU clock are reported only while the wake canaries measure lag: a busy GPU (games, video) or a slow
// clock while idle is normal by itself, so these raise at most a warning. A slow clock can delay any thread's wake;
// a busy GPU engine cannot, so it is listed as context and never counts as the explanation for a stall.
constexpr double kGpuWarnPercent = 90;
constexpr double kCpuClockWarnPercent = 50;
// Extra evidence requires measured wake delay. Queue length is normalized by logical CPU count;
// paging also requires low-memory pressure, because mapped-file reads alone are not memory exhaustion.
constexpr double kCoreBusyWarnPercent = 95;
constexpr double kCpuUnrestrictedPercent = 100;
constexpr double kQueuePerCpuWarn = 1;
constexpr double kPagingTrafficWarnPerSec = 1000;
// Hybrid CPUs: work held on efficiency cores while performance cores sit mostly idle.
constexpr double kEfficiencyCoresBusyWarnPercent = 90;
constexpr double kPerformanceCoresIdlePercent = 50;
// Supporting clues pair resource pressure with activity; none is a hardware fault or leak detector.
constexpr double kGpuMemoryWarnPercent = 90;
constexpr double kGpuMemoryEngineActivePercent = 25;
constexpr double kContextSwitchesPerCpuWarn = 5000;
constexpr double kNonpagedPoolWarnShare = 0.10;
constexpr double kNonpagedPoolWarnMb = 512;
constexpr double kModifiedPagesWarnShare = 0.05;
constexpr double kModifiedPagesWarnMb = 256;
constexpr double kWindowsDriveLowSpaceMb = 10 * 1024;
constexpr double kWindowsDriveLowSpacePercent = 10;
constexpr size_t kMaxFindings = 6;
// An incident ends after this many consecutive healthy seconds...
constexpr int kIncidentQuietSeconds = 3;
// ...or is split after this long so very long episodes still get reported.
constexpr int64_t kIncidentMaxMs = 60'000;
}  // namespace limits

/// Evaluates one sample against the limits above.
Assessment assess(const Sample& sample);

/// How bad one second was, for picking the worst second of a period: stalls first, then findings.
double severityScore(const Assessment& assessment);

/// Groups consecutive troubled seconds into a single Incident.
class EpisodeTracker {
 public:
  /// Feed every second. Returns an incident when an episode closes.
  std::optional<Incident> onTick(int64_t nowMs, const Sample& sample, const Assessment& assessment);

 private:
  std::optional<Incident> current_;
  double worstScore_ = -1;
  int quietTicks_ = 0;
};

}  // namespace hs
