#pragma once
// Keeps the tray app running. Respects an explicit user exit (exit code 0)
// until the next logon/unlock; relaunches after crashes with exponential
// backoff; adopts a tray that is already running instead of starting another.
//   AllSessions: service mode (LocalSystem), one tray per interactive session.
//   OwnSession:  per-user mode (no admin), the tray in this process's session.

#include <windows.h>

#include <map>
#include <mutex>
#include <optional>
#include <string>

#include "util.h"

namespace hs {

enum class TrayScope { AllSessions, OwnSession };

class TrayLauncher {
 public:
  TrayLauncher(std::wstring trayPath, TrayScope scope);
  /// SCM session-change notification (any thread).
  void onSessionChange(DWORD eventType, DWORD sessionId);
  /// Ensures the tray runs where it should. Call periodically from one thread.
  void tick();
  /// True once the user chose Exit in a tray this launcher watches (and has not logged on again since).
  bool userClosedTray();

 private:
  struct SessionTray {
    UniqueHandle process;
    bool userExited = false;
    int failures = 0;
    int64_t nextAttemptMs = 0;
  };

  /// PID of a tray already running in `sessionId`, if any.
  std::optional<DWORD> findTrayInSession(DWORD sessionId) const;
  UniqueHandle launchInSession(DWORD sessionId);
  UniqueHandle launchAsSelf();

  std::wstring trayPath_;
  std::wstring trayImageName_;
  TrayScope scope_;
  DWORD ownSession_ = 0;
  std::mutex mutex_;
  std::map<DWORD, SessionTray> sessions_;
};

}  // namespace hs
