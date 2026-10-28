#include "driver_trace.h"

#include <psapi.h>

#include <algorithm>
#include <cstring>

namespace hs {

namespace {

constexpr wchar_t kSessionName[] = L"Hotspot-DriverLatency";
// {6B0E4D84-3C1A-4F7E-9E0B-5A1D2C7F3B91}
constexpr GUID kSessionGuid = {0x6b0e4d84, 0x3c1a, 0x4f7e, {0x9e, 0x0b, 0x5a, 0x1d, 0x2c, 0x7f, 0x3b, 0x91}};
// PerfInfo kernel event class {CE1DBFB4-137E-4DA6-87B0-3F59AA102CBC}
constexpr GUID kPerfInfoGuid = {0xce1dbfb4, 0x137e, 0x4da6, {0x87, 0xb0, 0x3f, 0x59, 0xaa, 0x10, 0x2c, 0xbc}};

// PerfInfo event types (opcodes).
constexpr UCHAR kOpThreadedDpc = 66;
constexpr UCHAR kOpIsr = 67;
constexpr UCHAR kOpDpc = 68;
constexpr UCHAR kOpTimerDpc = 69;
constexpr UCHAR kOpIsrMsi = 50;
constexpr ULONG kPayloadMinBytes = 16;  // uint64 InitialTime + pointer Routine

constexpr ULONG kBufferSizeKb = 64;
constexpr ULONG kMinBuffers = 8;
constexpr ULONG kMaxBuffers = 64;
constexpr ULONG kFlushSeconds = 1;
constexpr DWORD kRetryAfterFailureMs = 60'000;
constexpr DWORD kRetryAfterEndMs = 5'000;
constexpr uint64_t kMaxModuleSpan = 64ull * 1024 * 1024;
constexpr double kMillisecondsPerSecond = 1000.0;
constexpr size_t kMaxDrivers = 4096;

struct SessionProperties {
  EVENT_TRACE_PROPERTIES props;
  wchar_t name[64];
};

SessionProperties makeProperties() {
  SessionProperties p{};
  p.props.Wnode.BufferSize = sizeof(SessionProperties);
  p.props.Wnode.Flags = WNODE_FLAG_TRACED_GUID;
  p.props.Wnode.ClientContext = 1;  // QPC timestamps (same clock as the DPC InitialTime field)
  p.props.Wnode.Guid = kSessionGuid;
  p.props.LogFileMode = EVENT_TRACE_REAL_TIME_MODE | EVENT_TRACE_SYSTEM_LOGGER_MODE;
  p.props.EnableFlags = EVENT_TRACE_FLAG_DPC | EVENT_TRACE_FLAG_INTERRUPT;
  p.props.BufferSize = kBufferSizeKb;
  p.props.MinimumBuffers = kMinBuffers;
  p.props.MaximumBuffers = kMaxBuffers;
  p.props.FlushTimer = kFlushSeconds;
  p.props.LoggerNameOffset = offsetof(SessionProperties, name);
  return p;
}

}  // namespace

void DriverTable::assign(std::vector<std::pair<uint64_t, std::string>> modules) {
  std::erase_if(modules, [](const auto& m) { return m.first == 0; });
  std::sort(modules.begin(), modules.end());
  modules_ = std::move(modules);
}

size_t DriverTable::find(uint64_t address) const {
  auto it = std::upper_bound(modules_.begin(), modules_.end(), address,
                             [](uint64_t a, const auto& m) { return a < m.first; });
  if (it == modules_.begin()) return kNotFound;
  --it;
  if (address - it->first > kMaxModuleSpan) return kNotFound;
  return static_cast<size_t>(it - modules_.begin());
}

DriverLatencyTrace::DriverLatencyTrace() : wakeEvent_(CreateEventW(nullptr, FALSE, FALSE, nullptr)) {
  QueryPerformanceFrequency(&frequency_);
  accumulators_.resize(1);
}

DriverLatencyTrace::~DriverLatencyTrace() { stop(); }

void DriverLatencyTrace::start() {
  if (thread_.joinable()) return;
  stopping_ = false;
  refreshDrivers();
  thread_ = std::thread([this] { run(); });
}

void DriverLatencyTrace::stop() {
  if (!thread_.joinable()) return;
  stopping_ = true;
  SetEvent(wakeEvent_.get());
  stopSession();
  thread_.join();
}

void DriverLatencyTrace::pauseFor(int64_t milliseconds) {
  pausedUntilMs_ = unixMillisNow() + milliseconds;
  logger::warn("driver latency trace paused for {} s (over CPU budget)", milliseconds / 1000);
  stopSession();
}

void DriverLatencyTrace::refreshDrivers() {
  std::vector<LPVOID> bases(1024);
  DWORD needed = 0;
  if (!EnumDeviceDrivers(bases.data(), static_cast<DWORD>(bases.size() * sizeof(LPVOID)), &needed)) return;
  if (needed > bases.size() * sizeof(LPVOID)) {
    bases.resize(std::min<size_t>(needed / sizeof(LPVOID), kMaxDrivers));
    if (!EnumDeviceDrivers(bases.data(), static_cast<DWORD>(bases.size() * sizeof(LPVOID)), &needed)) return;
  }
  bases.resize(std::min<size_t>(needed / sizeof(LPVOID), bases.size()));

  std::vector<std::pair<uint64_t, std::string>> modules;
  modules.reserve(bases.size());
  for (LPVOID base : bases) {
    wchar_t name[MAX_PATH];
    const DWORD length = GetDeviceDriverBaseNameW(base, name, MAX_PATH);
    modules.emplace_back(reinterpret_cast<uint64_t>(base), length ? toUtf8({name, length}) : "unknown");
  }
  DriverTable table;
  table.assign(std::move(modules));

  AcquireSRWLockExclusive(&lock_);
  table_ = std::move(table);
  accumulators_.assign(table_.size() + 1, {});
  ReleaseSRWLockExclusive(&lock_);
}

std::vector<DriverStat> DriverLatencyTrace::drain(size_t topCount) {
  std::vector<DriverStat> result;
  const double ticksPerMs = static_cast<double>(frequency_.QuadPart) / kMillisecondsPerSecond;
  AcquireSRWLockExclusive(&lock_);
  for (size_t i = 0; i < accumulators_.size(); ++i) {
    Accumulator& a = accumulators_[i];
    if (a.count == 0) continue;
    result.push_back({i < table_.size() ? table_.name(i) : "unknown", a.dpcTicks / ticksPerMs, a.isrTicks / ticksPerMs,
                      a.maxTicks / ticksPerMs, a.count});
    a = {};
  }
  ReleaseSRWLockExclusive(&lock_);

  std::sort(result.begin(), result.end(),
            [](const DriverStat& x, const DriverStat& y) { return x.dpcMs + x.isrMs > y.dpcMs + y.isrMs; });
  if (result.size() > topCount) result.resize(topCount);
  return result;
}

void WINAPI DriverLatencyTrace::onEvent(PEVENT_RECORD record) {
  static_cast<DriverLatencyTrace*>(record->UserContext)->handle(*record);
}

void DriverLatencyTrace::handle(const EVENT_RECORD& record) {
  if (!IsEqualGUID(record.EventHeader.ProviderId, kPerfInfoGuid)) return;
  const UCHAR op = record.EventHeader.EventDescriptor.Opcode;
  const bool isIsr = op == kOpIsr || op == kOpIsrMsi;
  const bool isDpc = op == kOpDpc || op == kOpThreadedDpc || op == kOpTimerDpc;
  if (!isIsr && !isDpc) return;
  if (!(record.EventHeader.Flags & EVENT_HEADER_FLAG_64_BIT_HEADER) || record.UserDataLength < kPayloadMinBytes) return;

  uint64_t initialTime = 0, routine = 0;
  std::memcpy(&initialTime, record.UserData, sizeof(initialTime));
  std::memcpy(&routine, static_cast<const std::byte*>(record.UserData) + sizeof(initialTime), sizeof(routine));
  const int64_t duration = record.EventHeader.TimeStamp.QuadPart - static_cast<int64_t>(initialTime);
  if (duration < 0 || duration > frequency_.QuadPart) return;

  AcquireSRWLockExclusive(&lock_);
  const size_t index = table_.find(routine);
  Accumulator& a = accumulators_[index == DriverTable::kNotFound ? accumulators_.size() - 1 : index];
  (isIsr ? a.isrTicks : a.dpcTicks) += duration;
  a.maxTicks = std::max(a.maxTicks, duration);
  ++a.count;
  ReleaseSRWLockExclusive(&lock_);
}

ULONG DriverLatencyTrace::startSession() {
  SessionProperties p = makeProperties();
  TRACEHANDLE session = 0;
  ULONG status = StartTraceW(&session, kSessionName, &p.props);
  if (status == ERROR_ALREADY_EXISTS) {
    stopSession();  // stale session from a previous crash
    p = makeProperties();
    status = StartTraceW(&session, kSessionName, &p.props);
  }
  if (status != ERROR_SUCCESS && status != ERROR_ACCESS_DENIED) {
    logger::warn("driver latency trace unavailable (StartTrace error {}); retrying in {} s", status,
                 kRetryAfterFailureMs / 1000);
  }
  return status;
}

void DriverLatencyTrace::stopSession() {
  SessionProperties p = makeProperties();
  ControlTraceW(0, kSessionName, &p.props, EVENT_TRACE_CONTROL_STOP);
}

void DriverLatencyTrace::run() {
  while (!stopping_) {
    const int64_t pausedFor = pausedUntilMs_.load() - unixMillisNow();
    if (pausedFor > 0) {
      WaitForSingleObject(wakeEvent_.get(), static_cast<DWORD>(pausedFor));
      continue;
    }
    const ULONG startStatus = startSession();
    if (startStatus == ERROR_ACCESS_DENIED) {
      // Privileges never change for a running process: retrying would only spam the log.
      logger::info("driver latency trace needs admin (or Performance Log Users); disabled");
      return;
    }
    if (startStatus != ERROR_SUCCESS) {
      WaitForSingleObject(wakeEvent_.get(), kRetryAfterFailureMs);
      continue;
    }
    if (stopping_) break;

    wchar_t name[std::size(kSessionName)];
    std::memcpy(name, kSessionName, sizeof(kSessionName));
    EVENT_TRACE_LOGFILEW logFile{};
    logFile.LoggerName = name;
    logFile.ProcessTraceMode =
        PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD | PROCESS_TRACE_MODE_RAW_TIMESTAMP;
    logFile.EventRecordCallback = &DriverLatencyTrace::onEvent;
    logFile.Context = this;
    TRACEHANDLE consumer = OpenTraceW(&logFile);
    if (consumer == INVALID_PROCESSTRACE_HANDLE) {
      logger::error("driver latency trace: OpenTrace failed (error {})", GetLastError());
      stopSession();
      WaitForSingleObject(wakeEvent_.get(), kRetryAfterFailureMs);
      continue;
    }

    logger::info("driver latency trace started");
    active_ = true;
    const ULONG status = ProcessTrace(&consumer, 1, nullptr, nullptr);  // blocks until the session stops
    active_ = false;
    CloseTrace(consumer);
    stopSession();
    if (!stopping_) {
      logger::warn("driver latency trace ended (status {}); restarting", status);
      WaitForSingleObject(wakeEvent_.get(), kRetryAfterEndMs);
    }
  }
  stopSession();
}

}  // namespace hs
