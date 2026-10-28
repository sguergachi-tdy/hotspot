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
#include "canary.h"
#include "deep_capture.h"
#include "driver_trace.h"
#include "pipe_server.h"
#include "sampler.h"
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
  void recordIncident(const Incident& incident);
  /// Writes the last few minutes of samples to captures\hotspot-<time>.jsonl. Needs no privileges.
  void writeSnapshot(const char* reason);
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

  // Tick-thread only.
  std::deque<std::string> recentSamples_;
  std::string lastSnapshot_;
  int64_t lastAutoSnapshotMs_ = 0;
  bool stopRequested_ = false;
  std::atomic<bool> snapshotRequested_{false};

  uint64_t tickCount_ = 0;
  uint64_t lastOwnCpu100ns_ = 0;
  uint64_t lastGovernMs_ = 0;
  int overBudgetTicks_ = 0;
};

}  // namespace hs
