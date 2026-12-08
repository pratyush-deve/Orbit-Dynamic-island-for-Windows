namespace Orbit.Services.SystemMonitor;

/// <summary>
/// Immutable snapshot of the system's battery and charging state.
/// </summary>
public readonly record struct BatteryStateSnapshot(
    bool HasBattery,
    bool IsPluggedIn,
    bool IsCharging,
    int BatteryPercent);

/// <summary>
/// Lightweight, event-driven battery and charging state monitor.
/// Detects actual Not Charging -&gt; Charging transitions without running full hardware telemetry.
/// </summary>
public interface IBatteryMonitorService : IDisposable
{
    /// <summary>
    /// Raised when the system transitions from Not Charging to Charging.
    /// Never raised for the initial state seeded at startup.
    /// </summary>
    event Action<BatteryStateSnapshot>? ChargingStarted;

    /// <summary>
    /// Raised when the system transitions from Charging to Not Charging.
    /// </summary>
    event Action<BatteryStateSnapshot>? ChargingStopped;

    /// <summary>
    /// Raised when the reported battery percentage changes (0-100).
    /// </summary>
    event Action<int>? BatteryPercentageChanged;

    /// <summary>
    /// Gets the most recently observed battery state snapshot.
    /// </summary>
    BatteryStateSnapshot CurrentState { get; }

    /// <summary>
    /// Starts listening for power state notifications.
    /// </summary>
    void Start();

    /// <summary>
    /// Stops listening for power state notifications and disposes any active timer.
    /// </summary>
    void Stop();

    /// <summary>
    /// Triggers an immediate power-status re-evaluation (e.g., from WM_POWERBROADCAST).
    /// </summary>
    void NotifyPowerStatusChanged();
}
