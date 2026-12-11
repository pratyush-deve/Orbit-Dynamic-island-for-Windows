using System.Runtime.InteropServices;
using Microsoft.Win32;
using Orbit.Core;

namespace Orbit.Services.SystemMonitor;

/// <summary>
/// Lightweight battery monitor backed by Win32 GetSystemPowerStatus and power-status change events.
/// Uses a 20-second safety-net timer only while actively charging.
/// </summary>
public sealed class BatteryMonitorService : IBatteryMonitorService
{
    private const string LogCategory = "BATTERY_MONITOR";
    private const byte BatteryFlagCharging = 8;
    private const byte BatteryFlagNoBattery = 128;
    private const byte BatteryFlagUnknown = 255;
    private const byte AcLineOnline = 1;
    private static readonly TimeSpan ChargingPollInterval = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan BatteryPollInterval = TimeSpan.FromSeconds(45);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private readonly object _lock = new();
    private readonly Func<BatteryStateSnapshot> _powerReader;
    private System.Threading.Timer? _chargingPollTimer;
    private BatteryStateSnapshot _currentState;
    private bool _isStarted;
    private bool _isPowerEventsSubscribed;
    private bool _disposed;

    public event Action<BatteryStateSnapshot>? ChargingStarted;
    public event Action<BatteryStateSnapshot>? ChargingStopped;
    public event Action<int>? BatteryPercentageChanged;

    public BatteryStateSnapshot CurrentState
    {
        get
        {
            lock (_lock)
            {
                return _currentState;
            }
        }
    }

    public BatteryMonitorService()
        : this(ReadSystemPowerStatus)
    {
    }

    internal BatteryMonitorService(Func<BatteryStateSnapshot> powerReader)
    {
        _powerReader = powerReader ?? throw new ArgumentNullException(nameof(powerReader));
        _currentState = SafeReadInitialState();
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_disposed || _isStarted) return;
            _isStarted = true;

            // Re-seed current state on start without emitting ChargingStarted
            _currentState = SanitizeSnapshot(_powerReader(), _currentState.BatteryPercent);
            SubscribePowerEvents();
            SyncChargingTimerLocked();

            OrbitLogger.Info(LogCategory,
                $"BatteryMonitor started (HasBattery={_currentState.HasBattery}, PluggedIn={_currentState.IsPluggedIn}, Charging={_currentState.IsCharging}, Percent={_currentState.BatteryPercent}%).");
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!_isStarted) return;
            _isStarted = false;
            UnsubscribePowerEvents();
            StopChargingTimerLocked();
        }
    }

    public void NotifyPowerStatusChanged()
    {
        EvaluatePowerState(emitEvents: true);
    }

    internal void EvaluatePowerState(bool emitEvents)
    {
        BatteryStateSnapshot previous;
        BatteryStateSnapshot next;
        bool chargingStarted = false;
        bool chargingStopped = false;
        bool percentChanged = false;

        lock (_lock)
        {
            if (_disposed) return;

            previous = _currentState;
            next = SanitizeSnapshot(_powerReader(), previous.BatteryPercent);
            _currentState = next;

            if (emitEvents)
            {
                chargingStarted = !previous.IsCharging && next.IsCharging;
                chargingStopped = previous.IsCharging && !next.IsCharging;
                percentChanged = next.HasBattery &&
                                 next.BatteryPercent >= 0 &&
                                 next.BatteryPercent != previous.BatteryPercent;
            }

            if (_isStarted)
            {
                SyncChargingTimerLocked();
            }
        }

        if (chargingStarted)
        {
            OrbitLogger.Info(LogCategory, $"Charging started ({next.BatteryPercent}%).");
            ChargingStarted?.Invoke(next);
        }
        else if (chargingStopped)
        {
            OrbitLogger.Info(LogCategory, $"Charging stopped ({next.BatteryPercent}%).");
            ChargingStopped?.Invoke(next);
        }

        if (percentChanged)
        {
            BatteryPercentageChanged?.Invoke(next.BatteryPercent);
        }
    }

    private BatteryStateSnapshot SafeReadInitialState()
    {
        try
        {
            return SanitizeSnapshot(_powerReader(), fallbackPercent: -1);
        }
        catch
        {
            return new BatteryStateSnapshot(false, false, false, -1);
        }
    }

    private static BatteryStateSnapshot SanitizeSnapshot(BatteryStateSnapshot raw, int fallbackPercent)
    {
        if (!raw.HasBattery)
        {
            return new BatteryStateSnapshot(
                HasBattery: false,
                IsPluggedIn: raw.IsPluggedIn,
                IsCharging: false,
                BatteryPercent: -1);
        }

        int percent = raw.BatteryPercent is >= 0 and <= 100
            ? raw.BatteryPercent
            : fallbackPercent;

        return new BatteryStateSnapshot(
            HasBattery: true,
            IsPluggedIn: raw.IsPluggedIn,
            IsCharging: raw.IsCharging,
            BatteryPercent: percent);
    }

    private static BatteryStateSnapshot ReadSystemPowerStatus()
    {
        if (!GetSystemPowerStatus(out var power))
        {
            return new BatteryStateSnapshot(false, false, false, -1);
        }

        bool hasBattery = power.BatteryFlag != BatteryFlagUnknown &&
                          (power.BatteryFlag & BatteryFlagNoBattery) == 0;
        bool isPluggedIn = power.ACLineStatus == AcLineOnline;
        // On Windows laptops, BatteryFlag bit 8 (Charging) is often cleared at 95-100% or under OEM/Smart-Charging limits
        // even though external AC power is connected (ACLineStatus == 1).
        bool isCharging = hasBattery &&
                          (isPluggedIn || (power.BatteryFlag & BatteryFlagCharging) != 0);
        int percent = hasBattery && power.BatteryLifePercent <= 100
            ? power.BatteryLifePercent
            : -1;

        return new BatteryStateSnapshot(hasBattery, isPluggedIn, isCharging, percent);
    }

    private void SubscribePowerEvents()
    {
        if (_isPowerEventsSubscribed) return;
        try
        {
            SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
            _isPowerEventsSubscribed = true;
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Failed to subscribe to SystemEvents.PowerModeChanged: {ex.Message}");
        }
    }

    private void UnsubscribePowerEvents()
    {
        if (!_isPowerEventsSubscribed) return;
        try
        {
            SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        }
        catch { }
        _isPowerEventsSubscribed = false;
    }

    private void OnSystemPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.StatusChange)
        {
            NotifyPowerStatusChanged();
        }
    }

    private void SyncChargingTimerLocked()
    {
        if (_currentState.HasBattery)
        {
            var interval = _currentState.IsCharging ? ChargingPollInterval : BatteryPollInterval;
            if (_chargingPollTimer == null)
            {
                _chargingPollTimer = new System.Threading.Timer(
                    _ => NotifyPowerStatusChanged(),
                    null,
                    interval,
                    interval);
            }
            else
            {
                _chargingPollTimer.Change(interval, interval);
            }
        }
        else
        {
            StopChargingTimerLocked();
        }
    }

    private void StopChargingTimerLocked()
    {
        _chargingPollTimer?.Dispose();
        _chargingPollTimer = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            _isStarted = false;
            UnsubscribePowerEvents();
            StopChargingTimerLocked();
        }
    }
}
