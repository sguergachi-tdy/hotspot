#pragma once
// Runs file work on one background thread so a stalled disk never delays the once-per-second sample.

#include <condition_variable>
#include <cstdint>
#include <deque>
#include <functional>
#include <mutex>
#include <string>
#include <thread>

namespace hs {

class BackgroundWriter {
 public:
  /// A job slower than this is logged as a storage stall: on a healthy disk these writes take milliseconds.
  static constexpr int64_t kSlowJobMs = 1000;

  BackgroundWriter() = default;
  BackgroundWriter(const BackgroundWriter&) = delete;
  BackgroundWriter& operator=(const BackgroundWriter&) = delete;
  /// Finishes queued jobs and joins the thread.
  ~BackgroundWriter();

  /// Starts the worker thread; until then, and after stop(), posted jobs run inline.
  void start();
  /// Queues `job`, named `what` in the slow-job log, to run after every earlier job; returns at once.
  void post(std::string what, std::function<void()> job);
  /// Runs every queued job, then joins the thread.
  void stop();

 private:
  struct Job {
    std::string what;
    std::function<void()> run;
  };

  void worker();
  /// Runs one job, logging it if it fails or is slow.
  static void run(const Job& job);

  std::mutex mutex_;
  std::condition_variable wake_;
  std::deque<Job> jobs_;
  bool stopping_ = false;
  std::thread thread_;
};

}  // namespace hs
