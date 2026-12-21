using System.Net.NetworkInformation;
using LibreHardwareMonitor.Hardware;
using OpenFrontBase.Agent.Models;

namespace OpenFrontBase.Agent.Hardware;

/// <summary>
/// CZ: Čtení senzorů na Windows 11 pomocí knihovny LibreHardwareMonitorLib (MPL 2.0).
/// EN: Windows 11 sensor reader using LibreHardwareMonitorLib (MPL 2.0).
/// </summary>
public class WindowsHardwareReader : IHardwareReader {
    private const int BaseSystemPowerWatts = 35;
    private readonly Computer _computer;

    private long _prevNetRxBytes;
    private long _prevNetTxBytes;
    private DateTime _prevNetTime = DateTime.UtcNow;
    private string? _activeNetInterfaceId;
    private double _peakDlMbps = 0.0;
    private double _peakUlMbps = 0.0;

    public WindowsHardwareReader() {
        _computer = new Computer {
            IsCpuEnabled = true,
            IsGpuEnabled = true,
            IsMemoryEnabled = true,
            IsMotherboardEnabled = true,
            IsStorageEnabled = true,
            IsNetworkEnabled = true
        };
        _computer.Open();
    }

    private static bool IsDedicatedAmdGpu(string name) {
        if (string.IsNullOrWhiteSpace(name)) {
            return false;
        }

        // Typické názvy integrovaných AMD APU grafik (Ryzen 5600H, 680M, 780M, Vega 7/8 apod.)
        if (name.Contains("Cezanne", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Renoir", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Lucienne", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Barcelo", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Rembrandt", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Phoenix", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Picasso", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Raven", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("610M", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("660M", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("680M", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("740M", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("760M", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("780M", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("880M", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("890M", StringComparison.OrdinalIgnoreCase)) {
            return false;
        }

        // Dedikované AMD řady (RX, Pro, R9/R7/HD, Fury, VII, Vega 56/64, FirePro, Instinct)
        return name.Contains("RX ", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("R9 ", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("R7 ", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("HD ", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Fury", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Vega 56", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Vega 64", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Frontier", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("FirePro", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Instinct", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Radeon VII", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("Radeon Pro", StringComparison.OrdinalIgnoreCase);
    }

    private static int GetGpuPriority(IHardware hw) {
        if (hw.HardwareType == HardwareType.GpuNvidia) {
            return 4; // Dedikovaná NVIDIA má vždy nejvyšší prioritu před iGPU
        }
        if (hw.HardwareType == HardwareType.GpuAmd) {
            return IsDedicatedAmdGpu(hw.Name) ? 3 : 1;
        }
        if (hw.HardwareType == HardwareType.GpuIntel) {
            // Dedikované Intel Arc (A380/A750/A770/B580/Pro) vs. integrované HD/UHD/Iris/Arc Graphics
            bool isDedicatedArc = hw.Name.Contains("Arc A", StringComparison.OrdinalIgnoreCase) ||
                                  hw.Name.Contains("Arc B", StringComparison.OrdinalIgnoreCase) ||
                                  hw.Name.Contains("Arc Pro", StringComparison.OrdinalIgnoreCase);
            return isDedicatedArc ? 3 : 1;
        }
        return 0;
    }

    private IHardware? SelectPreferredGpu() {
        IHardware? best = null;
        int bestPriority = 0;

        foreach (IHardware hw in _computer.Hardware) {
            int priority = GetGpuPriority(hw);
            if (priority > bestPriority) {
                bestPriority = priority;
                best = hw;
            }
        }
        return best;
    }

    public SpecsMessage GetStaticSpecs() {
        string cpuVendor = "Unknown";
        string cpuName = "Windows CPU";
        string gpuVendor = "Unknown";
        string gpuName = "Windows GPU";
        string mbName = "Windows Motherboard";
        string ramName = "Windows RAM";
        string diskName = "Windows System Disk";

        foreach (IHardware hw in _computer.Hardware) {
            if (hw.HardwareType == HardwareType.Cpu) {
                cpuName = hw.Name;
                if (cpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase)) {
                    cpuVendor = "AMD";
                }
                else if (cpuName.Contains("Intel", StringComparison.OrdinalIgnoreCase)) {
                    cpuVendor = "Intel";
                }
            }
            else if (hw.HardwareType == HardwareType.Motherboard) {
                mbName = hw.Name;
            }
            else if (hw.HardwareType == HardwareType.Memory) {
                ramName = hw.Name;
            }
            else if (hw.HardwareType == HardwareType.Storage && diskName == "Windows System Disk") {
                diskName = hw.Name;
            }
        }

        IHardware? preferredGpu = SelectPreferredGpu();
        if (preferredGpu != null) {
            gpuName = preferredGpu.Name;
            gpuVendor = preferredGpu.HardwareType switch {
                HardwareType.GpuNvidia => "NVIDIA",
                HardwareType.GpuAmd => "AMD",
                HardwareType.GpuIntel => "Intel",
                _ => "Unknown"
            };
        }

        int diskTotalGb = 0;
        try {
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var drive = new DriveInfo(sysRoot);
            diskTotalGb = (int)Math.Round(drive.TotalSize / 1024.0 / 1024.0 / 1024.0);
        }
        catch {
            // Ignorujeme chybu čtení DriveInfo
        }

        return new SpecsMessage {
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            GpuVendor = gpuVendor,
            GpuName = gpuName,
            MotherboardName = mbName,
            RamName = ramName,
            RamTotalGb = (int)Math.Ceiling(GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 1024.0 / 1024.0 / 1024.0),
            DiskName = diskName,
            DiskTotalGb = diskTotalGb,
            NetName = DetectNetworkAdapterName()
        };
    }

    private enum WinNetKind {
        Other,
        Wifi,
        Wired
    }

    private sealed record WinNetCandidate(
        NetworkInterface Nic,
        WinNetKind Kind,
        bool IsVirtual,
        bool IsUp,
        bool HasDefaultGateway,
        long RxBytes,
        long TxBytes) {
        public long TotalBytes => RxBytes + TxBytes;
    }

    private static bool IsVirtualWindowsAdapter(NetworkInterface nic) {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) {
            return true;
        }

        string text = $"{nic.Name} {nic.Description}";
        return text.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("vEthernet", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("VMware", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("WSL", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Loopback", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("TAP-Windows", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("WireGuard", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Tailscale", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Npcap", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("Pseudo", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// CZ: Vybere nejlepší síťové rozhraní na Windows: aktivní drátové -> aktivní Wi-Fi -> jiné aktivní a pracující rozhraní.
    /// EN: Selects the best network interface on Windows: active wired -> active Wi-Fi -> other active working interface.
    /// </summary>
    private static WinNetCandidate? SelectPreferredWindowsNetInterface(bool requireActive) {
        var candidates = new List<WinNetCandidate>();
        try {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) {
                    continue;
                }

                try {
                    bool isVirtual = IsVirtualWindowsAdapter(nic);
                    WinNetKind kind = nic.NetworkInterfaceType switch {
                        NetworkInterfaceType.Wireless80211 => WinNetKind.Wifi,
                        NetworkInterfaceType.Ethernet or
                        NetworkInterfaceType.GigabitEthernet or
                        NetworkInterfaceType.FastEthernetT or
                        NetworkInterfaceType.FastEthernetFx or
                        NetworkInterfaceType.Ethernet3Megabit => isVirtual ? WinNetKind.Other : WinNetKind.Wired,
                        _ => WinNetKind.Other
                    };

                    bool isUp = nic.OperationalStatus == OperationalStatus.Up;
                    bool hasGateway = false;
                    try {
                        hasGateway = nic.GetIPProperties().GatewayAddresses.Count > 0;
                    }
                    catch { }

                    long rx = 0;
                    long tx = 0;
                    try {
                        var stats = nic.GetIPStatistics();
                        rx = stats.BytesReceived;
                        tx = stats.BytesSent;
                    }
                    catch { }

                    candidates.Add(new WinNetCandidate(
                        Nic: nic,
                        Kind: kind,
                        IsVirtual: isVirtual,
                        IsUp: isUp,
                        HasDefaultGateway: hasGateway,
                        RxBytes: rx,
                        TxBytes: tx));
                }
                catch { }
            }
        }
        catch {
            return null;
        }

        static int GetPriorityScore(WinNetCandidate c) {
            if (c.IsUp && c.HasDefaultGateway) {
                if (c.Kind == WinNetKind.Wired) return 100;
                if (c.Kind == WinNetKind.Wifi) return 90;
                if (!c.IsVirtual) return 80;
                return 70;
            }
            if (c.IsUp) {
                bool hasTraffic = c.TotalBytes > 0;
                if (c.Kind == WinNetKind.Wired) return hasTraffic ? 65 : 60;
                if (c.Kind == WinNetKind.Wifi) return hasTraffic ? 55 : 50;
                if (!c.IsVirtual) return hasTraffic ? 45 : 40;
                return hasTraffic ? 35 : 30;
            }
            if (c.Kind == WinNetKind.Wired) return 20;
            if (c.Kind == WinNetKind.Wifi) return 15;
            if (!c.IsVirtual) return 10;
            return 0;
        }

        return candidates
            .Where(c => !requireActive || c.IsUp)
            .OrderByDescending(GetPriorityScore)
            .ThenByDescending(c => c.TotalBytes)
            .FirstOrDefault();
    }

    private static string DetectNetworkAdapterName() {
        try {
            var best = SelectPreferredWindowsNetInterface(requireActive: false);
            if (best != null) {
                return !string.IsNullOrWhiteSpace(best.Nic.Description) ? best.Nic.Description : best.Nic.Name;
            }
        }
        catch { }
        return "Network";
    }

    public StatMessage GetCurrentTelemetry() {
        var now = DateTime.Now;
        var stat = new StatMessage {
            Time = now.ToString("HH:mm:ss"),
            Date = now.ToString("dd.MM.yyyy"),
            ScreenOn = true
        };

        IHardware? preferredGpu = SelectPreferredGpu();

        foreach (IHardware hw in _computer.Hardware) {
            if (GetGpuPriority(hw) > 0 && hw != preferredGpu) {
                continue;
            }

            hw.Update();

            if (hw.HardwareType == HardwareType.Cpu) {
                foreach (ISensor s in hw.Sensors) {
                    if (s.SensorType == SensorType.Load && s.Name.Contains("Total")) {
                        stat.Cpu.Load = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Temperature && (s.Name.Contains("Package") || s.Name.Contains("Tctl") || s.Name.Contains("Core"))) {
                        stat.Cpu.Temp = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Clock && s.Name.Contains("Core #1")) {
                        stat.Cpu.Freq = Math.Round((s.Value ?? 0) / 1000.0, 2);
                    }
                    else if (s.SensorType == SensorType.Power && s.Name.Contains("Package")) {
                        stat.Cpu.PowerWatts = (int)Math.Round(s.Value ?? 0);
                    }
                }
            }
            else if (hw.HardwareType == HardwareType.Motherboard || hw.HardwareType == HardwareType.Cooler) {
                foreach (ISensor s in hw.Sensors) {
                    if (s.SensorType == SensorType.Fan && (s.Value ?? 0) > 0) {
                        if (s.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase) || stat.Cpu.FanRpm == 0) {
                            stat.Cpu.FanRpm = (int)Math.Round(s.Value ?? 0);
                        }
                    }
                }
                foreach (IHardware sub in hw.SubHardware) {
                    sub.Update();
                    foreach (ISensor s in sub.Sensors) {
                        if (s.SensorType == SensorType.Fan && (s.Value ?? 0) > 0) {
                            if (s.Name.Contains("CPU", StringComparison.OrdinalIgnoreCase) || stat.Cpu.FanRpm == 0) {
                                stat.Cpu.FanRpm = (int)Math.Round(s.Value ?? 0);
                            }
                        }
                    }
                }
            }
            else if (hw == preferredGpu) {
                foreach (ISensor s in hw.Sensors) {
                    if (s.SensorType == SensorType.Load && s.Name.Contains("Core")) {
                        stat.Gpu.Load = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Temperature && s.Name.Contains("Core")) {
                        stat.Gpu.Temp = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Clock && s.Name.Contains("Core")) {
                        stat.Gpu.Freq = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Control && s.Name.Contains("Fan")) {
                        stat.Gpu.FanPercent = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Fan && s.Name.Contains("Fan")) {
                        stat.Gpu.FanRpm = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Power && (s.Name.Contains("Package") || (s.Name.Contains("Power") && stat.Gpu.PowerWatts == 0))) {
                        stat.Gpu.PowerWatts = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.SmallData && s.Name.Contains("GPU Memory Used")) {
                        stat.Gpu.VramUsedMb = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.SmallData && s.Name.Contains("GPU Memory Total")) {
                        stat.Gpu.VramTotalMb = (int)Math.Round(s.Value ?? 0);
                    }
                }
            }
            else if (hw.HardwareType == HardwareType.Memory) {
                foreach (ISensor s in hw.Sensors) {
                    if (s.SensorType == SensorType.Load && s.Name == "Memory") {
                        stat.Ram.Load = (int)Math.Round(s.Value ?? 0);
                    }
                    else if (s.SensorType == SensorType.Data && s.Name == "Memory Used") {
                        stat.Ram.UsedMb = (int)Math.Round((s.Value ?? 0) * 1024);
                    }
                }
            }
            else if (hw.HardwareType == HardwareType.Storage && stat.Disk.Temp == 0) {
                foreach (ISensor s in hw.Sensors) {
                    if (s.SensorType == SensorType.Temperature) {
                        stat.Disk.Temp = (int)Math.Round(s.Value ?? 0);
                        break;
                    }
                }
            }
        }

        try {
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            var drive = new DriveInfo(sysRoot);
            long total = drive.TotalSize;
            long used = total - drive.AvailableFreeSpace;
            if (total > 0) {
                stat.Disk.UsedGb = (int)Math.Round(used / 1024.0 / 1024.0 / 1024.0);
                stat.Disk.UsedPercent = (int)Math.Round((double)used / total * 100.0);
            }
        }
        catch {
            // Ignorujeme chybu čtení kapacity disku
        }

        stat.Net = ReadNetworkSpeed();
        stat.Agent = HermesStatusReader.ReadStatus();

        stat.PcPowerWatts = stat.Cpu.PowerWatts + stat.Gpu.PowerWatts + BaseSystemPowerWatts;
        return stat;
    }

    private NetStats ReadNetworkSpeed() {
        try {
            var active = SelectPreferredWindowsNetInterface(requireActive: true);
            if (active == null) {
                _activeNetInterfaceId = null;
                _prevNetRxBytes = 0;
                _prevNetTxBytes = 0;
                _prevNetTime = DateTime.UtcNow;
                return new NetStats {
                    DownloadPeak = _peakDlMbps,
                    UploadPeak = _peakUlMbps
                };
            }

            long rxTotal = active.RxBytes;
            long txTotal = active.TxBytes;
            var now = DateTime.UtcNow;

            if (!string.Equals(_activeNetInterfaceId, active.Nic.Id, StringComparison.Ordinal)) {
                _activeNetInterfaceId = active.Nic.Id;
                _prevNetRxBytes = rxTotal;
                _prevNetTxBytes = txTotal;
                _prevNetTime = now;
                return new NetStats {
                    DownloadPeak = _peakDlMbps,
                    UploadPeak = _peakUlMbps
                };
            }

            double seconds = (now - _prevNetTime).TotalSeconds;
            double dlMbps = 0.0;
            double ulMbps = 0.0;

            if (seconds > 0 && _prevNetRxBytes > 0) {
                // (bytes * 8) / (1024 * 1024 * seconds) = megabits per second
                dlMbps = Math.Round(Math.Max(0.0, (rxTotal - _prevNetRxBytes) * 8.0 / 1024.0 / 1024.0 / seconds), 1);
                ulMbps = Math.Round(Math.Max(0.0, (txTotal - _prevNetTxBytes) * 8.0 / 1024.0 / 1024.0 / seconds), 1);
            }

            if (dlMbps > _peakDlMbps) _peakDlMbps = dlMbps;
            if (ulMbps > _peakUlMbps) _peakUlMbps = ulMbps;

            _prevNetRxBytes = rxTotal;
            _prevNetTxBytes = txTotal;
            _prevNetTime = now;

            return new NetStats {
                DownloadKbps = dlMbps,
                UploadKbps = ulMbps,
                DownloadPeak = _peakDlMbps,
                UploadPeak = _peakUlMbps
            };
        }
        catch {
            return new NetStats();
        }
    }

    public void Dispose() {
        _computer.Close();
    }
}
