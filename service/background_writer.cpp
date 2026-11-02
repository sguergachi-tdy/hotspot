#include "background_writer.h"

#include <windows.h>

#include <exception>

#include "util.h"

namespace hs {

BackgroundWriter::~BackgroundWriter() { stop(); }

void BackgroundWriter::start() {
  std::lock_guard lock(mutex_);
  if (thread_.joinable()) return;
  stopping_ = false;
  thread_ = std::thread([this] { worker(); });
}

bool BackgroundWriter::post(std::string what, std::function<void()> job) {
  {
    std::lock_guard lock(mutex_);
    if (thread_.joinable() && !stopping_) {
      if (jobs_.size() >= kMaxQueuedJobs) {
        logger::error("storage stalled: {} dropped, {} jobs already waiting", what, jobs_.size());
        return false;
      }
      jobs_.push_back({std::move(what), std::move(job)});
      wake_.notify_one();
      return true;
    }
  }
  run({std::move(what), std::move(job)});
  return true;
}

void BackgroundWriter::stop() {
  {
    std::lock_guard lock(mutex_);
    if (!thread_.joinable()) return;
    stopping_ = true;
  }
  wake_.notify_one();
  thread_.join();
}

void BackgroundWriter::worker() {
  for (;;) {
    Job job;
    {
      std::unique_lock lock(mutex_);
      wake_.wait(lock, [this] { return stopping_ || !jobs_.empty(); });
      if (jobs_.empty()) return;
      job = std::move(jobs_.front());
      jobs_.pop_front();
    }
    run(job);
  }
}

void BackgroundWriter::run(const Job& job) {
  const uint64_t started = GetTickCount64();
  try {
    job.run();
  } catch (const std::exception& e) {
    logger::error("{} failed: {}", job.what, e.what());
  }
  const uint64_t elapsed = GetTickCount64() - started;
  if (elapsed > static_cast<uint64_t>(kSlowJobMs)) logger::warn("storage stall: {} took {} ms", job.what, elapsed);
}

}  // namespace hs
