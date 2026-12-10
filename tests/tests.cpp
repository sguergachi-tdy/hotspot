// Unit tests for hotspotd's pure logic. Exit code 0 = all passed.

#include <algorithm>
#include <atomic>
#include <cstdio>
#include <future>
#include <optional>
#include <string>
#include <sstream>

#include "../service/analyzer.h"
#include "../service/background_writer.h"
#include "../service/capture_policy.h"
#include "../service/counters.h"
#include "../service/driver_trace.h"
#include "../service/json.h"
#include "../service/incident_history.h"
#include "../service/metrics.h"
#include "../service/model.h"
#include "../service/protocol.h"
#include "../service/sampler.h"
#include "../service/timeline.h"

namespace {

int g_failures = 0;
int g_checks = 0;

#define CHECK(condition)                                                  \
  do {                                                                    \
    ++g_checks;                                                           \
    if (!(condition)) {                                                   \
      ++g_failures;                                                       \
      std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #condition); \
    }                                                                     \
  } while (0)

using namespace hs;

void testJson() {
  JsonWriter w;
  w.beginObject().field("a", 1).field("s", "q\"\\\n").key("arr").beginArray().value(1.5).value(true).endArray().endObject();
  CHECK(w.str() == "{\"a\":1,\"s\":\"q\\\"\\\\\\u000a\",\"arr\":[1.50,true]}");

  JsonWriter empty;
  empty.beginObject().key("x").beginArray().endArray().key("o").beginObject().endObject().endObject();
  CHECK(empty.str() == R"({"x":[],"o":{}})");
}

/// Verifies bounded replay across rotated logs, including interrupted writes.
void testIncidentHistory() {
  const std::string first = R"({"type":"incident","start":1})";
  const std::string second = R"({"type":"incident","start":2})";
  const std::string third = R"({"type":"incident","start":3})";
  std::deque<std::string> history;
  std::istringstream older(first + "\r\n\n" + second + "\n");
  CHECK(appendIncidentHistory(older, history, 2) == 0);
  CHECK(history.size() == 2 && history.front() == first && history.back() == second);
  std::istringstream newer(third + "\n{\"type\":\"incident\",\"start\":4");
  CHECK(appendIncidentHistory(newer, history, 2) == 1);
  CHECK(history.size() == 2 && history.front() == second && history.back() == third);
  std::istringstream invalid("not json\n{\"type\":\"sample\",\"time\":0}\n" + first);
  CHECK(appendIncidentHistory(invalid, history, 2) == 3);
  CHECK(history.size() == 2 && history.back() == third);
  std::istringstream noRetention(first + "\n");
  CHECK(appendIncidentHistory(noRetention, history, 0) == 0 && history.empty());
}

/// Freeze reports retain sub-second boundaries and cannot add invalid lines to history.
void testFreezeReports() {
  const auto app = readFreezeCommand("freeze app 1000 1350 Test App\tUI thread waited for a lock.", 1400);
  CHECK(app && app->freeze == "app" && app->endMs - app->startMs == 350 && !app->marked);
  CHECK(app && app->findings.front().culprit == "Test App" && app->findings.front().detail == "UI thread waited for a lock.");
  const std::string json = app ? incidentToJson(*app, "timeline") : "";
  CHECK(json.find("\"freeze\":\"app\"") != std::string::npos && json.find("\"start\":1000,\"end\":1350") != std::string::npos);
  const auto mouse = readFreezeCommand("freeze mouse 1000 1350 Mouse\tCause not identified.", 1400);
  CHECK(mouse && mouse->findings.front().category == "mouse-freeze");
  CHECK(!readFreezeCommand("freeze other 1000 1350 Mouse\ttext", 1400));
  CHECK(!readFreezeCommand("freeze app 1350 1000 App\ttext", 1400));
  CHECK(!readFreezeCommand("freeze app 1000 1000 App\ttext", 1400));
  CHECK(!readFreezeCommand("freeze app 1000 8000 App\ttext", 1400));
  CHECK(!readFreezeCommand("freeze app 1000 1350 App\twrong\nline", 1400));
  CHECK(!readFreezeCommand("freeze app 1000 1350 App\t\xFF", 1400));
}

void testMetrics() {
  CHECK(ratePerSecond(150, 100, 0.5) == 100);
  CHECK(ratePerSecond(10, 100, 1) == 0);  // counter reset
  CHECK(percentOf(5, 0) == 0);
  CHECK(percentOf(200, 100) == 100);

  // Two cores over 1 s (1e7 ticks each). Core 0: 50% busy with 20% DPC; core 1 idle.
  std::vector<ProcessorTimes> a(2), b(2);
  b[0] = {5'000'000, 7'000'000, 3'000'000, 2'000'000, 0};
  b[1] = {10'000'000, 10'000'000, 0, 0, 0};
  const CpuBreakdown cpu = computeCpu(a, b);
  CHECK(cpu.busyPercent == 25);
  CHECK(cpu.dpcPercent == 10);
  CHECK(cpu.maxCoreInterruptPercent == 20);
  CHECK(cpu.maxCoreBusyPercent == 50);
  CHECK(computeCpu({}, b).maxCoreBusyPercent == -1);
  CHECK(computeCpu(b, b).maxCoreBusyPercent == -1);
  CHECK(computeCpu(b, a).maxCoreBusyPercent == -1);
  CHECK(computeCpu({}, b).busyPercent == 0);
  CHECK(cpu.performanceCoreBusyPercent == -1 && cpu.efficiencyCoreBusyPercent == -1);

  // Hybrid CPU: core 0 is a performance core (class 1), core 1 an efficiency core (class 0).
  const CpuBreakdown hybrid = computeCpu(a, b, {1, 0});
  CHECK(hybrid.performanceCoreBusyPercent == 50 && hybrid.efficiencyCoreBusyPercent == 0);
  CHECK(computeCpu(a, b, {0, 0}).performanceCoreBusyPercent == -1);  // one core type: not hybrid
  CHECK(computeCpu(a, b, {1}).efficiencyCoreBusyPercent == -1);      // class list does not match the cores
  CHECK(std::string(powerModeName(1)) == "best-efficiency" && std::string(powerModeName(-1)).empty() &&
        std::string(powerModeName(7)).empty());
}

void testDriverTable() {
  DriverTable t;
  t.assign({{0x3000, "c.sys"}, {0x1000, "a.sys"}, {0, "zero.sys"}, {0x2000, "b.sys"}});
  CHECK(t.size() == 3);
  CHECK(t.find(0x500) == DriverTable::kNotFound);
  CHECK(t.name(t.find(0x1000)) == "a.sys");
  CHECK(t.name(t.find(0x2fff)) == "b.sys");
  CHECK(t.name(t.find(0x3500)) == "c.sys");
  CHECK(t.find(0x3000 + 0x8000000) == DriverTable::kNotFound);  // beyond any plausible module
}

void testAnalyzer() {
  Sample calm;
  calm.diskLatencyMs = 1;
  calm.diskQueueDepth = 0;
  Assessment ok = assess(calm);
  CHECK(ok.health == Health::Good);
  CHECK(!ok.stall);
  CHECK(ok.summary == "OK");
  CHECK(calm.hardFaultsPerSec == -1);
  CHECK(sampleToJson(calm, ok, {}).find("\"hardFaults\":-1.00") != std::string::npos);

  Sample busy = calm;
  busy.cpuPercent = 97;
  busy.topCpu.push_back({42, "hog.exe", 80, 0, 0, 0, 133000000000000000});
  Assessment cpu = assess(busy);
  CHECK(cpu.health == Health::Bad);
  CHECK(!cpu.findings.empty() && cpu.findings[0].culprit == "hog.exe");
  // The blamed instance travels with the finding, so the tray can act on exactly that process and never on a reused PID.
  CHECK(cpu.findings[0].pid == 42 && cpu.findings[0].createTime == 133000000000000000);
  Sample unranked = calm;
  unranked.cpuPercent = 97;
  Assessment anonymous = assess(unranked);
  CHECK(!anonymous.findings.empty() && anonymous.findings[0].culprit == "system" && anonymous.findings[0].pid == 0);

  Sample driver = calm;
  driver.topDrivers.push_back({"ndis.sys", 20, 0, 5, 100});
  driver.rtLatenessMs = 20;
  Assessment drv = assess(driver);
  CHECK(drv.stall);
  CHECK(drv.findings[0].category == "driver" && drv.findings[0].culprit == "ndis.sys");
  CHECK(drv.findings[0].pid == 0);

  Sample mystery = calm;
  mystery.normalLatenessMs = 150;
  Assessment unknown = assess(mystery);
  CHECK(unknown.stall);
  CHECK(unknown.findings[0].category == "stall");

  Sample unknownDisk;  // -1 = not measured: must not raise a disk finding
  CHECK(assess(unknownDisk).health == Health::Good);

  const auto detail = [](const Sample& s, const std::string& category) {
    for (const Finding& f : assess(s).findings)
      if (f.category == category) return f.detail;
    return std::string();
  };
  busy.topCpu[0].cpuPercent = 8;
  CHECK(detail(busy, "cpu") == "CPU is 97% busy. This process uses 8%.");
  CHECK(detail(unranked, "cpu").find("Top process not identified.") != std::string::npos);
  Sample memory = calm;
  memory.memoryLoadPercent = 92;
  memory.availableMb = 2505;
  CHECK(detail(memory, "memory") == "RAM is 92% full (2505 MB free). Largest commit: not identified.");
  constexpr uint64_t bytesPerMb = 1024 * 1024;
  memory.topMemory.push_back({42, "hog.exe", 0, 0, 0, 2000 * bytesPerMb});
  CHECK(detail(memory, "memory") == "RAM is 92% full (2505 MB free). Largest commit: hog.exe 2000 MB.");
  Sample unrankedDisk = calm;
  unrankedDisk.diskLatencyMs = 100;
  CHECK(detail(unrankedDisk, "disk").find("Top process I/O: not identified.") != std::string::npos);
  Sample attributedDisk = unrankedDisk;
  attributedDisk.topIo.push_back({42, "copy.exe", 0, 0, 500, 0, 133000000000000000, 0, -1, 37.5,
                                  1.5 * 1024 * 1024, 0.3 * 1024 * 1024});
  const Assessment storage = assess(attributedDisk);
  const auto diskFinding = std::find_if(storage.findings.begin(), storage.findings.end(),
                                        [](const Finding& f) { return f.category == "disk"; });
  CHECK(diskFinding != storage.findings.end() && diskFinding->culprit == "copy.exe" &&
        diskFinding->processIoSharePercent == 37.5);
  CHECK(diskFinding != storage.findings.end() && diskFinding->detail.find("read 1.5 MB/s, write 0.3 MB/s") != std::string::npos);
  CHECK(diskFinding != storage.findings.end() &&
        sampleToJson(attributedDisk, storage, {}).find("\"processIoSharePercent\":37.50") != std::string::npos);
  Sample paged = calm;
  paged.hardFaultsPerSec = 2300;
  paged.topHardFaults.push_back({42, "hog.exe", 0, 1000});
  CHECK(detail(paged, "memory").find("Hard page faults: 2300/s.") != std::string::npos);
}

void testEpisodes() {
  EpisodeTracker tracker;
  Sample calm;
  Sample stalled;
  stalled.rtLatenessMs = 30;
  const Assessment good = assess(calm);
  const Assessment bad = assess(stalled);

  CHECK(!tracker.onTick(1000, calm, good));
  CHECK(!tracker.onTick(2000, stalled, bad));
  CHECK(!tracker.onTick(3000, stalled, bad));
  CHECK(!tracker.onTick(4000, calm, good));
  CHECK(!tracker.onTick(5000, calm, good));
  auto incident = tracker.onTick(6000, calm, good);
  CHECK(incident.has_value());
  if (incident) {
    CHECK(incident->startMs == 2000 && incident->endMs == 3000);
    CHECK(incident->stall);
    CHECK(incident->peakRtLatenessMs == 30);
  }

  EpisodeTracker longRunning;
  std::optional<Incident> split;
  for (int64_t t = 0; t <= limits::kIncidentMaxMs + 1000 && !split; t += 1000) split = longRunning.onTick(t, stalled, bad);
  CHECK(split.has_value());
}

void testCapturePolicy() {
  using namespace capture_limits;
  CapturePolicy p;
  int64_t t = 0;
  CHECK(p.onTick(t += 1000, Health::Good, false, false) == CaptureAction::None);
  CHECK(p.onTick(t += 1000, Health::Warn, false, false) == CaptureAction::None);
  CHECK(p.onTick(t += 1000, Health::Warn, false, false) == CaptureAction::None);
  CHECK(p.onTick(t += 1000, Health::Warn, false, false) == CaptureAction::Arm);
  CHECK(p.armed());
  // Stall too soon after arming: buffer not filled yet.
  CHECK(p.onTick(t += 1000, Health::Bad, true, false) == CaptureAction::None);
  t += kMinArmedBeforeSaveMs;
  CHECK(p.onTick(t, Health::Bad, true, false) == CaptureAction::Save);
  CHECK(!p.armed());
  CHECK(p.onTick(t += 1000, Health::Bad, true, false) == CaptureAction::Arm);
  // Cooldown blocks an immediate second automatic save...
  CHECK(p.onTick(t += kMinArmedBeforeSaveMs, Health::Bad, true, false) == CaptureAction::None);
  // ...but a user request after the shorter cooldown saves.
  CHECK(p.onTick(t += kUserSaveCooldownMs, Health::Good, false, true) == CaptureAction::Save);
  CHECK(p.onTick(t += 1000, Health::Good, false, true) == CaptureAction::Arm);
  // Quiet long enough: disarm.
  CHECK(p.onTick(t += kDisarmAfterQuietMs, Health::Good, false, false) == CaptureAction::Disarm);

  CapturePolicy off;
  off.setMode(CaptureMode::Off);
  CHECK(off.onTick(1000, Health::Bad, true, true) == CaptureAction::None);

  CapturePolicy always;
  always.setMode(CaptureMode::Always);
  CHECK(always.onTick(1000, Health::Good, false, false) == CaptureAction::Arm);
  CHECK(always.onTick(1000 + kDisarmAfterQuietMs * 2, Health::Good, false, false) == CaptureAction::None);
  always.setMode(CaptureMode::Off);
  CHECK(always.onTick(1000 + kDisarmAfterQuietMs * 3, Health::Good, false, false) == CaptureAction::Disarm);

  CaptureMode mode;
  CHECK(parseCaptureMode("always", mode) && mode == CaptureMode::Always);
  CHECK(!parseCaptureMode("bogus", mode));
}

void testSampleHistory() {
  constexpr size_t kCapacity = 3;
  SampleHistory history(kCapacity);
  Sample calm;
  Sample stalled;
  stalled.rtLatenessMs = 30;
  for (int64_t t = 1000; t <= 4000; t += 1000) {
    Sample s = t == 3000 ? stalled : calm;
    s.unixMs = t;
    history.add(s, std::to_string(t), assess(s));
  }
  // Capacity drops the oldest second; lines are filtered by time and newline-terminated.
  CHECK(history.linesSince(0) == "2000\n3000\n4000\n");
  CHECK(history.linesSince(3000) == "3000\n4000\n");
  CHECK(history.linesSince(2000, 3000) == "2000\n3000\n");
  CHECK(history.linesSince(0, 1000).empty());

  Incident automatic;
  automatic.startMs = 3000;
  CHECK(history.linesForIncident(automatic, 1000) == "2000\n3000\n4000\n");

  const Incident marked = history.markedIncident(4000, 2000);
  CHECK(marked.marked);
  CHECK(marked.startMs == 2000 && marked.endMs == 4000);
  CHECK(marked.stall && marked.worst == Health::Bad);
  CHECK(marked.peakRtLatenessMs == 30);
  CHECK(!marked.findings.empty());
  CHECK(marked.summary.starts_with("You marked lag: ") && marked.summary.find("unknown") != std::string::npos);

  // A calm window still yields a marked incident, saying nothing was found.
  const Incident quiet = history.markedIncident(4000, 0);
  CHECK(quiet.startMs == 4000 && quiet.worst == Health::Good && quiet.findings.empty());
  CHECK(quiet.summary == "You marked lag: nothing measured looked wrong");

  SampleHistory withLeadIn(4);
  for (int64_t t = 1000; t <= 4000; t += 1000) withLeadIn.add(Sample{.unixMs = t}, std::to_string(t), {});
  Incident markedWindow;
  markedWindow.marked = true;
  markedWindow.startMs = 2000;
  Incident automaticWindow;
  automaticWindow.startMs = 3000;
  CHECK(withLeadIn.linesForIncident(markedWindow, 1000) == "2000\n3000\n4000\n");
  CHECK(withLeadIn.linesForIncident(automaticWindow, 1000) == "2000\n3000\n4000\n");
}

// A stalled job must not block the poster (the sampling thread); jobs still run in order.
void testBackgroundWriter() {
  BackgroundWriter writer;
  std::string order;
  writer.post("inline", [&] { order += "i"; });
  CHECK(order == "i");  // not started: runs on the caller

  writer.start();
  std::promise<void> release;
  std::shared_future<void> released = release.get_future().share();
  std::atomic<bool> stalled{false};
  writer.post("stall", [&, released] { stalled = true; released.wait(); order += "a"; });
  writer.post("next", [&] { order += "b"; });
  CHECK(order == "i");  // both posts returned while the first job is still stuck
  release.set_value();
  writer.stop();
  CHECK(stalled && order == "iab");

  // A disk that never recovers: jobs beyond the cap are dropped instead of piling up.
  BackgroundWriter stuck;
  stuck.start();
  std::promise<void> unstick;
  std::shared_future<void> unstuck = unstick.get_future().share();
  std::atomic<bool> blocking{false};
  CHECK(stuck.post("block", [&, unstuck] { blocking = true; unstuck.wait(); }));
  while (!blocking) std::this_thread::yield();
  std::atomic<size_t> ran{0};
  size_t accepted = 0;
  for (size_t i = 0; i < BackgroundWriter::kMaxQueuedJobs + 5; ++i) accepted += stuck.post("queued", [&] { ++ran; }) ? 1 : 0;
  CHECK(accepted == BackgroundWriter::kMaxQueuedJobs);
  unstick.set_value();
  stuck.stop();
  CHECK(ran == BackgroundWriter::kMaxQueuedJobs);
}

// The real sampler eventually supplies process details without requiring an active collector.
void testSystemSampler() {
  constexpr int kAttempts = 20;
  constexpr DWORD kTickMs = 1000;
  SystemSampler sampler;
  bool sawProcesses = false;
  bool sawResidentMemory = false;
  for (int i = 0; i < kAttempts && !sawProcesses; ++i) {
    Sample sample;
    sampler.collect(sample);
    sawProcesses = !sample.topMemory.empty();
    sawResidentMemory = std::any_of(sample.topMemory.begin(), sample.topMemory.end(),
                                    [](const ProcessStat& p) { return p.privateWorkingSetBytes > 0; });
    if (!sawProcesses) Sleep(kTickMs);
  }
  CHECK(sawProcesses);
  CHECK(sawResidentMemory);
  // The CPU clock counter is present on every supported Windows; it needs two collections to form a rate.
  Sample clocked;
  sampler.collect(clocked);
  CHECK(clocked.cpuPerformancePercent > 0);
}

void testGpuCounters() {
  GpuEngineUse use;
  CHECK(parseGpuInstance(L"pid_42188_luid_0x00000000_0x000215ED_phys_0_eng_0_engtype_3D", 23.5, use));
  CHECK(use.pid == 42188 && use.engine == L"luid_0x00000000_0x000215ED_phys_0_eng_0" && use.type == L"3D" && use.percent == 23.5);
  CHECK(!parseGpuInstance(L"luid_0x0_phys_0_eng_0_engtype_3D", 1, use));
  CHECK(!parseGpuInstance(L"pid__luid_0x0_engtype_3D", 1, use));
  CHECK(!parseGpuInstance(L"pid_1_luid_0x0_eng_0", 1, use));
  CHECK(!parseGpuInstance(L"pid_1_luid_0x0_eng_0_engtype_", 1, use));
  CHECK(!parseGpuInstance(L"pid_99999999999_luid_0x0_eng_0_engtype_3D", 1, use));

  // Task Manager's rules: an engine's load is the sum over processes. Processes are ranked by their share of that
  // busiest engine, so process 10's 70% video decode does not outrank its 40% of the 3D engine being reported.
  const std::vector<GpuEngineUse> uses = {
      {10, L"luid_a_eng_0", L"3D", 40}, {11, L"luid_a_eng_0", L"3D", 50},
      {10, L"luid_a_eng_3", L"VideoDecode", 70}, {12, L"luid_a_eng_0", L"3D", 0},
      {11, L"luid_a_eng_0", L"3D", 30},  // a second instance for the same process and engine adds up
      {13, L"luid_b_eng_0", L"3D", 60},  // the same engine index on another adapter is a different engine
  };
  const GpuSummary gpu = summarizeGpu(uses, 3);
  CHECK(gpu.busiestPercent == 100 && gpu.busiestType == "3D");  // 120 capped
  CHECK(gpu.topProcesses.size() == 2);
  CHECK((gpu.topProcesses[0] == std::pair<uint32_t, double>(11, 80)));
  CHECK((gpu.topProcesses[1] == std::pair<uint32_t, double>(10, 40)));
  const GpuSummary idle = summarizeGpu({{10, L"luid_a_eng_0", L"3D", 0}}, 5, L"luid_a");
  CHECK(idle.busiestPercent == 0 && idle.busiestType.empty() && idle.topProcesses.empty() && idle.memoryAdapterBusy == 0);

  const std::vector<GpuEngineUse> multipleAdapters = {
      {10, L"luid_a_eng_0", L"3D", 95},
      {20, L"luid_B_eng_0", L"3D", 18}, {21, L"luid_B_eng_0", L"3D", 12},
      {20, L"luid_B_eng_1", L"Copy", 10},
  };
  const GpuSummary memory = summarizeGpu(multipleAdapters, 2, L"luid_b");
  CHECK(memory.busiestPercent == 95 && memory.memoryAdapterBusy == 30);
  CHECK(summarizeGpu(multipleAdapters, 2, L"luid_c").memoryAdapterBusy == -1);
}

void testGpuAndClockFindings() {
  const auto has = [](const Assessment& a, const std::string& category) {
    return std::any_of(a.findings.begin(), a.findings.end(), [&](const Finding& f) { return f.category == category; });
  };
  Sample busyGpu;
  busyGpu.gpuPercent = 99;
  busyGpu.gpuEngine = "3d";
  busyGpu.topGpu.push_back({7, "game.exe", 0, 0, 0, 0, 133000000000000000, 97});
  busyGpu.cpuPerformancePercent = 30;
  // Without measured lag a busy GPU or slow clock is normal and must not raise anything.
  CHECK(assess(busyGpu).health == Health::Good);
  Sample lagged = busyGpu;
  lagged.normalLatenessMs = 150;
  const Assessment a = assess(lagged);
  CHECK(has(a, "gpu") && has(a, "power") && !has(a, "stall"));
  const auto gpu = std::find_if(a.findings.begin(), a.findings.end(), [](const Finding& f) { return f.category == "gpu"; });
  CHECK(gpu->culprit == "game.exe" && gpu->pid == 7 && gpu->severity == Health::Warn);
  CHECK(gpu->detail == "GPU is 99% busy (3d engine). This process uses 97%.");
  Sample unmeasured;
  unmeasured.normalLatenessMs = 150;  // -1 GPU and clock: the stall stays unexplained
  CHECK(has(assess(unmeasured), "stall") && !has(assess(unmeasured), "gpu") && !has(assess(unmeasured), "power"));

  const std::string json = sampleToJson(lagged, a, {});
  CHECK(json.find("\"gpu\":99.00") != std::string::npos && json.find("\"gpuEngine\":\"3d\"") != std::string::npos);
  CHECK(json.find("\"cpuPerformance\":30.00") != std::string::npos);
  CHECK(json.find("\"topGpu\":[{\"pid\":7,\"name\":\"game.exe\"") != std::string::npos);
  Sample memoryUser;
  memoryUser.topMemory.push_back({99, "memory-user.exe", 0, 0, 0, 123, 456, 0, 78});
  const std::string memoryJson = sampleToJson(memoryUser, assess(memoryUser), {});
  CHECK(memoryJson.find("\"privateBytes\":123,\"created\":456,\"gpu\":0.00,\"privateWorkingSetBytes\":78") != std::string::npos);
}

/// New evidence requires measured lag; unavailable counters and idle power saving must not fabricate a thermal cause.
void testContentionFindings() {
  const auto has = [](const Sample& s, const char* category) {
    const Assessment a = assess(s);
    return std::any_of(a.findings.begin(), a.findings.end(),
                       [&](const Finding& f) { return f.category == category; });
  };
  Sample s;
  s.cpuPercent = 40;
  s.cpuPerformanceLimitPercent = 60;
  s.maxCoreCpuPercent = limits::kCoreBusyWarnPercent;
  s.logicalProcessors = 8;
  s.processorQueueLength = 9;
  CHECK(assess(s).health == Health::Good);
  s.normalLatenessMs = limits::kNormalLateWarnMs;
  CHECK(has(s, "cpu-limit") && has(s, "cpu-core") && has(s, "cpu-queue"));
  const Assessment restricted = assess(s);
  for (const Finding& f : restricted.findings) CHECK(f.pid == 0 && f.createTime == 0);
  const auto restriction = std::find_if(restricted.findings.begin(), restricted.findings.end(),
                                      [](const Finding& f) { return f.category == "cpu-limit"; });
  CHECK(restriction != restricted.findings.end() && restriction->detail.find("Heat is not confirmed.") != std::string::npos);
  CHECK(sampleToJson(s, restricted, {}).find("\"cpuPerformanceLimit\":60.00") != std::string::npos);
  CHECK(sampleToJson(s, restricted, {}).find("\"processorQueue\":9.00") != std::string::npos);
  CHECK(sampleToJson(s, restricted, {}).find("\"maxCoreCpu\":95.00") != std::string::npos);
  CHECK(sampleToJson(s, restricted, {}).find("\"logicalProcessors\":8") != std::string::npos);
  s.cpuPerformanceLimitPercent = 100;
  s.cpuLimitFlags = 1;  // Opaque flags alone cannot establish a particular restriction or thermal cause.
  CHECK(!has(s, "cpu-limit"));
  s.cpuPerformanceLimitPercent = -1;
  CHECK(!has(s, "cpu-limit"));
  s.cpuPercent = limits::kCpuWarnPercent;
  CHECK(!has(s, "cpu-core"));  // Total CPU pressure already explains this case.
  s.cpuPercent = 40;
  s.maxCoreCpuPercent = limits::kCoreBusyWarnPercent - 1;
  CHECK(!has(s, "cpu-core"));
  s.processorQueueLength = 8;
  CHECK(!has(s, "cpu-queue"));
  s.logicalProcessors = 0;
  s.processorQueueLength = 100;
  CHECK(!has(s, "cpu-queue"));
  s.processorQueueLength = -1;
  s.logicalProcessors = 8;
  CHECK(!has(s, "cpu-queue"));
  s.pagesInputPerSec = limits::kPagingTrafficWarnPerSec;
  s.pagesOutputPerSec = 0;
  CHECK(!has(s, "paging"));  // File reads without pressure are not evidence of memory exhaustion.
  s.memoryLoadPercent = limits::kMemoryWarnPercent;
  CHECK(has(s, "paging"));
  s.normalLatenessMs = 0;
  CHECK(!has(s, "paging"));
  s.rtLatenessMs = limits::kRtLateWarnMs;
  s.memoryLoadPercent = 50;
  s.commitPercent = limits::kCommitWarnPercent;
  s.pagesInputPerSec = -1;
  s.pagesOutputPerSec = limits::kPagingTrafficWarnPerSec;
  CHECK(has(s, "paging"));  // Write pressure is still usable when reads are unavailable.
  const std::string json = sampleToJson(s, assess(s), {});
  CHECK(json.find("\"pagesInput\":-1.00") != std::string::npos && json.find("\"pagesOutput\":1000.00") != std::string::npos);
  CHECK(json.find("\"cpuLimitFlags\":1.00") != std::string::npos);
  s.pagesOutputPerSec = limits::kPagingTrafficWarnPerSec - 1;
  CHECK(!has(s, "paging"));
}

/// Power mode and core type are clues only while lag is measured; a fast mode or a non-hybrid CPU adds nothing.
void testPowerClues() {
  const auto find = [](const Sample& s, const char* category) -> std::optional<Finding> {
    const Assessment a = assess(s);
    const auto f = std::find_if(a.findings.begin(), a.findings.end(), [&](const Finding& x) { return x.category == category; });
    return f == a.findings.end() ? std::nullopt : std::optional<Finding>(*f);
  };
  Sample s;
  s.powerMode = "best-efficiency";
  s.efficiencyCoreBusyPercent = limits::kEfficiencyCoresBusyWarnPercent;
  s.performanceCoreBusyPercent = 20;
  CHECK(!find(s, "power-mode") && !find(s, "core-type"));
  s.normalLatenessMs = limits::kNormalLateWarnMs;
  const auto mode = find(s, "power-mode");
  CHECK(mode && mode->severity == Health::Warn && mode->detail.find("Best power efficiency") != std::string::npos);
  const auto cores = find(s, "core-type");
  CHECK(cores && cores->detail == "Efficiency cores: 90% busy. Performance cores: 20% busy.");
  const std::string json = sampleToJson(s, assess(s), {});
  CHECK(json.find("\"powerMode\":\"best-efficiency\"") != std::string::npos &&
        json.find("\"efficiencyCoreBusy\":90.00") != std::string::npos);
  s.powerMode = "battery-saver";
  CHECK(find(s, "power-mode")->detail.find("Energy saver") != std::string::npos);
  s.powerMode = "balanced";
  CHECK(!find(s, "power-mode"));
  s.performanceCoreBusyPercent = limits::kPerformanceCoresIdlePercent;
  CHECK(!find(s, "core-type"));  // Performance cores are busy too: ordinary load, not placement.
  s.performanceCoreBusyPercent = -1;
  s.efficiencyCoreBusyPercent = -1;
  CHECK(!find(s, "core-type"));  // Not a hybrid CPU.
}

/// A large reading alone is not a bottleneck; each clue needs its own corroborating measurement.
void testResourceClues() {
  const auto find = [](const Sample& s, const char* category) -> std::optional<Finding> {
    const Assessment a = assess(s);
    const auto f = std::find_if(a.findings.begin(), a.findings.end(), [&](const Finding& x) { return x.category == category; });
    return f == a.findings.end() ? std::nullopt : std::optional<Finding>(*f);
  };
  Sample s;
  s.gpuMemoryUsedMb = 3600;
  s.gpuMemoryCapacityMb = 4000;
  s.gpuMemoryEngineBusy = 28;
  s.cpuPercent = 80;
  s.logicalProcessors = 8;
  s.processorQueueLength = 12;
  s.contextSwitchesPerSec = 40000;
  s.totalMemoryMb = 16000;
  s.memoryLoadPercent = 91;
  s.nonpagedPoolMb = 1600;
  s.modifiedPagesMb = 800;
  s.diskWriteLatencyMs = 25;
  const char* categories[] = {"gpu-memory", "thread-switches", "kernel-ram", "pending-writes"};
  for (const char* category : categories) CHECK(!find(s, category));

  s.normalLatenessMs = 45;
  for (const char* category : categories) {
    const auto clue = find(s, category);
    CHECK(clue && clue->severity == Health::Warn && clue->pid == 0);
  }
  const std::string json = sampleToJson(s, assess(s), {});
  CHECK(json.find("\"gpuMemoryUsedMb\":3600.00") != std::string::npos &&
        json.find("\"gpuMemoryCapacityMb\":4000.00") != std::string::npos &&
        json.find("\"gpuMemoryEngineBusy\":28.00") != std::string::npos);
  CHECK(json.find("\"contextSwitchesPerSec\":40000.00") != std::string::npos &&
        json.find("\"nonpagedPoolMb\":1600.00") != std::string::npos &&
        json.find("\"modifiedPagesMb\":800.00") != std::string::npos &&
        json.find("\"diskWriteLatencyMs\":25.00") != std::string::npos &&
        json.find("\"totalMemoryMb\":16000") != std::string::npos);

  s.gpuMemoryEngineBusy = -1;
  s.gpuPercent = 99;  // A different GPU's busy engine does not explain the memory reading.
  s.processorQueueLength = 8;
  s.memoryLoadPercent = 75;
  s.diskWriteLatencyMs = 24;
  for (const char* category : categories) CHECK(!find(s, category));

  s.gpuMemoryEngineBusy = 99;
  s.gpuMemoryCapacityMb = -1;
  s.memoryLoadPercent = 91;
  s.diskWriteLatencyMs = 25;
  s.totalMemoryMb = 64000;  // The same byte counts are small on a larger machine.
  s.logicalProcessors = 16;  // The same switch rate is modest across more logical CPUs.
  s.processorQueueLength = 17;
  for (const char* category : categories) CHECK(!find(s, category));
}

/// Low space is only a supporting clue when paging, same-volume delay, and wake delay agree.
void testDiskSpaceClue() {
  const auto find = [](const Assessment& a) {
    return std::find_if(a.findings.begin(), a.findings.end(), [](const Finding& f) { return f.category == "disk-space"; });
  };
  const auto has = [&](const Sample& s) {
    const Assessment a = assess(s);
    return find(a) != a.findings.end();
  };
  Sample s;
  s.windowsDrive = "C:";
  s.windowsDriveFreeMb = limits::kWindowsDriveLowSpaceMb;
  s.windowsDriveFreePercent = limits::kWindowsDriveLowSpacePercent;
  CHECK(assess(s).health == Health::Good);
  s.normalLatenessMs = limits::kNormalLateWarnMs;
  s.memoryLoadPercent = limits::kMemoryWarnPercent;
  s.pagesInputPerSec = s.pagesOutputPerSec = limits::kPagingTrafficWarnPerSec;
  s.diskLatencyMs = limits::kDiskLatencyBadMs;
  CHECK(!has(s));  // A slow unrelated disk does not corroborate this clue.
  s.windowsDriveLatencyMs = limits::kDiskLatencyWarnMs;
  s.cpuPercent = limits::kCpuBadPercent;
  s.commitPercent = limits::kCommitBadPercent;
  s.hardFaultsPerSec = limits::kHardFaultsBadPerSec;
  const Assessment a = assess(s);
  const auto clue = find(a);
  CHECK(clue != a.findings.end() && clue == a.findings.end() - 1 && a.findings.front().category != "disk-space");
  CHECK(clue != a.findings.end() && clue->pid == 0 &&
        clue->detail == "C: has 10.0 GB free (10.0%). Disk requests average 25 ms.");
  const std::string json = sampleToJson(s, a, {});
  CHECK(json.find("\"windowsDrive\":\"C:\"") != std::string::npos &&
        json.find("\"windowsDriveFreeMb\":10240.00") != std::string::npos &&
        json.find("\"windowsDriveFreePercent\":10.00") != std::string::npos &&
        json.find("\"windowsDriveLatencyMs\":25.00") != std::string::npos);
  s.windowsDriveFreeMb += 1;
  CHECK(!has(s));
  s.windowsDriveFreeMb = 512;
  s.windowsDriveFreePercent += 1;
  CHECK(!has(s));
  s.windowsDriveFreePercent = -1;
  CHECK(!has(s));
  s.windowsDriveFreePercent = 3;
  s.pagesOutputPerSec = -1;
  CHECK(!has(s));
  s.pagesOutputPerSec = limits::kPagingTrafficWarnPerSec;
  s.normalLatenessMs = 0;
  CHECK(!has(s));
}

/// Load that cannot delay the late thread never becomes the headline cause or the blamed process.
void testEvidenceRanking() {
  const auto first = [](const Sample& s) { return assess(s).findings.front(); };
  const auto find = [](const Assessment& a, const std::string& category) {
    return std::find_if(a.findings.begin(), a.findings.end(), [&](const Finding& f) { return f.category == category; });
  };

  // RAM pressure alone does not explain a stall, and the largest allocation is context, not the culprit.
  Sample ram;
  ram.normalLatenessMs = limits::kNormalLateStallMs;
  ram.memoryLoadPercent = limits::kMemoryBadPercent;
  ram.availableMb = 400;
  ram.topMemory.push_back({9, "big.exe", 0, 0, 0, 8ull << 30, 133000000000000000});
  const Assessment unconfirmed = assess(ram);
  CHECK(unconfirmed.findings.front().category == "stall");
  const auto memory = find(unconfirmed, "memory");
  CHECK(memory != unconfirmed.findings.end() && memory->culprit == "System memory" && memory->pid == 0);
  CHECK(memory->detail.find("Largest commit: big.exe") != std::string::npos);
  // Hard faults during that pressure corroborate it: the stall is explained and the faulting process leads.
  Sample faulting = ram;
  faulting.hardFaultsPerSec = limits::kHardFaultsWarnPerSec;
  faulting.topHardFaults.push_back({5, "pager.exe", 0, limits::kHardFaultsWarnPerSec});
  const Assessment corroborated = assess(faulting);
  CHECK(find(corroborated, "stall") == corroborated.findings.end());
  CHECK(corroborated.findings.front().culprit == "pager.exe" && corroborated.findings.front().pid == 5);
  faulting.memoryLoadPercent = 50;  // the same faults without memory pressure (e.g. mapped files) confirm nothing
  CHECK(first(faulting).category == "stall");

  // Storage delay names the busiest I/O process, but its counters include network and device transfers.
  Sample disk;
  disk.diskLatencyMs = limits::kDiskLatencyBadMs;
  disk.diskQueueDepth = 0;
  disk.topIo.push_back({3, "sync.exe", 0, 0, 50 * 1024.0 * 1024.0});
  const Finding storage = first(disk);
  CHECK(storage.category == "disk" && storage.culprit == "sync.exe" && storage.pid == 3);
  CHECK(storage.detail.find("Top process I/O: read") != std::string::npos && storage.detail.find("all devices") != std::string::npos);

  // Ordinary CPU load delays NORMAL-priority threads; a TIME_CRITICAL thread preempts it, so only the normal stall is explained.
  Sample cpu;
  cpu.cpuPercent = limits::kCpuBadPercent;
  cpu.topCpu.push_back({42, "hog.exe", 80});
  cpu.normalLatenessMs = limits::kNormalLateStallMs;
  CHECK(first(cpu).culprit == "hog.exe");
  cpu.normalLatenessMs = 0;
  cpu.rtLatenessMs = limits::kRtLateStallMs;
  CHECK(first(cpu).category == "stall");

  // A busy GPU engine is reported during lag but does not explain a stalled CPU thread.
  Sample gpu;
  gpu.normalLatenessMs = limits::kNormalLateStallMs;
  gpu.gpuPercent = 99;
  gpu.topGpu.push_back({7, "game.exe", 0, 0, 0, 0, 133000000000000000, 97});
  const Assessment busyGpu = assess(gpu);
  CHECK(busyGpu.findings.front().category == "stall" && find(busyGpu, "gpu") != busyGpu.findings.end());

  // During lag a weak mechanism that can delay the late thread outranks severe load that cannot;
  // without lag, severity still decides.
  Sample mixed;
  mixed.memoryLoadPercent = limits::kMemoryBadPercent;
  mixed.topDrivers.push_back({"usb.sys", 1.5, 0, 1.5, 10});
  CHECK(first(mixed).category == "memory");
  mixed.rtLatenessMs = limits::kRtLateWarnMs;
  CHECK(first(mixed).category == "driver");

  Sample crowded = mixed;
  for (int i = 0; i < static_cast<int>(limits::kMaxFindings); ++i) {
    crowded.topDrivers.push_back({"driver.sys", 1.5, 0, 1.5, 10});
  }
  const Assessment truncated = assess(crowded);
  CHECK(truncated.findings.size() == limits::kMaxFindings && find(truncated, "memory") == truncated.findings.end());
  CHECK(truncated.health == Health::Bad);

  // Power policy and the added resource clues cannot hide an unexplained high-priority stall.
  Sample clues;
  clues.rtLatenessMs = limits::kRtLateStallMs;
  clues.powerMode = "best-efficiency";
  clues.efficiencyCoreBusyPercent = limits::kEfficiencyCoresBusyWarnPercent;
  clues.performanceCoreBusyPercent = 20;
  clues.gpuMemoryUsedMb = 3600;
  clues.gpuMemoryCapacityMb = 4000;
  clues.gpuMemoryEngineBusy = 90;
  clues.totalMemoryMb = 16000;
  clues.memoryLoadPercent = 91;
  clues.nonpagedPoolMb = 1600;
  clues.modifiedPagesMb = 800;
  clues.diskWriteLatencyMs = limits::kDiskLatencyWarnMs;
  CHECK(first(clues).category == "stall");
  clues.rtLatenessMs = 0;
  clues.normalLatenessMs = limits::kNormalLateStallMs;
  CHECK(first(clues).category == "core-type");
}

}  // namespace

int main() {
  testJson();
  testIncidentHistory();
  testFreezeReports();
  testMetrics();
  testDriverTable();
  testAnalyzer();
  testEpisodes();
  testCapturePolicy();
  testSampleHistory();
  testBackgroundWriter();
  testSystemSampler();
  testGpuCounters();
  testGpuAndClockFindings();
  testContentionFindings();
  testPowerClues();
  testResourceClues();
  testDiskSpaceClue();
  testEvidenceRanking();
  std::printf("%d checks, %d failures\n", g_checks, g_failures);
  return g_failures == 0 ? 0 : 1;
}
