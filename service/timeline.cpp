#include "timeline.h"

#include <algorithm>

#include "analyzer.h"

namespace hs {

namespace {
constexpr char kMarkedPrefix[] = "You marked lag: ";
constexpr char kNothingFound[] = "nothing measured looked wrong";
}  // namespace

SampleHistory::SampleHistory(size_t capacity) : capacity_(capacity) {}

void SampleHistory::add(const Sample& sample, std::string line, Assessment assessment) {
  entries_.push_back({sample.unixMs, sample.rtLatenessMs, sample.normalLatenessMs, std::move(line), std::move(assessment)});
  while (entries_.size() > capacity_) entries_.pop_front();
}

std::string SampleHistory::linesSince(int64_t fromMs, int64_t throughMs) const {
  std::string out;
  for (const Entry& e : entries_) {
    if (e.unixMs < fromMs || e.unixMs > throughMs) continue;
    out.append(e.line).push_back('\n');
  }
  return out;
}

std::string SampleHistory::linesForIncident(const Incident& incident, int64_t leadMs) const {
  return linesSince(incident.startMs - (incident.marked ? 0 : leadMs));
}

Incident SampleHistory::markedIncident(int64_t nowMs, int64_t lookbackMs) const {
  Incident inc;
  inc.marked = true;
  inc.startMs = nowMs;
  inc.endMs = nowMs;
  const Entry* worst = nullptr;
  for (const Entry& e : entries_) {
    if (e.unixMs < nowMs - lookbackMs || e.unixMs > nowMs) continue;
    inc.startMs = std::min(inc.startMs, e.unixMs);
    inc.stall = inc.stall || e.assessment.stall;
    inc.worst = std::max(inc.worst, e.assessment.health);
    inc.peakRtLatenessMs = std::max(inc.peakRtLatenessMs, e.rtLatenessMs);
    inc.peakNormalLatenessMs = std::max(inc.peakNormalLatenessMs, e.normalLatenessMs);
    if (!worst || severityScore(e.assessment) > severityScore(worst->assessment)) worst = &e;
  }
  const bool found = worst && worst->assessment.health != Health::Good;
  if (found) inc.findings = worst->assessment.findings;
  inc.summary = std::string(kMarkedPrefix) + (found ? worst->assessment.summary : kNothingFound);
  return inc;
}

}  // namespace hs
