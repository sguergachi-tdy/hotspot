#pragma once
// Owns every collector and runs the once-per-second loop.

#include <windows.h>

#include <atomic>
#include <deque>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

#include "analyzer.h"
#include "background_writer.h"
#include "canary.h"
#include "deep_capture.h"
#include "driver_trace.h"
#include "pipe_server.h"
#include "sampler.h"
#include "timeline.h"
#include "tray_launcher.h"

namespace hs {

class Monitor {
 public:
  /// `trayScope`: keep the tray running (service: every session; user mode: own session), or nullopt for none.
  Monitor(std::wstring dataDirectory, std::optional<TrayScope> trayScope);
  /// Blocks until `stopEvent` is signaled, or (user mode) the user exits the tray.
  void run(HANDLE stopEvent);
  /// Forwarded SCM session notifications.
  void onSessionChange(DWORD eventType, DWORD sessionId);

 private:
  void tick();
  void governSelf();
  void handleCommand(const std::string& command);
  /// Snapshots the samples around `incident` and hands saving and announcing it to writer_, so a
  /// stalled disk never stops sampling.
  void recordIncident(const Incident& incident);
  /// Writer thread: saves the timeline first (clients open it on arrival), then keeps, broadcasts
  /// and appends the incident line.
  void saveIncident(const Incident& incident, const std::string& timeline);
  /// Writer thread: forgets every incident: the retained backlog, the incident log and its rotation,
  /// and the per-incident timelines (WPR traces are kept). Then tells clients with a "cleared" message.
  void clearIncidents();
  /// Restores retained metadata from the rotating log before starting pipe clients.
  void restoreIncidents();
  /// Saves `timeline` to captures\incident-<start>-<end>.jsonl; returns the UTF-8 path, or "" if
  /// it could not be written. Needs no privileges.
  std::string writeTimeline(const Incident& incident, const std::string& timeline);
  std::vector<std::string> backlog();

  std::wstring dataDirectory_;
  SystemSampler sampler_;
  StallCanary rtCanary_;
  StallCanary normalCanary_;
  DriverLatencyTrace driverTrace_;
  DeepCapture capture_;
  EpisodeTracker episodes_;
  std::optional<TrayScope> trayScope_;
  std::unique_ptr<TrayLauncher> trayLauncher_;
  PipeServer pipe_;

  std::mutex backlogMutex_;
  std::deque<std::string> recentIncidents_;
  std::string lastSampleLine_;
  std::deque<Incident> pendingFreezes_;
  bool clearRequested_ = false;

  // Tick-thread only (history_ is constructed after pipe_, matching the init list).
  SampleHistory history_;
  bool stopRequested_ = false;
  std::atomic<bool> markRequested_{false};

  uint64_t tickCount_ = 0;
  /// How long the last tick's system sample took, for the slow-tick log.
  int64_t lastCollectMs_ = 0;
  uint64_t lastOwnCpu100ns_ = 0;
  uint64_t lastGovernMs_ = 0;
  int overBudgetTicks_ = 0;

  // Declared last so it is destroyed first, while the members its jobs use still exist.
  BackgroundWriter writer_;
};

}  // namespace hs
