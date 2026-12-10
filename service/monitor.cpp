#include "monitor.h"

#include <format>
#include <filesystem>
#include <fstream>
#include <utility>

#include "incident_history.h"
#include "protocol.h"

namespace hs {

namespace {
constexpr wchar_t kPipeName[] = L"\\\\.\\pipe\\Hotspot";
constexpr wchar_t kTrayExecutable[] = L"HotspotTray.exe";
constexpr uint32_t kRtCanaryPeriodMs = 10;
constexpr uint32_t kNormalCanaryPeriodMs = 20;
constexpr int64_t kTickMs = 1000;
// A tick that wakes or runs this late is logged with where the time went, so gaps in timelines can be explained.
constexpr int64_t kSlowTickMs = 300;
constexpr uint64_t kSlowTickLogIntervalMs = 60'000;
constexpr size_t kTopDrivers = 5;
constexpr size_t kRecentIncidents = 50;
constexpr uint64_t kTrayCheckTicks = 10;
constexpr uint64_t kDriverRefreshTicks = 60;
// One "alive" log line a minute, so the log shows roughly when the collector stopped if it is ended without warning.
constexpr uint64_t kHeartbeatTicks = 60;
constexpr LONGLONG kMaxIncidentLogBytes = 5 * 1024 * 1024;
// Self-governor: if hotspotd uses more than this share of one core for this
// many consecutive seconds, the expensive driver trace is paused.
constexpr double kSelfCpuBudgetPercent = 3.0;
constexpr int kOverBudgetTicksToPause = 30;
constexpr int64_t kGovernorPauseMs = 600'000;
constexpr double k100nsPerSecond = 1e7;
// Incident timelines: every incident saves the seconds around it so the tray can show what led up
// to it. Works without admin. The history must cover the longest incident plus the lead-in and
// the quiet seconds that close it.
constexpr size_t kHistorySamples = 120;
constexpr int64_t kTimelineLeadMs = 30'000;
constexpr int64_t kMarkLookbackMs = 60'000;
constexpr size_t kMaxTimelineFiles = 50;
static_assert(kHistorySamples * kTickMs >=
              limits::kIncidentMaxMs + kTimelineLeadMs + limits::kIncidentQuietSeconds * kTickMs);
static_assert(kHistorySamples * kTickMs >= kMarkLookbackMs);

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
      pipe_(kPipeName, [this](const std::string& c) { handleCommand(c); }, [this] { return backlog(); }),
      history_(kHistorySamples) {
  if (trayScope) {
    trayLauncher_ = std::make_unique<TrayLauncher>(executableDirectory() + L"\\" + kTrayExecutable, *trayScope);
  }
}

void Monitor::onSessionChange(DWORD eventType, DWORD sessionId) {
  if (trayLauncher_) trayLauncher_->onSessionChange(eventType, sessionId);
}

void Monitor::run(HANDLE stopEvent) {
  restoreIncidents();
  rtCanary_.start();
  normalCanary_.start();
  driverTrace_.start();
  capture_.start();
  pipe_.start();
  writer_.start();
  logger::info("monitor running");

  LARGE_INTEGER frequency, next;
  QueryPerformanceFrequency(&frequency);
  QueryPerformanceCounter(&next);
  const int64_t tickTicks = frequency.QuadPart * kTickMs / 1000;
  lastOwnCpu100ns_ = ownCpuTime100ns();
  lastGovernMs_ = GetTickCount64();
  uint64_t lastSlowTickLogMs = 0;
  uint64_t lastSevereTickLogMs = 0;

  for (;;) {
    if (stopRequested_) break;
    next.QuadPart += tickTicks;
    LARGE_INTEGER now;
    QueryPerformanceCounter(&now);
    if (now.QuadPart > next.QuadPart + tickTicks) {  // resumed from sleep, or this process was blocked: don't burst
      logger::warn("sampling paused {} ms (sleep, or the collector was blocked)", (now.QuadPart - next.QuadPart) * 1000 / frequency.QuadPart);
      next = now;
    }
    const int64_t waitMs = std::max<int64_t>(0, (next.QuadPart - now.QuadPart) * 1000 / frequency.QuadPart);
    if (WaitForSingleObject(stopEvent, static_cast<DWORD>(waitMs)) != WAIT_TIMEOUT) break;
    LARGE_INTEGER woke, done;
    QueryPerformanceCounter(&woke);
    try {
      tick();
    } catch (const std::exception& e) {
      logger::error("tick failed: {}", e.what());
    }
    QueryPerformanceCounter(&done);
    const int64_t lateMs = std::max<int64_t>(0, (woke.QuadPart - next.QuadPart) * 1000 / frequency.QuadPart);
    const int64_t tickMs = (done.QuadPart - woke.QuadPart) * 1000 / frequency.QuadPart;
    const uint64_t nowMs = GetTickCount64();
    uint64_t& lastLogMs = lateMs > kTickMs || tickMs > kTickMs ? lastSevereTickLogMs : lastSlowTickLogMs;
    if ((lateMs > kSlowTickMs || tickMs > kSlowTickMs) &&
        (lastLogMs == 0 || nowMs - lastLogMs >= kSlowTickLogIntervalMs)) {
      lastLogMs = nowMs;
      logger::warn("slow tick: woke {} ms late, ran {} ms (system sample {} ms)", lateMs, tickMs, lastCollectMs_);
    }
  }

  logger::info("monitor stopping");
  writer_.stop();
  pipe_.stop();
  capture_.stop();
  driverTrace_.stop();
  normalCanary_.stop();
  rtCanary_.stop();
}

void Monitor::restoreIncidents() {
  // Read the older rotated file first, before any pipe clients or tick writes can race restoration.
  for (const wchar_t* name : {L"incidents.jsonl.1", L"incidents.jsonl"}) {
    const std::filesystem::path path = std::filesystem::path(dataDirectory_) / name;
    std::error_code error;
    if (!std::filesystem::exists(path, error)) {
      if (error) logger::warn("history: cannot inspect {} ({})", toUtf8(path.wstring()), error.message());
      continue;
    }
    std::ifstream input(path, std::ios::binary);
    if (!input) {
      logger::warn("history: cannot read {}", toUtf8(path.wstring()));
      continue;
    }
    const size_t rejected = appendIncidentHistory(input, recentIncidents_, kRecentIncidents);
    if (rejected) logger::warn("history: skipped {} incomplete or invalid frames", rejected);
    if (input.bad()) logger::warn("history: read failed for {}", toUtf8(path.wstring()));
  }
}

void Monitor::tick() {
  ++tickCount_;
  Sample sample;
  sample.unixMs = unixMillisNow();
  const uint64_t collectStart = GetTickCount64();
  sampler_.collect(sample);
  lastCollectMs_ = static_cast<int64_t>(GetTickCount64() - collectStart);
  sample.rtLatenessMs = rtCanary_.takeWorstLatenessMs();
  sample.normalLatenessMs = normalCanary_.takeWorstLatenessMs();
  sample.topDrivers = driverTrace_.drain(kTopDrivers);
  sample.driverTraceActive = driverTrace_.active();

  const Assessment assessment = assess(sample);
  capture_.tick(sample.unixMs, assessment.health, assessment.stall);
  const CaptureStatus captureStatus = capture_.status();
  const std::string line = sampleToJson(sample, assessment, captureStatus);
  std::deque<Incident> freezes;
  bool clear = false;
  {
    std::lock_guard lock(backlogMutex_);
    lastSampleLine_ = line;
    freezes.swap(pendingFreezes_);
    clear = std::exchange(clearRequested_, false);
  }
  pipe_.broadcast(line);
  history_.add(sample, line, assessment);

  if (clear) writer_.post("clear", [this] { clearIncidents(); });
  for (const auto& freeze : freezes) recordIncident(freeze);
  if (auto incident = episodes_.onTick(sample.unixMs, sample, assessment)) recordIncident(*incident);
  if (markRequested_.exchange(false)) recordIncident(history_.markedIncident(sample.unixMs, kMarkLookbackMs));

  governSelf();
  if (trayLauncher_ && tickCount_ % kTrayCheckTicks == 1) {
    trayLauncher_->tick();
    if (trayScope_ == TrayScope::OwnSession && trayLauncher_->userClosedTray()) {
      logger::info("tray closed by user; collector exiting");
      stopRequested_ = true;
    }
  }
  if (tickCount_ % kDriverRefreshTicks == 0) driverTrace_.refreshDrivers();
  if (tickCount_ % kHeartbeatTicks == 0) logger::info("alive: {} samples taken", tickCount_);
}

std::string Monitor::writeTimeline(const Incident& incident, const std::string& timeline) {
  const std::wstring directory = dataDirectory_ + L"\\captures";
  createDirectoryTree(directory);
  // Zero-padded start/end times keep names unique and in chronological (= pruning) order.
  const std::wstring suffix = incident.freeze == "app" ? L"-app" : incident.freeze == "mouse" ? L"-mouse" : L"";
  const std::wstring path =
      std::format(L"{}\\incident-{:013}-{:013}{}.jsonl", directory, incident.startMs, incident.endMs, suffix);
  UniqueHandle file(CreateFileW(path.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_ALWAYS,
                                FILE_ATTRIBUTE_NORMAL, nullptr));
  if (!file) {
    logger::error("timeline: cannot create {} (error {})", toUtf8(path), GetLastError());
    return {};
  }
  DWORD written = 0;
  if (!WriteFile(file.get(), timeline.data(), static_cast<DWORD>(timeline.size()), &written, nullptr) ||
      written != timeline.size()) {
    logger::error("timeline: write failed (error {})", GetLastError());
    return {};
  }
  pruneOldestFiles(directory, L"incident-*.jsonl", kMaxTimelineFiles);
  return toUtf8(path);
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
    markRequested_ = true;
  } else if (command == "clear") {
    logger::info("command: clear");
    std::lock_guard lock(backlogMutex_);
    pendingFreezes_.clear();
    clearRequested_ = true;
  } else if (command.starts_with("mode ")) {
    CaptureMode mode;
    if (parseCaptureMode(command.substr(5), mode)) capture_.setMode(mode);
  } else if (command.starts_with("freeze ")) {
    auto incident = readFreezeCommand(command, unixMillisNow());
    if (!incident) {
      logger::warn("invalid tray freeze report ignored");
      return;
    }
    bool dropped = false;
    {
      std::lock_guard lock(backlogMutex_);
      if (pendingFreezes_.size() >= kRecentIncidents) {
        pendingFreezes_.pop_front();
        dropped = true;
      }
      pendingFreezes_.push_back(std::move(*incident));
    }
    if (dropped) logger::warn("freeze queue full; dropped oldest unsaved report");
  } else {
    logger::warn("unknown command ignored");
  }
}

void Monitor::recordIncident(const Incident& incident) {
  std::string timeline = incident.freeze.empty() ? history_.linesForIncident(incident, kTimelineLeadMs)
                                                 : history_.linesSince(incident.startMs - kTimelineLeadMs, incident.endMs + kTickMs);
  writer_.post("incident save", [this, incident, timeline = std::move(timeline)] { saveIncident(incident, timeline); });
}

void Monitor::saveIncident(const Incident& incident, const std::string& timeline) {
  const std::string line = incidentToJson(incident, timeline.empty() && !incident.freeze.empty() ? "" : writeTimeline(incident, timeline));
  logger::info("incident: {}", incident.summary);
  {
    std::lock_guard lock(backlogMutex_);
    recentIncidents_.push_back(line);
    if (recentIncidents_.size() > kRecentIncidents) recentIncidents_.pop_front();
  }
  pipe_.broadcast(line);

  const std::wstring path = dataDirectory_ + L"\\incidents.jsonl";
  WIN32_FILE_ATTRIBUTE_DATA info;
  if (GetFileAttributesExW(path.c_str(), GetFileExInfoStandard, &info) &&
      ((static_cast<LONGLONG>(info.nFileSizeHigh) << 32) | info.nFileSizeLow) > kMaxIncidentLogBytes &&
      !MoveFileExW(path.c_str(), (path + L".1").c_str(), MOVEFILE_REPLACE_EXISTING)) {
    // Appending anyway would let the file grow without limit; the next incident retries the rotation.
    const DWORD error = GetLastError();
    logger::error("incident log: cannot rotate {} (error {}); incident not appended", toUtf8(path), error);
    return;
  }
  UniqueHandle file(CreateFileW(path.c_str(), FILE_APPEND_DATA, FILE_SHARE_READ, nullptr, OPEN_ALWAYS,
                                FILE_ATTRIBUTE_NORMAL, nullptr));
  const std::string framed = line + "\n";
  DWORD written = 0;
  if (!file || !WriteFile(file.get(), framed.data(), static_cast<DWORD>(framed.size()), &written, nullptr) ||
      written != framed.size()) {
    const DWORD error = GetLastError();
    logger::error("incident log: cannot append to {} (error {})", toUtf8(path), error);
  }
}

void Monitor::clearIncidents() {
  {
    std::lock_guard lock(backlogMutex_);
    recentIncidents_.clear();
  }
  for (const wchar_t* name : {L"incidents.jsonl", L"incidents.jsonl.1"}) {
    const std::wstring path = dataDirectory_ + L"\\" + name;
    if (DeleteFileW(path.c_str())) continue;
    const DWORD error = GetLastError();
    if (error != ERROR_FILE_NOT_FOUND) logger::warn("clear: cannot delete {} (error {})", toUtf8(path), error);
  }
  pruneOldestFiles(dataDirectory_ + L"\\captures", L"incident-*.jsonl", 0);
  pipe_.broadcast(R"({"type":"cleared"})");
}

std::vector<std::string> Monitor::backlog() {
  std::lock_guard lock(backlogMutex_);
  std::vector<std::string> lines(recentIncidents_.begin(), recentIncidents_.end());
  if (!lastSampleLine_.empty()) lines.push_back(lastSampleLine_);
  return lines;
}

}  // namespace hs
