#include "monitor.h"

#include "protocol.h"

namespace hs {

namespace {
constexpr wchar_t kPipeName[] = L"\\\\.\\pipe\\Hotspot";
constexpr wchar_t kTrayExecutable[] = L"HotspotTray.exe";
constexpr uint32_t kRtCanaryPeriodMs = 10;
constexpr uint32_t kNormalCanaryPeriodMs = 20;
constexpr int64_t kTickMs = 1000;
constexpr size_t kTopDrivers = 5;
constexpr size_t kRecentIncidents = 50;
constexpr uint64_t kTrayCheckTicks = 10;
constexpr uint64_t kDriverRefreshTicks = 60;
constexpr LONGLONG kMaxIncidentLogBytes = 5 * 1024 * 1024;
// Self-governor: if hotspotd uses more than this share of one core for this
// many consecutive seconds, the expensive driver trace is paused.
constexpr double kSelfCpuBudgetPercent = 3.0;
constexpr int kOverBudgetTicksToPause = 30;
constexpr int64_t kGovernorPauseMs = 600'000;
constexpr double k100nsPerSecond = 1e7;
// Sample snapshots: the poor man's flight recorder that works without admin.
constexpr size_t kSnapshotSamples = 120;
constexpr size_t kMaxSnapshotFiles = 10;
constexpr int64_t kAutoSnapshotCooldownMs = 120'000;

uint64_t ownCpuTime100ns() {
  FILETIME creation, exit, kernel, user;
  if (!GetProcessTimes(GetCurrentProcess(), &creation, &exit, &kernel, &user)) return 0;
  auto toU64 = [](const FILETIME& f) { return (static_cast<uint64_t>(f.dwHighDateTime) << 32) | f.dwLowDateTime; };
  return toU64(kernel) + toU64(user);
}
}  // namespace

Monitor::Monitor(std::wstring dataDirectory, std::optional<TrayScope> trayScope)
    : dataDirectory_(std::move(dataDirectory)),
      rtCanary_("realtime", THREAD_PRIORITY_TIME_CRITICAL, kRtCanaryPeriodMs),
      normalCanary_("normal", THREAD_PRIORITY_NORMAL, kNormalCanaryPeriodMs),
      capture_(dataDirectory_),
      trayScope_(trayScope),
      pipe_(kPipeName, [this](const std::string& c) { handleCommand(c); }, [this] { return backlog(); }) {
  if (trayScope) {
    trayLauncher_ = std::make_unique<TrayLauncher>(executableDirectory() + L"\\" + kTrayExecutable, *trayScope);
  }
}

void Monitor::onSessionChange(DWORD eventType, DWORD sessionId) {
  if (trayLauncher_) trayLauncher_->onSessionChange(eventType, sessionId);
}

void Monitor::run(HANDLE stopEvent) {
  rtCanary_.start();
  normalCanary_.start();
  driverTrace_.start();
  capture_.start();
  pipe_.start();
  logger::info("monitor running");

  LARGE_INTEGER frequency, next;
  QueryPerformanceFrequency(&frequency);
  QueryPerformanceCounter(&next);
  const int64_t tickTicks = frequency.QuadPart * kTickMs / 1000;
  lastOwnCpu100ns_ = ownCpuTime100ns();
  lastGovernMs_ = GetTickCount64();

  for (;;) {
    if (stopRequested_) break;
    next.QuadPart += tickTicks;
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    if (now.QuadPart > next.QuadPart + tickTicks) next = now;  // resumed from sleep: don't burst
    const int64_t waitMs = std::max<int64_t>(0, (next.QuadPart - now.QuadPart) * 1000 / frequency.QuadPart);
    if (WaitForSingleObject(stopEvent, static_cast<DWORD>(waitMs)) != WAIT_TIMEOUT) break;
    try {
      tick();
    } catch (const std::exception& e) {
      logger::error("tick failed: {}", e.what());
    }
  }

  logger::info("monitor stopping");
  pipe_.stop();
  capture_.stop();
  driverTrace_.stop();
  normalCanary_.stop();
  rtCanary_.stop();
}

void Monitor::tick() {
  ++tickCount_;
  Sample sample;
  sample.unixMs = unixMillisNow();
  sampler_.collect(sample);
  sample.rtLatenessMs = rtCanary_.takeWorstLatenessMs();
  sample.normalLatenessMs = normalCanary_.takeWorstLatenessMs();
  sample.topDrivers = driverTrace_.drain(kTopDrivers);
  sample.driverTraceActive = driverTrace_.active();

  const Assessment assessment = assess(sample);
  capture_.tick(sample.unixMs, assessment.health, assessment.stall);
  CaptureStatus captureStatus = capture_.status();
  captureStatus.lastSnapshot = lastSnapshot_;
  const std::string line = sampleToJson(sample, assessment, captureStatus);
  {
    std::lock_guard lock(backlogMutex_);
    lastSampleLine_ = line;
  }
  pipe_.broadcast(line);
  recentSamples_.push_back(line);
  if (recentSamples_.size() > kSnapshotSamples) recentSamples_.pop_front();
  if (snapshotRequested_.exchange(false)) writeSnapshot("user request");

  if (auto incident = episodes_.onTick(sample.unixMs, sample, assessment)) recordIncident(*incident);

  governSelf();
  if (trayLauncher_ && tickCount_ % kTrayCheckTicks == 1) {
    trayLauncher_->tick();
    if (trayScope_ == TrayScope::OwnSession && trayLauncher_->userClosedTray()) {
      logger::info("tray closed by user; collector exiting");
      stopRequested_ = true;
    }
  }
  if (tickCount_ % kDriverRefreshTicks == 0) driverTrace_.refreshDrivers();
}

void Monitor::writeSnapshot(const char* reason) {
  const std::wstring directory = dataDirectory_ + L"\\captures";
  createDirectoryTree(directory);
  const std::wstring path = directory + L"\\hotspot-" + localTimeStamp() + L".jsonl";
  UniqueHandle file(CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
                                FILE_ATTRIBUTE_NORMAL, nullptr));
  if (!file) {
    logger::error("snapshot: cannot create {} (error {})", toUtf8(path), GetLastError());
    return;
  }
  std::string content;
  for (const std::string& line : recentSamples_) content.append(line).push_back('\n');
  DWORD written = 0;
  if (!WriteFile(file.get(), content.data(), static_cast<DWORD>(content.size()), &written, nullptr)) {
    logger::error("snapshot: write failed (error {})", GetLastError());
    return;
  }
  lastSnapshot_ = toUtf8(path);
  logger::info("snapshot ({}): {}", reason, lastSnapshot_);
  pruneOldestFiles(directory, L"hotspot-*.jsonl", kMaxSnapshotFiles);
}

void Monitor::governSelf() {
  const uint64_t cpu = ownCpuTime100ns();
  const uint64_t nowMs = GetTickCount64();
  const double elapsedSeconds = static_cast<double>(nowMs - lastGovernMs_) / 1000.0;
  lastGovernMs_ = nowMs;
  if (elapsedSeconds <= 0) return;
  const double percent = static_cast<double>(cpu - lastOwnCpu100ns_) * 100.0 / (elapsedSeconds * k100nsPerSecond);
  lastOwnCpu100ns_ = cpu;
  overBudgetTicks_ = percent > kSelfCpuBudgetPercent ? overBudgetTicks_ + 1 : 0;
  if (overBudgetTicks_ >= kOverBudgetTicksToPause && driverTrace_.active()) {
    driverTrace_.pauseFor(kGovernorPauseMs);
    overBudgetTicks_ = 0;
  }
}

void Monitor::handleCommand(const std::string& command) {
  if (command == "capture") {
    logger::info("command: capture");
    capture_.requestSave();
    snapshotRequested_ = true;
  } else if (command.starts_with("mode ")) {
    CaptureMode mode;
    if (parseCaptureMode(command.substr(5), mode)) capture_.setMode(mode);
  } else {
    logger::warn("unknown command ignored");
  }
}

void Monitor::recordIncident(const Incident& incident) {
  const std::string line = incidentToJson(incident);
  logger::info("incident: {}", incident.summary);
  {
    std::lock_guard lock(backlogMutex_);
    recentIncidents_.push_back(line);
    if (recentIncidents_.size() > kRecentIncidents) recentIncidents_.pop_front();
  }
  pipe_.broadcast(line);

  if (incident.stall && incident.endMs - lastAutoSnapshotMs_ >= kAutoSnapshotCooldownMs) {
    lastAutoSnapshotMs_ = incident.endMs;
    writeSnapshot("stall");
  }

  const std::wstring path = dataDirectory_ + L"\\incidents.jsonl";
  WIN32_FILE_ATTRIBUTE_DATA info;
  if (GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &info) &&
      ((static_cast<LONGLONG>(info.nFileSizeHigh) << 32) | info.nFileSizeLow) > kMaxIncidentLogBytes) {
    MoveFileExW(path.c_str(), (path + L".1").c_str(), MOVEFILE_REPLACE_EXISTING);
  }
  UniqueHandle file(CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ, nullptr, OPEN_ALWAYS,
                                FILE_ATTRIBUTE_NORMAL, nullptr));
  const std::string framed = line + "\n";
  DWORD written = 0;
  if (file) WriteFile(file.get(), framed.data(), static_cast<DWORD>(framed.size()), &written, nullptr);
}

std::vector<std::string> Monitor::backlog() {
  std::lock_guard lock(backlogMutex_);
  std::vector<std::string> lines(recentIncidents_.begin(), recentIncidents_.end());
  if (!lastSampleLine_.empty()) lines.push_back(lastSampleLine_);
  return lines;
}

}  // namespace hs
