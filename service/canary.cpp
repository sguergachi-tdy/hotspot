#include "canary.h"

namespace hs {

namespace {
constexpr int64_t k100nsPerMillisecond = 10000;
constexpr double kMillisecondsPerSecond = 1000.0;
}  // namespace

StallCanary::StallCanary(const char* name, int priority, uint32_t periodMs)
    : name_(name), priority_(priority), periodMs_(periodMs), stopEvent_(CreateEventW(nullptr, TRUE, FALSE, nullptr)) {
  QueryPerformanceFrequency(&frequency_);
}

StallCanary::~StallCanary() { stop(); }

void StallCanary::start() {
  if (thread_.joinable()) return;
  ResetEvent(stopEvent_.get());
  thread_ = std::thread([this] { run(); });
}

void StallCanary::stop() {
  if (!thread_.joinable()) return;
  SetEvent(stopEvent_.get());
  thread_.join();
}

double StallCanary::takeWorstLatenessMs() {
  const int64_t ticks = worstTicks_.exchange(0, std::memory_order_relaxed);
  return static_cast<double>(ticks) * kMillisecondsPerSecond / static_cast<double>(frequency_.QuadPart);
}

void StallCanary::run() {
  SetThreadPriority(GetCurrentThread(), priority_);
  UniqueHandle timer(CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS));
  if (!timer) {
    logger::error("{} canary: high-resolution timer unavailable (error {}); canary disabled", name_, GetLastError());
    return;
  }
  const int64_t periodTicks = frequency_.QuadPart * periodMs_ / static_cast<int64_t>(kMillisecondsPerSecond);
  LARGE_INTEGER due;
  due.QuadPart = -static_cast<int64_t>(periodMs_) * k100nsPerMillisecond;
  const HANDLE waits[] = {stopEvent_.get(), timer.get()};

  for (;;) {
    LARGE_INTEGER before, after;
    QueryPerformanceCounter(&before);
    if (!SetWaitableTimer(timer.get(), &due, 0, nullptr, nullptr, FALSE)) {
      logger::error("{} canary: SetWaitableTimer failed (error {})", name_, GetLastError());
      return;
    }
    if (WaitForMultipleObjects(2, waits, FALSE, INFINITE) != WAIT_OBJECT_0 + 1) return;
    QueryPerformanceCounter(&after);

    const int64_t late = (after.QuadPart - before.QuadPart) - periodTicks;
    int64_t worst = worstTicks_.load(std::memory_order_relaxed);
    while (late > worst && !worstTicks_.compare_exchange_weak(worst, late, std::memory_order_relaxed)) {
    }
  }
}

}  // namespace hs
