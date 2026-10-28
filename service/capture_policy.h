#pragma once
// Decides when the deep-capture recorder (WPR, circular in-memory buffer)
// should be armed, saved or disarmed. Pure logic; executed by DeepCapture.

#include <cstdint>
#include <string_view>

#include "model.h"

namespace hs {

enum class CaptureMode { Off, Adaptive, Always };
enum class CaptureAction { None, Arm, Save, Disarm };

const char* captureModeName(CaptureMode mode);
/// Parses "off" / "adaptive" / "always"; returns false for anything else.
bool parseCaptureMode(std::string_view text, CaptureMode& mode);

namespace capture_limits {
constexpr int kTroubleWindowTicks = 10;        // look-back window for arming
constexpr int kTroubleTicksToArm = 3;          // troubled ticks in the window that arm
constexpr int64_t kMinArmedBeforeSaveMs = 5'000;     // let the buffer fill first
constexpr int64_t kAutoSaveCooldownMs = 120'000;
constexpr int64_t kUserSaveCooldownMs = 10'000;
constexpr int64_t kDisarmAfterQuietMs = 300'000;
}  // namespace capture_limits

class CapturePolicy {
 public:
  void setMode(CaptureMode mode) { mode_ = mode; }
  CaptureMode mode() const { return mode_; }
  bool armed() const { return armed_; }

  /// Called once per second. `userRequested` = the user pressed "capture now".
  CaptureAction onTick(int64_t nowMs, Health health, bool stall, bool userRequested);
  /// The executor reports that the last Arm failed (recorder not running).
  void onArmFailed() { armed_ = false; }

 private:
  CaptureMode mode_ = CaptureMode::Adaptive;
  bool armed_ = false;
  int64_t armedAtMs_ = 0;
  int64_t lastSaveMs_ = INT64_MIN / 2;
  int64_t lastTroubleMs_ = INT64_MIN / 2;
  uint32_t troubleHistory_ = 0;  // bit i = tick i seconds ago was troubled
};

}  // namespace hs
