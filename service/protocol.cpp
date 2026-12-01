#include "protocol.h"

#include "json.h"

namespace hs {

namespace {

void writeProcesses(JsonWriter& w, std::string_view name, const std::vector<ProcessStat>& list) {
  w.key(name).beginArray();
  for (const ProcessStat& p : list) {
    w.beginObject()
        .field("pid", p.pid)
        .field("name", p.name)
        .field("cpu", p.cpuPercent)
        .field("hardFaults", p.hardFaultsPerSec)
        .field("ioBytes", p.ioBytesPerSec)
        .field("privateBytes", p.privateBytes)
        .field("created", p.createTime)
        .field("gpu", p.gpuPercent);
    if (p.privateWorkingSetBytes >= 0) w.field("privateWorkingSetBytes", p.privateWorkingSetBytes);
    w.endObject();
  }
  w.endArray();
}

void writeFindings(JsonWriter& w, const std::vector<Finding>& findings) {
  w.key("findings").beginArray();
  for (const Finding& f : findings) {
    w.beginObject()
        .field("category", f.category)
        .field("culprit", f.culprit)
        .field("detail", f.detail)
        .field("severity", healthName(f.severity))
        .field("pid", f.pid)
        .field("created", f.createTime)
        .field("processIoSharePercent", f.processIoSharePercent)
        .endObject();
  }
  w.endArray();
}

}  // namespace

std::string sampleToJson(const Sample& s, const Assessment& a, const CaptureStatus& capture) {
  JsonWriter w;
  w.beginObject()
      .field("type", "sample")
      .field("time", s.unixMs)
      .field("health", healthName(a.health))
      .field("stall", a.stall)
      .field("summary", a.summary)
      .field("cpu", s.cpuPercent)
      .field("dpc", s.dpcPercent)
      .field("isr", s.isrPercent)
      .field("maxCoreInterrupt", s.maxCoreInterruptPercent)
      .field("cpuPerformance", s.cpuPerformancePercent)
      .field("maxCoreCpu", s.maxCoreCpuPercent)
      .field("cpuPerformanceLimit", s.cpuPerformanceLimitPercent)
      .field("cpuLimitFlags", s.cpuLimitFlags)
      .field("processorQueue", s.processorQueueLength)
      .field("logicalProcessors", s.logicalProcessors)
      .field("contextSwitchesPerSec", s.contextSwitchesPerSec)
      .field("performanceCoreBusy", s.performanceCoreBusyPercent)
      .field("efficiencyCoreBusy", s.efficiencyCoreBusyPercent)
      .field("powerMode", s.powerMode)
      .field("gpu", s.gpuPercent)
      .field("gpuEngine", s.gpuEngine)
      .field("gpuMemoryUsedMb", s.gpuMemoryUsedMb)
      .field("gpuMemoryCapacityMb", s.gpuMemoryCapacityMb)
      .field("gpuMemoryEngineBusy", s.gpuMemoryEngineBusy)
      .field("memoryLoad", s.memoryLoadPercent)
      .field("availableMb", s.availableMb)
      .field("totalMemoryMb", s.totalMemoryMb)
      .field("nonpagedPoolMb", s.nonpagedPoolMb)
      .field("modifiedPagesMb", s.modifiedPagesMb)
      .field("commit", s.commitPercent)
      .field("hardFaults", s.hardFaultsPerSec)
      .field("pagesInput", s.pagesInputPerSec)
      .field("pagesOutput", s.pagesOutputPerSec)
      .field("diskLatencyMs", s.diskLatencyMs)
      .field("diskWriteLatencyMs", s.diskWriteLatencyMs)
      .field("windowsDrive", s.windowsDrive)
      .field("windowsDriveFreeMb", s.windowsDriveFreeMb)
      .field("windowsDriveFreePercent", s.windowsDriveFreePercent)
      .field("windowsDriveLatencyMs", s.windowsDriveLatencyMs)
      .field("diskQueue", s.diskQueueDepth)
      .field("rtLateMs", s.rtLatenessMs)
      .field("normalLateMs", s.normalLatenessMs)
      .field("driverTrace", s.driverTraceActive);
  writeProcesses(w, "topCpu", s.topCpu);
  writeProcesses(w, "topHardFaults", s.topHardFaults);
  writeProcesses(w, "topIo", s.topIo);
  writeProcesses(w, "topMemory", s.topMemory);
  writeProcesses(w, "topGpu", s.topGpu);
  w.key("drivers").beginArray();
  for (const DriverStat& d : s.topDrivers) {
    w.beginObject()
        .field("name", d.name)
        .field("dpcMs", d.dpcMs)
        .field("isrMs", d.isrMs)
        .field("maxMs", d.maxMs)
        .field("count", d.count)
        .endObject();
  }
  w.endArray();
  writeFindings(w, a.findings);
  w.key("capture")
      .beginObject()
      .field("mode", captureModeName(capture.mode))
      .field("state", capture.state)
      .field("lastFile", capture.lastFile)
      .endObject();
  w.endObject();
  return w.str();
}

std::string incidentToJson(const Incident& incident, const std::string& timelinePath) {
  JsonWriter w;
  w.beginObject()
      .field("type", "incident")
      .field("start", incident.startMs)
      .field("end", incident.endMs)
      .field("stall", incident.stall)
      .field("marked", incident.marked)
      .field("health", healthName(incident.worst))
      .field("peakRtLateMs", incident.peakRtLatenessMs)
      .field("peakNormalLateMs", incident.peakNormalLatenessMs)
      .field("summary", incident.summary)
      .field("timeline", timelinePath);
  writeFindings(w, incident.findings);
  w.endObject();
  return w.str();
}

}  // namespace hs
