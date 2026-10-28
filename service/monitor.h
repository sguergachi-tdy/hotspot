#pragma once
// Owns every collector and runs the once-per-second loop.

#include <windows.h>

#include <deque>
#include <memory>
#include <mutex>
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
  /// `launchTray` = keep the tray running in user sessions (service mode only).
  Monitor(std::wstring dataDirectory, bool launchTray);
  /// Blocks until `stopEvent` is signaled.
  void run(HANDLE stopEvent);
  /// Forwarded SCM session notifications.
  void onSessionChange(DWORD eventType, DWORD sessionId);

 private:
  void tick();
  void governSelf();
  void handleCommand(const std::string& command);
  void recordIncident(const Incident& incident);
  std::vector<std::string> backlog();

  std::wstring dataDirectory_;
  SystemSampler sampler_;
  StallCanary rtCanary_;
  StallCanary normalCanary_;
  DriverLatencyTrace driverTrace_;
  DeepCapture capture_;
  EpisodeTracker episodes_;
  std::unique_ptr<TrayLauncher> trayLauncher_;
  PipeServer pipe_;

  std::mutex backlogMutex_;
  std::deque<std::string> recentIncidents_;
  std::string lastSampleLine_;

  uint64_t tickCount_ = 0;
  uint64_t lastOwnCpu100ns_ = 0;
  uint64_t lastGovernMs_ = 0;
  int overBudgetTicks_ = 0;
};

}  // namespace hs
