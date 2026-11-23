namespace Orbit.Services.SystemMonitor;

/// <summary>
/// Detailed snapshot of live system performance metrics matching ORBIT Mobile System Monitor.
/// Retains full backwards-compatible positional parameters for existing unit tests.
/// </summary>
public record SystemMetrics(
    double CpuUsagePercent,
    double RamUsedGb,
    double RamTotalGb,
    int RamUsagePercent,
    double WifiDownloadSpeedBps,
    double WifiUploadSpeedBps,
    double GpuUsagePercent,
    int BatteryPercent = -1,
    bool IsCharging = false,
    bool IsOnBattery = false,
    string CpuName = "Processor",
    int CpuCores = 8,
    int CpuThreads = 16,
    float? CpuTemperature = null,
    double RamAvailableGb = 0.0,
    string RamSpec = "RAM",
    string NetworkName = "LAN Direct Link",
    int? WifiSignalDbm = null,
    int? WifiLatencyMs = null,
    string GpuName = "Graphics",
    long? GpuVramMb = null,
    float? GpuTemperature = null,
    long TimestampMs = 0);

/// <summary>
/// Service providing high-performance, lightweight local system metrics (CPU, RAM, Wi-Fi, GPU).
/// </summary>
public interface ISystemMonitorService : IDisposable
{
    /// <summary>
    /// Raised approximately once per second when new metrics are sampled.
    /// </summary>
    event Action<SystemMetrics>? MetricsUpdated;

    /// <summary>
    /// Starts sampling system metrics approximately once per second.
    /// </summary>
    void StartMonitoring();

    /// <summary>
    /// Stops sampling system metrics and releases monitoring handles.
    /// </summary>
    void StopMonitoring();

    /// <summary>
    /// Returns the most recently sampled metrics snapshot.
    /// </summary>
    SystemMetrics GetCurrentMetrics();
}

