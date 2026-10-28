#include "tray_launcher.h"

#include <tlhelp32.h>
#include <userenv.h>
#include <wtsapi32.h>

#include <algorithm>
#include <set>

namespace hs {

namespace {
constexpr int64_t kBaseBackoffMs = 5'000;
constexpr int64_t kMaxBackoffMs = 600'000;
constexpr int kMaxBackoffShift = 7;
constexpr DWORD kUserExitCode = 0;
}  // namespace

TrayLauncher::TrayLauncher(std::wstring trayPath, TrayScope scope) : trayPath_(std::move(trayPath)), scope_(scope) {
  trayImageName_ = trayPath_.substr(trayPath_.find_last_of(L'\\') + 1);
  ProcessIdToSessionId(GetCurrentProcessId(), &ownSession_);
}

bool TrayLauncher::userClosedTray() {
  std::lock_guard lock(mutex_);
  return std::any_of(sessions_.begin(), sessions_.end(), [](const auto& entry) { return entry.second.userExited; });
}

void TrayLauncher::onSessionChange(DWORD eventType, DWORD sessionId) {
  if (eventType != WTS_SESSION_LOGON && eventType != WTS_SESSION_UNLOCK && eventType != WTS_CONSOLE_CONNECT &&
      eventType != WTS_REMOTE_CONNECT) {
    return;
  }
  std::lock_guard lock(mutex_);
  SessionTray& s = sessions_[sessionId];
  s.userExited = false;
  s.failures = 0;
  s.nextAttemptMs = 0;
}

std::optional<DWORD> TrayLauncher::findTrayInSession(DWORD sessionId) const {
  UniqueHandle snapshot(CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0));
  if (!snapshot) return 0;  // cannot tell; report "running" (unwatchable) rather than risk duplicates
  PROCESSENTRY32W entry{sizeof(entry)};
  for (BOOL ok = Process32FirstW(snapshot.get(), &entry); ok; ok = Process32NextW(snapshot.get(), &entry)) {
    DWORD session = 0;
    if (_wcsicmp(entry.szExeFile, trayImageName_.c_str()) == 0 &&
        ProcessIdToSessionId(entry.th32ProcessID, &session) && session == sessionId) {
      return entry.th32ProcessID;
    }
  }
  return std::nullopt;
}

UniqueHandle TrayLauncher::launchAsSelf() {
  std::wstring commandLine = L"\"" + trayPath_ + L"\"";
  STARTUPINFOW startup{sizeof(startup)};
  PROCESS_INFORMATION info{};
  if (!CreateProcessW(trayPath_.c_str(), commandLine.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup,
                      &info)) {
    logger::error("tray: launch failed (error {})", GetLastError());
    return {};
  }
  CloseHandle(info.hThread);
  logger::info("tray: launched (pid {})", info.dwProcessId);
  return UniqueHandle(info.hProcess);
}

UniqueHandle TrayLauncher::launchInSession(DWORD sessionId) {
  HANDLE rawUser = nullptr;
  if (!WTSQueryUserToken(sessionId, &rawUser)) {
    logger::warn("tray: no user token for session {} (error {})", sessionId, GetLastError());
    return {};
  }
  UniqueHandle userToken(rawUser);
  HANDLE rawPrimary = nullptr;
  if (!DuplicateTokenEx(userToken.get(), MAXIMUM_ALLOWED, nullptr, SecurityIdentification, TokenPrimary, &rawPrimary)) {
    return {};
  }
  UniqueHandle primary(rawPrimary);
  void* environment = nullptr;
  if (!CreateEnvironmentBlock(&environment, primary.get(), FALSE)) environment = nullptr;

  std::wstring commandLine = L"\"" + trayPath_ + L"\"";
  wchar_t desktop[] = L"winsta0\\default";
  STARTUPINFOW startup{sizeof(startup)};
  startup.lpDesktop = desktop;
  PROCESS_INFORMATION info{};
  const BOOL ok = CreateProcessAsUserW(primary.get(), trayPath_.c_str(), commandLine.data(), nullptr, nullptr, FALSE,
                                       CREATE_UNICODE_ENVIRONMENT, environment, nullptr, &startup, &info);
  const DWORD error = GetLastError();
  if (environment) DestroyEnvironmentBlock(environment);
  if (!ok) {
    logger::error("tray: launch in session {} failed (error {})", sessionId, error);
    return {};
  }
  CloseHandle(info.hThread);
  logger::info("tray: launched in session {} (pid {})", sessionId, info.dwProcessId);
  return UniqueHandle(info.hProcess);
}

void TrayLauncher::tick() {
  if (GetFileAttributesW(trayPath_.c_str()) == INVALID_FILE_ATTRIBUTES) return;

  std::set<DWORD> active;
  if (scope_ == TrayScope::OwnSession) {
    active.insert(ownSession_);
  } else {
    WTS_SESSION_INFOW* list = nullptr;
    DWORD count = 0;
    if (!WTSEnumerateSessionsW(WTS_CURRENT_SERVER_HANDLE, 0, 1, &list, &count)) return;
    for (DWORD i = 0; i < count; ++i) {
      if (list[i].State == WTSActive && list[i].SessionId != 0) active.insert(list[i].SessionId);
    }
    WTSFreeMemory(list);
  }

  std::lock_guard lock(mutex_);
  std::erase_if(sessions_, [&](const auto& entry) { return !active.contains(entry.first); });
  const int64_t now = unixMillisNow();

  for (DWORD sessionId : active) {
    SessionTray& s = sessions_[sessionId];
    if (s.process && WaitForSingleObject(s.process.get(), 0) == WAIT_OBJECT_0) {
      DWORD exitCode = 1;
      GetExitCodeProcess(s.process.get(), &exitCode);
      s.process.reset();
      if (exitCode == kUserExitCode) {
        s.userExited = true;
        logger::info("tray: user closed tray in session {}", sessionId);
      } else {
        ++s.failures;
        s.nextAttemptMs = now + std::min(kMaxBackoffMs, kBaseBackoffMs << std::min(s.failures, kMaxBackoffShift));
        logger::warn("tray: exited with 0x{:08X} in session {}; relaunching later", exitCode, sessionId);
      }
    }
    if (s.process || s.userExited || now < s.nextAttemptMs) continue;
    if (const std::optional<DWORD> pid = findTrayInSession(sessionId)) {
      // Adopt it so its exit (crash or user Exit) is seen. If it cannot be opened it is simply left alone.
      s.process.reset(*pid ? OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, *pid) : nullptr);
      continue;
    }
    s.process = scope_ == TrayScope::OwnSession ? launchAsSelf() : launchInSession(sessionId);
    if (!s.process) s.nextAttemptMs = now + kMaxBackoffMs / 10;
  }
}

}  // namespace hs
