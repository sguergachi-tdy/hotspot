#pragma once
// Wire format between hotspotd and the tray: one JSON object per line.

#include <string>

#include "deep_capture.h"
#include "model.h"

namespace hs {

std::string sampleToJson(const Sample& sample, const Assessment& assessment, const CaptureStatus& capture);
std::string incidentToJson(const Incident& incident);

}  // namespace hs
