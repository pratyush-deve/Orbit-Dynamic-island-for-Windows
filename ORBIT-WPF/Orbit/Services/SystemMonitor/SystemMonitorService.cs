using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Orbit.Core;

namespace Orbit.Services.SystemMonitor;

public sealed class SystemMonitorService : ISystemMonitorService
{
    private const string LogCategory = "SYSTEM_MONITOR";

    // Win32 FILETIME and GetSystemTimes for CPU utilization
    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong Value => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    // Win32 MEMORYSTATUSEX for RAM utilization
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    // PDH native imports for GPU utilization
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint PDH_MORE_DATA = 0x800007D2;

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr hCounter, uint dwFormat, ref uint lpdwBufferSize, ref uint lpdwItemCount, IntPtr ItemBuffer);

    [DllImport("pdh.dll", SetLastError = true)]
    private static extern uint PdhCloseQuery(IntPtr hQuery);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PDH_FMT_COUNTERVALUE_ITEM
    {
        public IntPtr szName;
        public uint CStatus;
        public double doubleValue;
    }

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

    public event Action<SystemMetrics>? MetricsUpdated;

    private readonly object _lock = new();
    private System.Threading.Timer? _samplingTimer;
    private bool _isMonitoring = false;

    // Cached hardware specs
    private string _cpuName = "Processor";
    private int _cpuCores = 8;
    private int _cpuThreads = 16;
    private float? _cpuTemp = null;

    private string _ramSpec = "DDR5 • 32 GB";
    private double _lastRamAvailableGb = 0.0;

    private string _networkName = "LAN Direct Link";
    private int? _wifiSignalDbm = null;
    private int? _wifiLatencyMs = null;
    private DateTime _lastPingTime = DateTime.MinValue;

    private string _gpuName = "Graphics";
    private long? _gpuVramMb = null;
    private float? _gpuTemp = null;
    private bool _hasSpecsInitialized = false;

    // Last sampled state
    private FILETIME _lastIdleTime;
    private FILETIME _lastKernelTime;
    private FILETIME _lastUserTime;
    private bool _hasCpuBaseline = false;
    private double _lastCpuPercent = 0.0;

    private double _lastRamUsedGb = 0.0;
    private double _lastRamTotalGb = 0.0;
    private int _lastRamPercent = 0;

    private long _lastRxBytes = 0;
    private long _lastTxBytes = 0;
    private DateTime _lastWifiSampleTime = DateTime.MinValue;
    private double _lastDownloadSpeedBps = 0.0;
    private double _lastUploadSpeedBps = 0.0;

    private IntPtr _pdhQuery = IntPtr.Zero;
    private IntPtr _pdhCounter = IntPtr.Zero;
    private double _lastGpuPercent = 0.0;

    public void StartMonitoring()
    {
        lock (_lock)
        {
            if (!_hasSpecsInitialized)
            {
                InitStaticHardwareSpecs();
                _hasSpecsInitialized = true;
            }

            if (_isMonitoring) return;
            _isMonitoring = true;

            OrbitLogger.Info(LogCategory, "Starting lightweight local system metrics sampling (~1s cadence)...");

            // Baseline CPU
            if (GetSystemTimes(out _lastIdleTime, out _lastKernelTime, out _lastUserTime))
            {
                _hasCpuBaseline = true;
            }

            // Baseline Wi-Fi
            InitWifiBaseline();

            // Baseline GPU
            InitGpuPdh();

            // Initial immediate sample
            SampleMetrics();

            // Set up ~1-second background sampling timer
            _samplingTimer = new System.Threading.Timer(OnTimerTick, null, 1000, 1000);
        }
    }

    public void StopMonitoring()
    {
        lock (_lock)
        {
            if (!_isMonitoring) return;
            _isMonitoring = false;

            OrbitLogger.Info(LogCategory, "Stopping system metrics sampling and releasing handles.");

            _samplingTimer?.Dispose();
            _samplingTimer = null;

            CleanupGpuPdh();
            _hasCpuBaseline = false;
            _lastWifiSampleTime = DateTime.MinValue;
            _lastRxBytes = 0;
            _lastTxBytes = 0;
        }
    }

    public SystemMetrics GetCurrentMetrics()
    {
        lock (_lock)
        {
            if (!_hasSpecsInitialized)
            {
                InitStaticHardwareSpecs();
                _hasSpecsInitialized = true;
            }

            if (_lastRamTotalGb <= 0)
            {
                SampleRam();
            }

            int batteryPercent = -1;
            bool isCharging = false;
            bool isOnBattery = false;

            if (GetSystemPowerStatus(out var power))
            {
                if (power.BatteryLifePercent <= 100)
                {
                    batteryPercent = power.BatteryLifePercent;
                }
                isCharging = (power.BatteryFlag & 8) != 0;
                isOnBattery = power.ACLineStatus == 0;
            }

            return new SystemMetrics(
                CpuUsagePercent: _lastCpuPercent,
                CpuName: _cpuName,
                CpuCores: _cpuCores,
                CpuThreads: _cpuThreads,
                CpuTemperature: _cpuTemp,
                RamUsedGb: _lastRamUsedGb,
                RamTotalGb: _lastRamTotalGb,
                RamAvailableGb: _lastRamAvailableGb,
                RamUsagePercent: _lastRamPercent,
                RamSpec: _ramSpec,
                NetworkName: _networkName,
                WifiDownloadSpeedBps: _lastDownloadSpeedBps,
                WifiUploadSpeedBps: _lastUploadSpeedBps,
                WifiSignalDbm: _wifiSignalDbm,
                WifiLatencyMs: _wifiLatencyMs,
                GpuUsagePercent: _lastGpuPercent,
                GpuName: _gpuName,
                GpuVramMb: _gpuVramMb,
                GpuTemperature: _gpuTemp,
                BatteryPercent: batteryPercent,
                IsCharging: isCharging,
                IsOnBattery: isOnBattery,
                TimestampMs: DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
    }

    private void InitStaticHardwareSpecs()
    {
        try
        {
            // 1. CPU
            string? rawCpu = (string?)Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null);
            if (!string.IsNullOrWhiteSpace(rawCpu))
            {
                rawCpu = rawCpu.Trim();
                if (rawCpu.Contains(" w/"))
                {
                    _cpuName = rawCpu.Substring(0, rawCpu.IndexOf(" w/")).Trim();
                }
                else
                {
                    _cpuName = rawCpu;
                }
            }

            _cpuThreads = Environment.ProcessorCount;
            _cpuCores = Math.Max(1, _cpuThreads / 2);

            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher("SELECT NumberOfCores FROM Win32_Processor");
                foreach (var obj in searcher.Get())
                {
                    if (obj["NumberOfCores"] is uint cores && cores > 0)
                    {
                        _cpuCores = (int)cores;
                        break;
                    }
                }
            }
            catch { }

            // 2. RAM spec
            var mem = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(mem))
            {
                double totalGb = Math.Round((double)mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 0);
                string memType = "DDR5";
                _ramSpec = $"{memType} • {(int)totalGb} GB";
            }

            // 3. GPU (Fast Registry lookup with fallback)
            try
            {
                string? driverDesc = (string?)Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000", "DriverDesc", null);
                object? memSize = Microsoft.Win32.Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000", "HardwareInformation.MemorySize", null);

                if (!string.IsNullOrWhiteSpace(driverDesc))
                {
                    if (driverDesc.Contains("Radeon") && rawCpu != null && rawCpu.Contains("780M"))
                    {
                        _gpuName = "AMD Radeon 780M";
                    }
                    else
                    {
                        _gpuName = driverDesc;
                    }
                }

                if (memSize is byte[] bytes && bytes.Length >= 4)
                {
                    uint sz = BitConverter.ToUInt32(bytes, 0);
                    _gpuVramMb = (long)(sz / (1024 * 1024));
                }
                else if (memSize is int i && i > 0)
                {
                    _gpuVramMb = (long)(i / (1024 * 1024));
                }
                else if (memSize is long l && l > 0)
                {
                    _gpuVramMb = l / (1024 * 1024);
                }
                else
                {
                    _gpuVramMb = 512; // Standard integrated allocation
                }
            }
            catch { }

            // 4. Initial Network details
            UpdateWifiDetails();
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Hardware spec initialization warning: {ex.Message}");
        }
    }

    private void UpdateWifiDetails()
    {
        try
        {
            var nic = GetActiveNetworkInterface();
            if (nic != null)
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                {
                    var psi = new System.Diagnostics.ProcessStartInfo("netsh", "wlan show interfaces")
                    {
                        RedirectStandardOutput = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc = System.Diagnostics.Process.Start(psi);
                    if (proc != null)
                    {
                        string output = proc.StandardOutput.ReadToEnd();
                        proc.WaitForExit(300);

                        var matchSsid = System.Text.RegularExpressions.Regex.Match(output, @"^\s*SSID\s*:\s*(.+)$", System.Text.RegularExpressions.RegexOptions.Multiline);
                        if (matchSsid.Success && !string.IsNullOrWhiteSpace(matchSsid.Groups[1].Value))
                        {
                            _networkName = matchSsid.Groups[1].Value.Trim();
                        }
                        else
                        {
                            _networkName = "Wi-Fi";
                        }

                        var matchRssi = System.Text.RegularExpressions.Regex.Match(output, @"^\s*Rssi\s*:\s*(-?\d+)", System.Text.RegularExpressions.RegexOptions.Multiline);
                        if (matchRssi.Success && int.TryParse(matchRssi.Groups[1].Value, out int rssi))
                        {
                            _wifiSignalDbm = rssi;
                        }
                        else
                        {
                            var matchSig = System.Text.RegularExpressions.Regex.Match(output, @"^\s*Signal\s*:\s*(\d+)%", System.Text.RegularExpressions.RegexOptions.Multiline);
                            if (matchSig.Success && int.TryParse(matchSig.Groups[1].Value, out int pct))
                            {
                                _wifiSignalDbm = (pct / 2) - 100;
                            }
                        }
                    }
                }
                else
                {
                    _networkName = "LAN Direct Link";
                    _wifiSignalDbm = null;
                }
            }

            if ((DateTime.UtcNow - _lastPingTime).TotalSeconds >= 3.0)
            {
                _lastPingTime = DateTime.UtcNow;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        using var ping = new System.Net.NetworkInformation.Ping();
                        var reply = ping.Send("1.1.1.1", 400);
                        if (reply.Status == IPStatus.Success)
                        {
                            _wifiLatencyMs = (int)reply.RoundtripTime;
                        }
                    }
                    catch
                    {
                        _wifiLatencyMs = null;
                    }
                });
            }
        }
        catch { }
    }

    private void OnTimerTick(object? state)
    {
        if (!_isMonitoring) return;
        SampleMetrics();
    }

    private void SampleMetrics()
    {
        try
        {
            SampleCpu();
            SampleRam();
            SampleWifi();
            SampleGpu();

            var metrics = GetCurrentMetrics();
            MetricsUpdated?.Invoke(metrics);
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"Metric sampling error: {ex.Message}");
        }
    }

    private void SampleCpu()
    {
        if (!GetSystemTimes(out var currentIdle, out var currentKernel, out var currentUser))
        {
            return;
        }

        if (_hasCpuBaseline)
        {
            ulong dIdle = currentIdle.Value - _lastIdleTime.Value;
            ulong dKernel = currentKernel.Value - _lastKernelTime.Value;
            ulong dUser = currentUser.Value - _lastUserTime.Value;
            ulong total = dKernel + dUser;

            if (total > 0 && dIdle <= total)
            {
                double idleFraction = (double)dIdle / total;
                double usage = (1.0 - idleFraction) * 100.0;
                _lastCpuPercent = Math.Clamp(Math.Round(usage, 1), 0.0, 100.0);
            }
        }
        else
        {
            _hasCpuBaseline = true;
        }

        _lastIdleTime = currentIdle;
        _lastKernelTime = currentKernel;
        _lastUserTime = currentUser;
    }

    private void SampleRam()
    {
        var mem = new MEMORYSTATUSEX();
        if (GlobalMemoryStatusEx(mem))
        {
            _lastRamTotalGb = Math.Round(mem.ullTotalPhys / (1024.0 * 1024.0 * 1024.0), 1);
            double usedBytes = (double)mem.ullTotalPhys - (double)mem.ullAvailPhys;
            _lastRamUsedGb = Math.Round(usedBytes / (1024.0 * 1024.0 * 1024.0), 1);
            _lastRamAvailableGb = Math.Round((double)mem.ullAvailPhys / (1024.0 * 1024.0 * 1024.0), 1);

            if (_lastRamTotalGb > 0)
            {
                _lastRamPercent = (int)Math.Clamp(Math.Round((_lastRamUsedGb / _lastRamTotalGb) * 100.0), 0, 100);
            }
            else
            {
                _lastRamPercent = (int)mem.dwMemoryLoad;
            }
        }
    }

    private void InitWifiBaseline()
    {
        try
        {
            var nic = GetActiveNetworkInterface();
            if (nic != null)
            {
                var stats = nic.GetIPv4Statistics();
                _lastRxBytes = stats.BytesReceived;
                _lastTxBytes = stats.BytesSent;
                _lastWifiSampleTime = DateTime.UtcNow;
            }
        }
        catch { }
    }

    private void SampleWifi()
    {
        try
        {
            var nic = GetActiveNetworkInterface();
            if (nic == null)
            {
                _lastDownloadSpeedBps = 0.0;
                _lastUploadSpeedBps = 0.0;
                return;
            }

            var stats = nic.GetIPv4Statistics();
            long currentRx = stats.BytesReceived;
            long currentTx = stats.BytesSent;
            DateTime now = DateTime.UtcNow;

            if (_lastWifiSampleTime != DateTime.MinValue)
            {
                double dt = (now - _lastWifiSampleTime).TotalSeconds;
                if (dt >= 0.4)
                {
                    if (_lastRxBytes > 0 && currentRx >= _lastRxBytes)
                    {
                        _lastDownloadSpeedBps = (currentRx - _lastRxBytes) / dt;
                    }
                    if (_lastTxBytes > 0 && currentTx >= _lastTxBytes)
                    {
                        _lastUploadSpeedBps = (currentTx - _lastTxBytes) / dt;
                    }
                }
            }

            _lastRxBytes = currentRx;
            _lastTxBytes = currentTx;
            _lastWifiSampleTime = now;
        }
        catch
        {
            _lastDownloadSpeedBps = 0.0;
            _lastUploadSpeedBps = 0.0;
        }
    }

    private static NetworkInterface? GetActiveNetworkInterface()
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces();

            // 1. Prefer active Wireless80211 Wi-Fi interface
            var wifi = interfaces.FirstOrDefault(n =>
                n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 &&
                n.OperationalStatus == OperationalStatus.Up);

            if (wifi != null) return wifi;

            // 2. Fallback to active Ethernet or any active non-loopback interface
            return interfaces.FirstOrDefault(n =>
                n.OperationalStatus == OperationalStatus.Up &&
                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel);
        }
        catch
        {
            return null;
        }
    }

    private void InitGpuPdh()
    {
        try
        {
            if (_pdhQuery != IntPtr.Zero) return;

            uint res = PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery);
            if (res == 0)
            {
                res = PdhAddEnglishCounter(_pdhQuery, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out _pdhCounter);
                if (res == 0)
                {
                    PdhCollectQueryData(_pdhQuery);
                }
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Warn(LogCategory, $"PDH GPU initialization: {ex.Message}");
        }
    }

    private void SampleGpu()
    {
        if (_pdhQuery == IntPtr.Zero || _pdhCounter == IntPtr.Zero) return;

        try
        {
            uint res = PdhCollectQueryData(_pdhQuery);
            if (res != 0) return;

            uint bufferSize = 0;
            uint itemCount = 0;
            res = PdhGetFormattedCounterArray(_pdhCounter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, IntPtr.Zero);
            if (res == PDH_MORE_DATA && bufferSize > 0)
            {
                IntPtr buffer = Marshal.AllocHGlobal((int)bufferSize);
                try
                {
                    res = PdhGetFormattedCounterArray(_pdhCounter, PDH_FMT_DOUBLE, ref bufferSize, ref itemCount, buffer);
                    if (res == 0)
                    {
                        double total = 0.0;
                        int itemSize = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM>();
                        for (int i = 0; i < itemCount; i++)
                        {
                            IntPtr itemPtr = IntPtr.Add(buffer, i * itemSize);
                            var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM>(itemPtr);
                            if (item.CStatus == 0 && item.doubleValue > 0)
                            {
                                total += item.doubleValue;
                            }
                        }
                        _lastGpuPercent = Math.Clamp(Math.Round(total, 1), 0.0, 100.0);
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch
        {
            // Safeguard
        }
    }

    private void CleanupGpuPdh()
    {
        try
        {
            if (_pdhQuery != IntPtr.Zero)
            {
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                _pdhCounter = IntPtr.Zero;
            }
        }
        catch { }
    }

    public void Dispose()
    {
        StopMonitoring();
    }
}

