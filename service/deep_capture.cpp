#include "deep_capture.h"

#include <algorithm>
#include <vector>

#include "util.h"

namespace hs {

namespace {
constexpr DWORD kStartTimeoutMs = 60'000;
constexpr DWORD kSaveTimeoutMs = 300'000;
constexpr DWORD kCancelTimeoutMs = 60'000;
constexpr int kMaxFailuresBeforeUnavailable = 3;
constexpr size_t kMaxCaptureFiles = 5;
constexpr DWORD kModeFileMaxBytes = 32;
// CPU sampling + context switches + disk I/O: enough to explain most stalls.
constexpr wchar_t kStartArguments[] = L"-start CPU -start DiskIO";

void writeSmallFile(const std::wstring& path, std::string_view content) {
  UniqueHandle file(CreateFileW(path.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr));
  DWORD written = 0;
  if (file) WriteFile(file.get(), content.data(), static_cast<DWORD>(content.size()), &written, nullptr);
}

std::string readSmallFile(const std::wstring& path) {
  UniqueHandle file(CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr));
  if (!file) return {};
  char buffer[kModeFileMaxBytes] = {};
  DWORD read = 0;
  ReadFile(file.get(), buffer, sizeof(buffer) - 1, &read, nullptr);
  std::string text(buffer, read);
  while (!text.empty() && isspace(static_cast<unsigned char>(text.back()))) text.pop_back();
  return text;
}
}  // namespace

DeepCapture::DeepCapture(std::wstring dataDirectory)
    : dataDirectory_(std::move(dataDirectory)),
      captureDirectory_(dataDirectory_ + L"\\captures"),
      markerPath_(dataDirectory_ + L"\\wpr-armed.marker"),
      modePath_(dataDirectory_ + L"\\capture-mode.txt"),
      wprPath_(environmentVariable(L"SystemRoot", L"C:\\Windows") + L"\\System32\\wpr.exe") {
  CaptureMode mode;
  if (parseCaptureMode(readSmallFile(modePath_), mode)) policy_.setMode(mode);
}

DeepCapture::~DeepCapture() { stop(); }

void DeepCapture::start() {
  if (thread_.joinable()) return;
  if (GetFileAttributesW(wprPath_.c_str()) == INVALID_FILE_ATTRIBUTES) {
    available_ = false;
    logger::warn("deep capture unavailable: {} not found", toUtf8(wprPath_));
    return;
  }
  createDirectoryTree(captureDirectory_);
  {
    std::lock_guard lock(mutex_);
    stopping_ = false;
    if (GetFileAttributesW(markerPath_.c_str()) != INVALID_FILE_ATTRIBUTES) {
      pending_ = CaptureAction::Disarm;  // a previous run left WPR recording
      busy_ = true;
    }
  }
  thread_ = std::thread([this] { worker(); });
}

void DeepCapture::stop() {
  if (!thread_.joinable()) return;
  {
    std::lock_guard lock(mutex_);
    stopping_ = true;
  }
  wake_.notify_all();
  thread_.join();
  if (policy_.armed()) execute(CaptureAction::Disarm);
}

void DeepCapture::tick(int64_t nowMs, Health health, bool stall) {
  std::lock_guard lock(mutex_);
  if (!thread_.joinable() || busy_ || !available_) return;
  const CaptureAction action = policy_.onTick(nowMs, health, stall, userRequest_.exchange(false));
  if (action == CaptureAction::None) return;
  pending_ = action;
  busy_ = true;
  wake_.notify_all();
}

void DeepCapture::setMode(CaptureMode mode) {
  std::lock_guard lock(mutex_);
  policy_.setMode(mode);
  available_ = GetFileAttributesW(wprPath_.c_str()) != INVALID_FILE_ATTRIBUTES;
  consecutiveFailures_ = 0;
  writeSmallFile(modePath_, captureModeName(mode));
  logger::info("deep capture mode set to {}", captureModeName(mode));
}

CaptureStatus DeepCapture::status() const {
  std::lock_guard lock(mutex_);
  CaptureStatus s;
  s.mode = policy_.mode();
  s.lastFile = lastFile_;
  if (!available_) s.state = "unavailable";
  else if (busy_) s.state = "busy";
  else if (policy_.armed()) s.state = "armed";
  else s.state = policy_.mode() == CaptureMode::Off ? "off" : "idle";
  return s;
}

void DeepCapture::worker() {
  for (;;) {
    CaptureAction action;
    {
      std::unique_lock lock(mutex_);
      wake_.wait(lock, [this] { return stopping_ || pending_.has_value(); });
      if (stopping_) return;
      action = *pending_;
      pending_.reset();
    }
    execute(action);
    std::lock_guard lock(mutex_);
    busy_ = false;
  }
}

void DeepCapture::execute(CaptureAction action) {
  switch (action) {
    case CaptureAction::Arm: {
      const bool ok = runWpr(kStartArguments, kStartTimeoutMs);
      std::lock_guard lock(mutex_);
      if (ok) {
        consecutiveFailures_ = 0;
        writeSmallFile(markerPath_, "armed");
        logger::info("deep capture armed");
      } else {
        policy_.onArmFailed();
        if (++consecutiveFailures_ >= kMaxFailuresBeforeUnavailable) {
          available_ = false;
          logger::error("deep capture disabled after {} failed starts (change mode to retry)", consecutiveFailures_);
        }
      }
      break;
    }
    case CaptureAction::Save: {
      const std::wstring file = captureDirectory_ + L"\\hotspot-" + localTimeStamp() + L".etl";
      const bool ok = runWpr(L"-stop \"" + file + L"\" -skipPdbGen", kSaveTimeoutMs);
      if (!ok) runWpr(L"-cancel", kCancelTimeoutMs);
      DeleteFileW(markerPath_.c_str());
      if (ok) {
        logger::info("deep capture saved: {}", toUtf8(file));
        pruneCaptures();
        std::lock_guard lock(mutex_);
        lastFile_ = toUtf8(file);
      }
      break;
    }
    case CaptureAction::Disarm:
      runWpr(L"-cancel", kCancelTimeoutMs);
      DeleteFileW(markerPath_.c_str());
      logger::info("deep capture disarmed");
      break;
    case CaptureAction::None:
      break;
  }
}

bool DeepCapture::runWpr(const std::wstring& arguments, DWORD timeoutMs) {
  std::wstring commandLine = L"\"" + wprPath_ + L"\" " + arguments;
  STARTUPINFOW startup{sizeof(startup)};
  PROCESS_INFORMATION info{};
  if (!CreateProcessW(wprPath_.c_str(), commandLine.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr,
                      nullptr, &startup, &info)) {
    logger::error("wpr launch failed (error {})", GetLastError());
    return false;
  }
  UniqueHandle process(info.hProcess);
  UniqueHandle thread(info.hThread);
  if (WaitForSingleObject(process.get(), timeoutMs) != WAIT_OBJECT_0) {
    TerminateProcess(process.get(), 1);
    logger::error("wpr {} timed out", toUtf8(arguments));
    return false;
  }
  DWORD exitCode = 1;
  GetExitCodeProcess(process.get(), &exitCode);
  if (exitCode != 0) logger::warn("wpr {} exited with 0x{:08X}", toUtf8(arguments), exitCode);
  return exitCode == 0;
}

void DeepCapture::pruneCaptures() {
  std::vector<std::wstring> files;
  WIN32_FIND_DATAW data;
  HANDLE find = FindFirstFileW((captureDirectory_ + L"\\hotspot-*.etl").c_str(), &data);
  if (find == INVALID_HANDLE_VALUE) return;
  do {
    files.emplace_back(data.cFileName);
  } while (FindNextFileW(find, &data));
  FindClose(find);
  std::sort(files.begin(), files.end());  // timestamped names sort chronologically
  for (size_t i = 0; i + kMaxCaptureFiles < files.size(); ++i) {
    DeleteFileW((captureDirectory_ + L"\\" + files[i]).c_str());
  }
}

}  // namespace hs
