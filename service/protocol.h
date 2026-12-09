#pragma once
// Wire format between hotspotd and the tray: one JSON object per line.

#include <string>
#include <string_view>
#include <optional>

#include "deep_capture.h"
#include "model.h"

namespace hs {

std::string sampleToJson(const Sample& sample, const Assessment& assessment, const CaptureStatus& capture);
/// `timelinePath`: the saved per-second timeline for this incident, or "" if none.
std::string incidentToJson(const Incident& incident, const std::string& timelinePath);
/// Validates a tray freeze report before it can enter the incident log.
std::optional<Incident> readFreezeCommand(std::string_view command, int64_t nowMs);

}  // namespace hs
