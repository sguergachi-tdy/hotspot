// hotspotd entry point.
//   hotspotd.exe              run under the Service Control Manager
//   hotspotd.exe user         per-user collector, no admin needed (started by the tray;
//                             keeps the tray alive and exits when the user exits the tray)
//   hotspotd.exe console      run in the foreground (Ctrl+C to stop)
//   hotspotd.exe install      install + start the service (admin)
//   hotspotd.exe uninstall    stop + remove the service (admin)

#include <windows.h>

#include <atomic>
#include <cstdio>
#include <memory>
#include <optional>
#include <string>

#include "monitor.h"
#include "util.h"

namespace {

constexpr wchar_t kServiceName[] = L"Hotspot";
constexpr wchar_t kDisplayName[] = L"Hotspot Responsiveness Monitor";
constexpr wchar_t kDescription[] =
    L"Finds the processes and drivers that make Windows lag (stalls, DPC/ISR latency, CPU, memory, disk).";
constexpr wchar_t kWerKeyPrefix[] = L"SOFTWARE\\Microsoft\\Windows\\Windows Error Reporting\\LocalDumps\\";
constexpr DWORD kRestartDelayMs = 5'000;
constexpr DWORD kFailureResetSeconds = 86'400;
constexpr DWORD kStopWaitHintMs = 30'000;
constexpr DWORD kStopPollMs = 250;
constexpr int kStopPollAttempts = 120;
constexpr DWORD kDumpCount = 3;
constexpr DWORD kMiniDump = 1;
// One per-user collector per session (the service uses its own SCM-enforced single instance).
constexpr wchar_t kUserInstanceMutex[] = L"Local\\HotspotCollector";

enum class RunMode { Service, User, Console };

SERVICE_STATUS_HANDLE g_statusHandle = nullptr;
SERVICE_STATUS g_status{};
hs::UniqueHandle g_stopEvent;
// Set and cleared by the monitor thread, read by the service-control thread.
std::atomic<hs::Monitor*> g_monitor{nullptr};

std::wstring dataDirectory(bool service) {
  const std::wstring base = service ? hs::environmentVariable(L"ProgramData", L"C:\\ProgramData")
                                    : hs::environmentVariable(L"LOCALAPPDATA", hs::executableDirectory());
  return base + L"\\Hotspot";
}

void reportStatus(DWORD state, DWORD exitCode = NO_ERROR, DWORD waitHint = 0) {
  static DWORD checkpoint = 1;
  g_status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
  g_status.dwCurrentState = state;
  g_status.dwWin32ExitCode = exitCode;
  g_status.dwWaitHint = waitHint;
  g_status.dwControlsAccepted =
      state == SERVICE_START_PENDING ? 0 : SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE;
  g_status.dwCheckPoint = (state == SERVICE_RUNNING || state == SERVICE_STOPPED) ? 0 : checkpoint++;
  SetServiceStatus(g_statusHandle, &g_status);
}

DWORD WINAPI serviceControl(DWORD control, DWORD eventType, LPVOID eventData, LPVOID) {
  switch (control) {
    case SERVICE_CONTROL_STOP:
    case SERVICE_CONTROL_SHUTDOWN:
      hs::logger::info("stop requested: {}", control == SERVICE_CONTROL_SHUTDOWN ? "Windows shutting down" : "service stop");
      reportStatus(SERVICE_STOP_PENDING, NO_ERROR, kStopWaitHintMs);
      SetEvent(g_stopEvent.get());
      return NO_ERROR;
    case SERVICE_CONTROL_SESSIONCHANGE:
      if (hs::Monitor* monitor = g_monitor.load(); monitor && eventData) {
        monitor->onSessionChange(eventType, static_cast<WTSSESSION_NOTIFICATION*>(eventData)->dwSessionId);
      }
      return NO_ERROR;
    case SERVICE_CONTROL_INTERROGATE:
      return NO_ERROR;
    default:
      return ERROR_CALL_NOT_IMPLEMENTED;
  }
}

void runMonitor(RunMode mode) {
  const bool service = mode == RunMode::Service;
  const std::wstring data = dataDirectory(service);
  hs::createDirectoryTree(data);
  hs::logger::init(data, mode == RunMode::Console);
  hs::logger::info("hotspotd starting (mode={}, elevated={}, data={})",
                   service ? "service" : mode == RunMode::User ? "user" : "console", hs::processIsElevated(),
                   hs::toUtf8(data));
  if (!hs::enablePrivilege(SE_DEBUG_NAME)) hs::logger::info("SeDebugPrivilege unavailable; driver names may be unknown");
  std::optional<hs::TrayScope> trayScope;
  if (service) trayScope = hs::TrayScope::AllSessions;
  if (mode == RunMode::User) trayScope = hs::TrayScope::OwnSession;
  hs::Monitor monitor(data, trayScope);
  g_monitor = &monitor;
  if (service) reportStatus(SERVICE_RUNNING);
  monitor.run(g_stopEvent.get());
  g_monitor = nullptr;
  hs::logger::info("hotspotd stopped");
}

void WINAPI serviceMain(DWORD, LPWSTR*) {
  g_statusHandle = RegisterServiceCtrlHandlerExW(kServiceName, serviceControl, nullptr);
  if (!g_statusHandle) return;
  reportStatus(SERVICE_START_PENDING, NO_ERROR, kStopWaitHintMs);
  runMonitor(RunMode::Service);
  reportStatus(SERVICE_STOPPED);
}

BOOL WINAPI consoleControl(DWORD type) {
  hs::logger::info("stop requested: {}", type == CTRL_LOGOFF_EVENT    ? "user signing out"
                                         : type == CTRL_SHUTDOWN_EVENT ? "Windows shutting down"
                                         : type == CTRL_CLOSE_EVENT    ? "console closed"
                                                                       : "Ctrl+C");
  SetEvent(g_stopEvent.get());
  return TRUE;
}

void configureCrashDumps(const std::wstring& exeName, bool enable) {
  const std::wstring key = kWerKeyPrefix + exeName;
  if (!enable) {
    RegDeleteKeyW(HKEY_LOCAL_MACHINE, key.c_str());
    return;
  }
  HKEY handle = nullptr;
  if (RegCreateKeyExW(HKEY_LOCAL_MACHINE, key.c_str(), 0, nullptr, 0, KEY_SET_VALUE, nullptr, &handle, nullptr) != ERROR_SUCCESS) {
    return;
  }
  const std::wstring folder = L"%ProgramData%\\Hotspot\\dumps";
  RegSetValueExW(handle, L"DumpFolder", 0, REG_EXPAND_SZ, reinterpret_cast<const BYTE*>(folder.c_str()),
                 static_cast<DWORD>((folder.size() + 1) * sizeof(wchar_t)));
  RegSetValueExW(handle, L"DumpCount", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&kDumpCount), sizeof(DWORD));
  RegSetValueExW(handle, L"DumpType", 0, REG_DWORD, reinterpret_cast<const BYTE*>(&kMiniDump), sizeof(DWORD));
  RegCloseKey(handle);
}

int install() {
  wchar_t path[MAX_PATH];
  if (!GetModuleFileNameW(nullptr, path, MAX_PATH)) return 1;
  const std::wstring binary = L"\"" + std::wstring(path) + L"\"";

  SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_ALL_ACCESS);
  if (!manager) {
    fwprintf(stderr, L"Cannot open the service manager (error %lu). Run as administrator.\n", GetLastError());
    return 1;
  }
  SC_HANDLE service = CreateServiceW(manager, kServiceName, kDisplayName, SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS,
                                     SERVICE_AUTO_START, SERVICE_ERROR_NORMAL, binary.c_str(), nullptr, nullptr,
                                     nullptr, nullptr, nullptr);
  if (!service && GetLastError() == ERROR_SERVICE_EXISTS) {
    service = OpenServiceW(manager, kServiceName, SERVICE_ALL_ACCESS);
    if (service) {
      ChangeServiceConfigW(service, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE, binary.c_str(), nullptr,
                           nullptr, nullptr, nullptr, nullptr, kDisplayName);
    }
  }
  if (!service) {
    fwprintf(stderr, L"CreateService failed (error %lu)\n", GetLastError());
    CloseServiceHandle(manager);
    return 1;
  }

  SERVICE_DESCRIPTIONW description{const_cast<wchar_t*>(kDescription)};
  ChangeServiceConfig2W(service, SERVICE_CONFIG_DESCRIPTION, &description);
  SC_ACTION actions[] = {{SC_ACTION_RESTART, kRestartDelayMs}, {SC_ACTION_RESTART, kRestartDelayMs},
                         {SC_ACTION_RESTART, kRestartDelayMs}};
  SERVICE_FAILURE_ACTIONSW failure{kFailureResetSeconds, nullptr, nullptr, static_cast<DWORD>(std::size(actions)), actions};
  ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS, &failure);
  SERVICE_FAILURE_ACTIONS_FLAG flag{TRUE};
  ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS_FLAG, &flag);
  configureCrashDumps(L"hotspotd.exe", true);
  configureCrashDumps(L"HotspotTray.exe", true);

  const bool started = StartServiceW(service, 0, nullptr) || GetLastError() == ERROR_SERVICE_ALREADY_RUNNING;
  wprintf(started ? L"Hotspot service installed and running.\n" : L"Installed, but start failed (error %lu).\n",
          GetLastError());
  CloseServiceHandle(service);
  CloseServiceHandle(manager);
  return started ? 0 : 1;
}

int uninstall() {
  SC_HANDLE manager = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
  if (!manager) {
    fwprintf(stderr, L"Cannot open the service manager (error %lu). Run as administrator.\n", GetLastError());
    return 1;
  }
  SC_HANDLE service = OpenServiceW(manager, kServiceName, SERVICE_STOP | SERVICE_QUERY_STATUS | DELETE);
  if (!service) {
    fwprintf(stderr, L"Service not found (error %lu)\n", GetLastError());
    CloseServiceHandle(manager);
    return 1;
  }
  SERVICE_STATUS status{};
  if (ControlService(service, SERVICE_CONTROL_STOP, &status)) {
    for (int i = 0; i < kStopPollAttempts && QueryServiceStatus(service, &status) &&
                    status.dwCurrentState != SERVICE_STOPPED;
         ++i) {
      Sleep(kStopPollMs);
    }
  }
  const bool deleted = DeleteService(service) != FALSE;
  configureCrashDumps(L"hotspotd.exe", false);
  configureCrashDumps(L"HotspotTray.exe", false);
  wprintf(deleted ? L"Hotspot service removed.\n" : L"DeleteService failed (error %lu)\n", GetLastError());
  CloseServiceHandle(service);
  CloseServiceHandle(manager);
  return deleted ? 0 : 1;
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
  g_stopEvent.reset(CreateEventW(nullptr, TRUE, FALSE, nullptr));
  const std::wstring command = argc > 1 ? argv[1] : L"";

  if (command == L"install") return install();
  if (command == L"uninstall") return uninstall();
  if (command == L"console" || command == L"user") {
    hs::UniqueHandle instance(CreateMutexW(nullptr, FALSE, kUserInstanceMutex));
    if (GetLastError() == ERROR_ALREADY_EXISTS) {
      fwprintf(stderr, L"hotspotd is already running in this session.\n");
      return 0;
    }
    SetConsoleCtrlHandler(consoleControl, TRUE);
    runMonitor(command == L"user" ? RunMode::User : RunMode::Console);
    return 0;
  }
  if (!command.empty()) {
    fwprintf(stderr, L"usage: hotspotd [user|console|install|uninstall]\n");
    return 2;
  }

  wchar_t name[] = L"Hotspot";
  const SERVICE_TABLE_ENTRYW table[] = {{name, serviceMain}, {nullptr, nullptr}};
  if (!StartServiceCtrlDispatcherW(table)) {
    fwprintf(stderr, L"Not started by the service manager. Use: hotspotd [user|console|install|uninstall]\n");
    return 1;
  }
  return 0;
}
