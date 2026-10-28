#pragma once
// Executes CapturePolicy decisions with the in-box Windows Performance
// Recorder (wpr.exe) on a worker thread so the sampler is never blocked.

#include <windows.h>

#include <atomic>
#include <condition_variable>
#include <mutex>
#include <optional>
#include <string>
#include <thread>

#include "capture_policy.h"

namespace hs {

struct CaptureStatus {
  CaptureMode mode = CaptureMode::Adaptive;
  std::string state;  // off | idle | armed | busy | unavailable
  std::string lastFile;
  std::string lastSnapshot;  // filled by Monitor (sample snapshots work without admin)
};

class DeepCapture {
 public:
  /// `dataDirectory` holds the mode file and marker; captures go to `dataDirectory`\captures.
  explicit DeepCapture(std::wstring dataDirectory);
  ~DeepCapture();
  DeepCapture(const DeepCapture&) = delete;
  DeepCapture& operator=(const DeepCapture&) = delete;

  void start();
  /// Cancels any running recording and joins the worker.
  void stop();
  /// Main-loop tick (once per second).
  void tick(int64_t nowMs, Health health, bool stall);
  /// Thread-safe: ask for a save at the next tick (arms first if idle).
  void requestSave() { userRequest_ = true; }
  /// Thread-safe: change and persist the mode.
  void setMode(CaptureMode mode);
  CaptureStatus status() const;

 private:
  void worker();
  void execute(CaptureAction action);
  bool runWpr(const std::wstring& arguments, DWORD timeoutMs);
  /// True when wpr.exe exists and this process is elevated (WPR refuses otherwise). Logs why not.
  bool wprUsable() const;
  void pruneCaptures();

  std::wstring dataDirectory_;
  std::wstring captureDirectory_;
  std::wstring markerPath_;
  std::wstring modePath_;
  std::wstring wprPath_;

  mutable std::mutex mutex_;
  std::condition_variable wake_;
  CapturePolicy policy_;
  std::optional<CaptureAction> pending_;
  bool busy_ = false;
  bool stopping_ = false;
  bool available_ = true;
  int consecutiveFailures_ = 0;
  std::string lastFile_;
  std::atomic<bool> userRequest_{false};
  std::thread thread_;
};

}  // namespace hs
