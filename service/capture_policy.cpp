#include "capture_policy.h"

#include <bit>

namespace hs {

const char* captureModeName(CaptureMode mode) {
  switch (mode) {
    case CaptureMode::Off: return "off";
    case CaptureMode::Adaptive: return "adaptive";
    case CaptureMode::Always: return "always";
  }
  return "adaptive";
}

bool parseCaptureMode(std::string_view text, CaptureMode& mode) {
  for (CaptureMode m : {CaptureMode::Off, CaptureMode::Adaptive, CaptureMode::Always}) {
    if (text == captureModeName(m)) {
      mode = m;
      return true;
    }
  }
  return false;
}

CaptureAction CapturePolicy::onTick(int64_t nowMs, Health health, bool stall, bool userRequested) {
  using namespace capture_limits;
  const bool trouble = stall || health != Health::Good;
  troubleHistory_ = ((troubleHistory_ << 1) | (trouble ? 1u : 0u)) & ((1u << kTroubleWindowTicks) - 1);
  if (trouble) lastTroubleMs_ = nowMs;

  if (mode_ == CaptureMode::Off) {
    if (!armed_) return CaptureAction::None;
    armed_ = false;
    return CaptureAction::Disarm;
  }

  if (!armed_) {
    const bool arm = mode_ == CaptureMode::Always || stall || userRequested ||
                     std::popcount(troubleHistory_) >= kTroubleTicksToArm;
    if (!arm) return CaptureAction::None;
    armed_ = true;
    armedAtMs_ = nowMs;
    return CaptureAction::Arm;
  }

  const int64_t sinceSave = nowMs - lastSaveMs_;
  const bool userSave = userRequested && sinceSave >= kUserSaveCooldownMs;
  const bool autoSave = stall && nowMs - armedAtMs_ >= kMinArmedBeforeSaveMs && sinceSave >= kAutoSaveCooldownMs;
  if (userSave || autoSave) {
    armed_ = false;  // saving ends the recording; the next tick may re-arm
    lastSaveMs_ = nowMs;
    return CaptureAction::Save;
  }

  if (mode_ == CaptureMode::Adaptive && nowMs - lastTroubleMs_ >= kDisarmAfterQuietMs &&
      nowMs - armedAtMs_ >= kDisarmAfterQuietMs) {
    armed_ = false;
    return CaptureAction::Disarm;
  }
  return CaptureAction::None;
}

}  // namespace hs
