#include "incident_history.h"

namespace hs {

size_t appendIncidentHistory(std::istream& input, std::deque<std::string>& history, size_t keep) {
  constexpr size_t kMaxIncidentLineBytes = 1024 * 1024;
  size_t rejected = 0;
  for (std::string line; std::getline(input, line);) {
    if (!line.empty() && line.back() == '\r') line.pop_back();
    if (line.empty()) continue;
    if (input.eof() || line.size() > kMaxIncidentLineBytes ||
        !line.starts_with("{\"type\":\"incident\",") || !line.ends_with("}")) {
      ++rejected;
      continue;
    }
    history.push_back(std::move(line));
    while (history.size() > keep) history.pop_front();
  }
  return rejected;
}

}  // namespace hs
