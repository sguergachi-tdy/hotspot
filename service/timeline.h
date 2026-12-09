#pragma once
// Rolling buffer of the last few minutes of samples. Each finished incident saves the slice
// covering it as a "timeline" the tray can show, and Capture now turns the recent past into a
// user-marked incident. Pure logic: no OS calls.

#include <cstdint>
#include <deque>
#include <limits>
#include <string>

#include "model.h"

namespace hs {

class SampleHistory {
 public:
  /// Keeps the newest `capacity` seconds.
  explicit SampleHistory(size_t capacity);

  /// Appends one second: its time, its JSON line (as sent to the tray), and its verdict.
  void add(const Sample& sample, std::string line, Assessment assessment);

  /// JSON lines of the kept seconds in the inclusive range, oldest first.
  std::string linesSince(int64_t fromMs, int64_t throughMs = std::numeric_limits<int64_t>::max()) const;

  /// Samples for an incident; automatic incidents keep their lead-in, while marked captures start at the marked window.
  std::string linesForIncident(const Incident& incident, int64_t leadMs) const;

  /// An incident spanning the kept seconds in [nowMs - lookbackMs, nowMs], marked by the user.
  /// Its findings and summary come from the worst second, so it reads like an automatic incident.
  Incident markedIncident(int64_t nowMs, int64_t lookbackMs) const;

 private:
  struct Entry {
    int64_t unixMs;
    double rtLatenessMs;
    double normalLatenessMs;
    std::string line;
    Assessment assessment;
  };

  size_t capacity_;
  std::deque<Entry> entries_;
};

}  // namespace hs
