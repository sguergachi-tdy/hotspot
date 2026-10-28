#pragma once

#include <deque>
#include <istream>
#include <string>

namespace hs {

/// Appends complete incident-log frames, keeping the newest `keep` across files. Empty,
/// oversized, or torn frames are skipped and counted; the tray validates JSON when replayed.
size_t appendIncidentHistory(std::istream& input, std::deque<std::string>& history, size_t keep);

}  // namespace hs
