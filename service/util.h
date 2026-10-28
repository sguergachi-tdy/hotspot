#pragma once
// Small Win32 helpers shared by the service: RAII handles, string conversion,
// time, directories and a size-capped rotating log.

#include <windows.h>

#include <cstdint>
#include <format>
#include <string>
#include <string_view>
#include <utility>

namespace hs {

/// Owns a kernel HANDLE; treats nullptr and INVALID_HANDLE_VALUE as empty.
class UniqueHandle {
 public:
  UniqueHandle() = default;
  explicit UniqueHandle(HANDLE handle) : handle_(handle) {}
  ~UniqueHandle() { reset(); }
  UniqueHandle(const UniqueHandle&) = delete;
  UniqueHandle& operator=(const UniqueHandle&) = delete;
  UniqueHandle(UniqueHandle&& other) noexcept : handle_(std::exchange(other.handle_, nullptr)) {}
  UniqueHandle& operator=(UniqueHandle&& other) noexcept {
    if (this != &other) {
      reset();
      handle_ = std::exchange(other.handle_, nullptr);
    }
    return *this;
  }

  HANDLE get() const { return handle_; }
  explicit operator bool() const { return handle_ != nullptr && handle_ != INVALID_HANDLE_VALUE; }
  void reset(HANDLE handle = nullptr) {
    if (*this) CloseHandle(handle_);
    handle_ = handle;
  }

 private:
  HANDLE handle_ = nullptr;
};

/// Converts UTF-16 to UTF-8 (invalid sequences become U+FFFD).
std::string toUtf8(std::wstring_view text);
/// Converts UTF-8 to UTF-16.
std::wstring toWide(std::string_view text);
/// Wall-clock milliseconds since the Unix epoch.
int64_t unixMillisNow();
/// Local time formatted as "YYYYMMDD-HHMMSS" (for file names).
std::wstring localTimeStamp();
/// Creates `path` and all missing parents. Returns true if it exists afterwards.
bool createDirectoryTree(const std::wstring& path);
/// Reads an environment variable; returns `fallback` when unset.
std::wstring environmentVariable(const wchar_t* name, const std::wstring& fallback);
/// True when the current process token is LocalSystem.
bool runningAsLocalSystem();
/// True when the process token is elevated (admin or SYSTEM).
bool processIsElevated();
/// Deletes all but the `keep` newest files matching `pattern` in `directory`. Relies on names that
/// sort chronologically (e.g. "hotspot-YYYYMMDD-HHMMSS.etl").
void pruneOldestFiles(const std::wstring& directory, const wchar_t* pattern, size_t keep);
/// Enables a privilege (e.g. SE_DEBUG_NAME) on the process token if it is present.
bool enablePrivilege(const wchar_t* name);
/// Directory containing the running executable (no trailing backslash).
std::wstring executableDirectory();

enum class LogLevel { Info, Warn, Error };

namespace logger {
/// Opens `directory`\hotspotd.log (rotated at a fixed size). Safe to call once.
void init(const std::wstring& directory, bool echoToConsole);
/// Writes one timestamped line. Thread-safe; never throws.
void write(LogLevel level, std::string_view message);

template <class... Args>
void info(std::string_view format, const Args&... args) {
  write(LogLevel::Info, std::vformat(format, std::make_format_args(args...)));
}
template <class... Args>
void warn(std::string_view format, const Args&... args) {
  write(LogLevel::Warn, std::vformat(format, std::make_format_args(args...)));
}
template <class... Args>
void error(std::string_view format, const Args&... args) {
  write(LogLevel::Error, std::vformat(format, std::make_format_args(args...)));
}
}  // namespace logger

}  // namespace hs
