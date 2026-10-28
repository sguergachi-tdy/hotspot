namespace Hotspot.Tray;

/// <summary>Shared, evidence-based language for live status, history, and incident details.</summary>
internal static class IncidentPresentation
{
    /// <summary>Describes how an incident was created, independently of its severity.</summary>
    public static string Kind(ServiceMessage incident) => incident.Marked ? "Manual capture" : "Automatic";

    /// <summary>Uses words as well as color to communicate the collector's verdict.</summary>
    public static string Verdict(ServiceMessage message) => message.Stall ? "Stall"
        : message.Health == "bad" ? "High pressure"
        : message.Health == "warn" ? "Some pressure" : "No issue detected";

    /// <summary>Formats a dated local timestamp so incidents from different days cannot be confused.</summary>
    public static string When(long unixMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime.ToString("g");

    /// <summary>Formats the inclusive one-second incident window.</summary>
    public static string Duration(ServiceMessage incident) =>
        TimeSpan.FromMilliseconds(Math.Max(0, incident.End - incident.Start) + 1000).ToString(@"m\:ss");

    /// <summary>Explains analyzer findings without equating top usage with proof of causation.</summary>
    public static string Evidence(ServiceMessage message)
    {
        string findings = message.Findings.Count == 0
            ? message.Stall ? "Lag was measured, but its bottleneck is unidentified."
                : "No measured bottleneck was identified. Unmeasured causes are still possible."
            : string.Join(Environment.NewLine, message.Findings.Select(f => $"{Category(f.Category)} | {f.Culprit}: {f.Detail}"));
        return $"{findings}{Environment.NewLine}{Environment.NewLine}Suspected causes are heuristic, not proof. High usage alone is not a diagnosis.";
    }

    /// <summary>Names resource domains without mislabeling interrupt load as per-core CPU saturation.</summary>
    private static string Category(string category) => category switch
    {
        "cpu" => "CPU pressure", "memory" => "Memory / paging", "disk" => "Storage",
        "driver" => "Driver", "interrupts" => "Interrupts (DPC / ISR)",
        "latency" => "Responsiveness", "stall" => "Unidentified bottleneck", _ => category
    };

    /// <summary>Reports measurements and missing capabilities in plain text for copying and assistive technology.</summary>
    public static string Signals(ServiceMessage sample) =>
        $"App wake delay: {sample.NormalLateMs:0.0} ms; time-critical wake delay: {sample.RtLateMs:0.0} ms\r\n" +
        $"CPU: {sample.Cpu:0.0}%; memory used: {sample.MemoryLoad:0}%; hard page faults: {sample.HardFaults:0}/s\r\n" +
        $"Memory available: {sample.AvailableMb:0} MB; committed: {sample.Commit:0}%\r\n" +
        (sample.DiskLatencyMs < 0 ? "Disk latency and queue: not measured" : $"Disk latency: {sample.DiskLatencyMs:0.0} ms; queue: {sample.DiskQueue:0.0}") +
        $"\r\nDPC: {sample.Dpc:0.0}%; ISR: {sample.Isr:0.0}%; busiest core interrupts: {sample.MaxCoreInterrupt:0.0}%\r\n" +
        (sample.DriverTrace ? "Per-driver attribution: available" : "Per-driver attribution: unavailable (requires admin)");
}
