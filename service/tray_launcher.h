#pragma once
// Keeps the tray app running in every active interactive session. Respects an
// explicit user exit (exit code 0) until the next logon/unlock; relaunches
// after crashes with exponential backoff. Only works when running as LocalSystem.

#include <windows.h>

#include <atomic>
#include <map>
#include <mutex>
#include <string>

#include "util.h"

namespace hs {

class TrayLauncher {
 public:
  explicit TrayLauncher(std::wstring trayPath);
  /// SCM session-change notification (any thread).
  void onSessionChange(DWORD eventType, DWORD sessionId);
  /// Ensures the tray runs where it should. Call periodically from one thread.
  void tick();

 private:
  struct SessionTray {
    UniqueHandle process;
    bool userExited = false;
    int failures = 0;
    int64_t nextAttemptMs = 0;
  };

  bool trayRunningInSession(DWORD sessionId) const;
  UniqueHandle launchInSession(DWORD sessionId);

  std::wstring trayPath_;
  std::wstring trayImageName_;
  std::mutex mutex_;
  std::map<DWORD, SessionTray> sessions_;
};

}  // namespace hs
