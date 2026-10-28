#include "util.h"

#include <algorithm>
#include <cstdio>
#include <mutex>
#include <vector>

namespace hs {

namespace {
constexpr int64_t kUnixEpochIn100ns = 116444736000000000LL;
constexpr int64_t k100nsPerMillisecond = 10000;
constexpr LONGLONG kMaxLogBytes = 2 * 1024 * 1024;
}  // namespace

std::string toUtf8(std::wstring_view text) {
  if (text.empty()) return {};
  const int size = WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0, nullptr, nullptr);
  std::string out(static_cast<size_t>(size), '\0');
  WideCharToMultiByte(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), size, nullptr, nullptr);
  return out;
}

std::wstring toWide(std::string_view text) {
  if (text.empty()) return {};
  const int size = MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0);
  std::wstring out(static_cast<size_t>(size), L'\0');
  MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), size);
  return out;
}

int64_t unixMillisNow() {
  FILETIME ft;
  GetSystemTimePreciseAsFileTime(&ft);
  const int64_t ticks = (static_cast<int64_t>(ft.dwHighDateTime) << 32) | ft.dwLowDateTime;
  return (ticks - kUnixEpochIn100ns) / k100nsPerMillisecond;
}

std::wstring localTimeStamp() {
  SYSTEMTIME t;
  GetLocalTime(&t);
  return std::format(L"{:04}{:02}{:02}-{:02}{:02}{:02}", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond);
}

bool createDirectoryTree(const std::wstring& path) {
  for (size_t pos = path.find(L'\\', 3); pos != std::wstring::npos; pos = path.find(L'\\', pos + 1)) {
    CreateDirectoryW(path.substr(0, pos).c_str(), nullptr);
  }
  CreateDirectoryW(path.c_str(), nullptr);
  const DWORD attributes = GetFileAttributesW(path.c_str());
  return attributes != INVALID_FILE_ATTRIBUTES && (attributes & FILE_ATTRIBUTE_DIRECTORY);
}

std::wstring environmentVariable(const wchar_t* name, const std::wstring& fallback) {
  wchar_t buffer[MAX_PATH];
  const DWORD length = GetEnvironmentVariableW(name, buffer, MAX_PATH);
  if (length == 0 || length >= MAX_PATH) return fallback;
  return std::wstring(buffer, length);
}

bool runningAsLocalSystem() {
  HANDLE rawToken = nullptr;
  if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &rawToken)) return false;
  UniqueHandle token(rawToken);
  std::byte buffer[SECURITY_MAX_SID_SIZE + sizeof(TOKEN_USER)];
  DWORD size = 0;
  if (!GetTokenInformation(token.get(), TokenUser, buffer, sizeof(buffer), &size)) return false;
  return IsWellKnownSid(reinterpret_cast<TOKEN_USER*>(buffer)->User.Sid, WinLocalSystemSid) != FALSE;
}

bool processIsElevated() {
  HANDLE rawToken = nullptr;
  if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &rawToken)) return false;
  UniqueHandle token(rawToken);
  TOKEN_ELEVATION elevation{};
  DWORD size = 0;
  return GetTokenInformation(token.get(), TokenElevation, &elevation, sizeof(elevation), &size) &&
         elevation.TokenIsElevated != 0;
}

void pruneOldestFiles(const std::wstring& directory, const wchar_t* pattern, size_t keep) {
  std::vector<std::wstring> files;
  WIN32_FIND_DATAW data;
  HANDLE find = FindFirstFileW((directory + L"\\" + pattern).c_str(), &data);
  if (find == INVALID_HANDLE_VALUE) return;
  do {
    files.emplace_back(data.cFileName);
  } while (FindNextFileW(find, &data));
  FindClose(find);
  std::sort(files.begin(), files.end());
  for (size_t i = 0; i + keep < files.size(); ++i) DeleteFileW((directory + L"\\" + files[i]).c_str());
}

bool enablePrivilege(const wchar_t* name) {
  HANDLE rawToken = nullptr;
  if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &rawToken)) return false;
  UniqueHandle token(rawToken);
  TOKEN_PRIVILEGES privileges{};
  privileges.PrivilegeCount = 1;
  privileges.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
  if (!LookupPrivilegeValueW(nullptr, name, &privileges.Privileges[0].Luid)) return false;
  AdjustTokenPrivileges(token.get(), FALSE, &privileges, 0, nullptr, nullptr);
  return GetLastError() == ERROR_SUCCESS;
}

std::wstring executableDirectory() {
  std::vector<wchar_t> buffer(MAX_PATH);
  for (;;) {
    const DWORD length = GetModuleFileNameW(nullptr, buffer.data(), static_cast<DWORD>(buffer.size()));
    if (length == 0) return L".";
    if (length < buffer.size()) {
      std::wstring path(buffer.data(), length);
      return path.substr(0, path.find_last_of(L'\\'));
    }
    buffer.resize(buffer.size() * 2);
  }
}

namespace logger {
namespace {
struct LogState {
  std::mutex mutex;
  std::wstring path;
  UniqueHandle file;
  bool echo = false;
};

LogState& state() {
  static LogState instance;
  return instance;
}

void openLocked(LogState& s) {
  s.file.reset(CreateFileW(s.path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
}

void rotateIfNeededLocked(LogState& s) {
  LARGE_INTEGER size{};
  if (!s.file || !GetFileSizeEx(s.file.get(), &size) || size.QuadPart < kMaxLogBytes) return;
  s.file.reset();
  const std::wstring previous = s.path + L".1";
  MoveFileExW(s.path.c_str(), previous.c_str(), MOVEFILE_REPLACE_EXISTING);
  openLocked(s);
}
}  // namespace

void init(const std::wstring& directory, bool echoToConsole) {
  LogState& s = state();
  std::lock_guard lock(s.mutex);
  s.echo = echoToConsole;
  s.path = directory + L"\\hotspotd.log";
  openLocked(s);
}

void write(LogLevel level, std::string_view message) {
  try {
    SYSTEMTIME t;
    GetLocalTime(&t);
    static constexpr const char* kNames[] = {"INFO ", "WARN ", "ERROR"};
    const std::string line = std::format("{:04}-{:02}-{:02} {:02}:{:02}:{:02}.{:03} {} {}\r\n", t.wYear, t.wMonth,
                                         t.wDay, t.wHour, t.wMinute, t.wSecond, t.wMilliseconds,
                                         kNames[static_cast<int>(level)], message);
    LogState& s = state();
    std::lock_guard lock(s.mutex);
    if (s.echo) fputs(line.c_str(), stderr);
    rotateIfNeededLocked(s);
    if (s.file) {
      DWORD written = 0;
      WriteFile(s.file.get(), line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
    }
  } catch (...) {
    // Logging must never take the service down.
  }
}
}  // namespace logger

}  // namespace hs
