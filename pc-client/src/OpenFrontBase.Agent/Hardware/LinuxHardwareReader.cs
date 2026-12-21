using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using OpenFrontBase.Agent.Models;

namespace OpenFrontBase.Agent.Hardware;

/// <summary>
/// CZ: Čtení senzorů na Linuxu přes /proc, /sys/class/hwmon, RAPL, nvidia-smi, amdgpu a nouveau sysfs.
/// EN: Linux sensor reader using /proc, /sys/class/hwmon, RAPL, nvidia-smi, amdgpu, and nouveau sysfs.
/// </summary>
public class LinuxHardwareReader : IHardwareReader {
    private enum GpuBackend {
        Unknown,
        NvidiaSmi, // Moderní NVIDIA s proprietárním ovladačem / Modern NVIDIA with proprietary driver
        AmdSysfs,  // Moderní AMD s ovladačem amdgpu / Modern AMD with amdgpu driver
        Nouveau    // Starší NVIDIA s open-source ovladačem nouveau / Legacy NVIDIA with nouveau driver
    }

    private const int BaseSystemPowerWatts = 35;

    private ulong _prevCpuIdle;
    private ulong _prevCpuTotal;

    private long _prevCpuEnergyUj;
    private DateTime _prevCpuEnergyTime = DateTime.UtcNow;

    private long _prevNetRxBytes;
    private long _prevNetTxBytes;
    private DateTime _prevNetTime = DateTime.UtcNow;
    private string? _activeNetInterface;
    private double _peakDlMbps = 0.0;
    private double _peakUlMbps = 0.0;

    private readonly string? _cpuTempFile;
    private string? _cpuFanFile;
    private readonly string? _cpuEnergyFile;
    private readonly string? _diskTempFile;
    private readonly GpuBackend _gpuBackend;
    private readonly int _nouveauVramTotalMb;
    private readonly SpecsMessage _cachedSpecs;

    public LinuxHardwareReader() {
        _cpuTempFile = FindCpuTempFile();
        _cpuFanFile = FindCpuFanFile();
        _cpuEnergyFile = FindCpuRaplFile();
        _diskTempFile = FindNvmeTempFile();
        _gpuBackend = DetectGpuBackend();
        _nouveauVramTotalMb = _gpuBackend == GpuBackend.Nouveau ? TryReadNouveauVramTotalMb() : 0;
        _cachedSpecs = ReadStaticSpecsInternal();

        ReadCpuLoad();
        ReadCpuPowerWatts();
        ReadNetworkSpeed();
    }

    public SpecsMessage GetStaticSpecs() {
        _cachedSpecs.NetName = DetectNetworkAdapterName();
        return _cachedSpecs;
    }

    public StatMessage GetCurrentTelemetry() {
        if (_cpuFanFile == null || !File.Exists(_cpuFanFile)) {
            _cpuFanFile = FindCpuFanFile();
        }

        var now = DateTime.Now;
        var cpu = new CpuStats {
            Load = ReadCpuLoad(),
            Temp = ReadSensorMilliValue(_cpuTempFile),
            Freq = Math.Round(ReadCpuFreqMhz() / 1000.0, 2),
            FanRpm = ReadRawIntFile(_cpuFanFile),
            PowerWatts = ReadCpuPowerWatts()
        };

        var gpu = ReadGpuStats();
        int totalPowerW = cpu.PowerWatts + gpu.PowerWatts + BaseSystemPowerWatts;

        return new StatMessage {
            Time = now.ToString("HH:mm:ss"),
            Date = now.ToString("dd.MM.yyyy"),
            PcPowerWatts = totalPowerW,
            Cpu = cpu,
            Gpu = gpu,
            Ram = ReadRamStats(),
            Disk = ReadSystemDiskStats(),
            Net = ReadNetworkSpeed(),
            Agent = HermesStatusReader.ReadStatus(),
            ScreenOn = true
        };
    }

    private SpecsMessage ReadStaticSpecsInternal() {
        string cpuName = "Linux CPU";
        string cpuVendor = "Unknown";
        try {
            foreach (string line in File.ReadLines("/proc/cpuinfo")) {
                if (line.StartsWith("vendor_id", StringComparison.OrdinalIgnoreCase)) {
                    string rawVendor = line.Split(':').Last().Trim();
                    cpuVendor = rawVendor switch {
                        "AuthenticAMD" => "AMD",
                        "GenuineIntel" => "Intel",
                        _ => rawVendor
                    };
                }
                else if (line.StartsWith("model name", StringComparison.OrdinalIgnoreCase)) {
                    cpuName = line.Split(':').Last().Trim();
                    break;
                }
            }
        }
        catch {
            // Fallback na výchozí hodnoty
        }

        int totalRamGb = 0;
        try {
            foreach (string line in File.ReadLines("/proc/meminfo")) {
                if (line.StartsWith("MemTotal:")) {
                    long kb = ParseMemInfoKb(line);
                    totalRamGb = (int)Math.Ceiling(kb / 1024.0 / 1024.0);
                    break;
                }
            }
        }
        catch {
            // Fallback na 0 GB
        }

        (string gpuVendor, string gpuName) = DetectLinuxGpuIdentity();
        string mbName = ReadMotherboardName();
        (string diskName, int diskTotalGb) = DetectSystemDiskIdentity();

        return new SpecsMessage {
            CpuVendor = cpuVendor,
            CpuName = cpuName,
            GpuVendor = gpuVendor,
            GpuName = gpuName,
            MotherboardName = mbName,
            RamName = ReadLinuxRamName(totalRamGb),
            RamTotalGb = totalRamGb,
            DiskName = diskName,
            DiskTotalGb = diskTotalGb,
            NetName = DetectNetworkAdapterName()
        };
    }

    private enum LinuxNetKind {
        Other,
        Wifi,
        Wired
    }

    private sealed record LinuxNetCandidate(
        string Name,
        LinuxNetKind Kind,
        bool IsVirtual,
        bool IsUp,
        bool HasDefaultGateway,
        long TotalBytes,
        long RxBytes,
        long TxBytes);

    private static bool IsVirtualLinuxInterface(string name) {
        return name == "lo" ||
               name.StartsWith("docker", StringComparison.Ordinal) ||
               name.StartsWith("br-", StringComparison.Ordinal) ||
               name.StartsWith("veth", StringComparison.Ordinal) ||
               name.StartsWith("virbr", StringComparison.Ordinal) ||
               name.StartsWith("vmnet", StringComparison.Ordinal) ||
               name.StartsWith("vboxnet", StringComparison.Ordinal) ||
               name.StartsWith("cni", StringComparison.Ordinal) ||
               name.StartsWith("flannel", StringComparison.Ordinal) ||
               name.StartsWith("podman", StringComparison.Ordinal) ||
               name.StartsWith("tailscale", StringComparison.Ordinal) ||
               name.StartsWith("wg", StringComparison.Ordinal) ||
               name.StartsWith("tun", StringComparison.Ordinal) ||
               name.StartsWith("tap", StringComparison.Ordinal) ||
               name.StartsWith("zt", StringComparison.Ordinal) ||
               name.StartsWith("dummy", StringComparison.Ordinal);
    }

    private static HashSet<string> ReadDefaultGatewayInterfaces() {
        var result = new HashSet<string>(StringComparer.Ordinal);
        try {
            if (File.Exists("/proc/net/route")) {
                foreach (string line in File.ReadLines("/proc/net/route").Skip(1)) {
                    string[] parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4 && parts[1] == "00000000") {
                        // Flag 0x1 = RTF_UP
                        if (int.TryParse(parts[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int flags) && (flags & 0x1) != 0) {
                            result.Add(parts[0].Trim());
                        }
                    }
                }
            }
        }
        catch { }

        try {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces()) {
                if (nic.OperationalStatus == OperationalStatus.Up &&
                    nic.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                    nic.GetIPProperties().GatewayAddresses.Count > 0) {
                    result.Add(nic.Name);
                }
            }
        }
        catch { }

        return result;
    }

    private static Dictionary<string, (long Rx, long Tx)> ReadProcNetDevBytes() {
        var map = new Dictionary<string, (long Rx, long Tx)>(StringComparer.Ordinal);
        try {
            foreach (string line in File.ReadLines("/proc/net/dev").Skip(2)) {
                string trimmed = line.Trim();
                int colonIdx = trimmed.IndexOf(':');
                if (colonIdx <= 0) {
                    continue;
                }

                string ifaceName = trimmed[..colonIdx].Trim();
                string[] stats = trimmed[(colonIdx + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (stats.Length >= 9 &&
                    long.TryParse(stats[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long rx) &&
                    long.TryParse(stats[8], NumberStyles.Integer, CultureInfo.InvariantCulture, out long tx)) {
                    map[ifaceName] = (rx, tx);
                }
            }
        }
        catch { }
        return map;
    }

    /// <summary>
    /// CZ: Vybere nejlepší síťové rozhraní: priorita aktivní drátové -> aktivní Wi-Fi -> jiné aktivní a pracující rozhraní.
    /// EN: Selects the best network interface: active wired -> active Wi-Fi -> other active working interface.
    /// </summary>
    private static LinuxNetCandidate? SelectPreferredLinuxNetInterface(bool requireActive) {
        const string netDir = "/sys/class/net";
        if (!Directory.Exists(netDir)) {
            return null;
        }

        var gatewayIfaces = ReadDefaultGatewayInterfaces();
        var bytesMap = ReadProcNetDevBytes();
        var candidates = new List<LinuxNetCandidate>();

        foreach (string ifaceDir in Directory.GetDirectories(netDir)) {
            string name = Path.GetFileName(ifaceDir);
            if (name == "lo") {
                continue;
            }

            try {
                bool isVirtual = IsVirtualLinuxInterface(name);
                bool isWifi = Directory.Exists(Path.Combine(ifaceDir, "wireless")) ||
                              name.StartsWith("wl", StringComparison.Ordinal);

                bool isWired = false;
                if (!isWifi && !isVirtual) {
                    if (name.StartsWith("en", StringComparison.Ordinal) ||
                        name.StartsWith("eth", StringComparison.Ordinal)) {
                        isWired = true;
                    }
                    else if (Directory.Exists(Path.Combine(ifaceDir, "device"))) {
                        string typeFile = Path.Combine(ifaceDir, "type");
                        if (File.Exists(typeFile) && File.ReadAllText(typeFile).Trim() == "1") {
                            isWired = true;
                        }
                    }
                }

                LinuxNetKind kind = isWired ? LinuxNetKind.Wired : (isWifi ? LinuxNetKind.Wifi : LinuxNetKind.Other);

                string operFile = Path.Combine(ifaceDir, "operstate");
                string operState = File.Exists(operFile) ? File.ReadAllText(operFile).Trim().ToLowerInvariant() : "";
                string carrierFile = Path.Combine(ifaceDir, "carrier");
                string carrier = "";
                try {
                    if (File.Exists(carrierFile)) {
                        carrier = File.ReadAllText(carrierFile).Trim();
                    }
                }
                catch {
                    // carrier soubor vrací EINVAL, když je rozhraní administrativně dole
                }

                bool isUp = operState == "up" || (operState == "unknown" && carrier == "1");
                bool hasGateway = gatewayIfaces.Contains(name);

                long rx = 0;
                long tx = 0;
                if (bytesMap.TryGetValue(name, out var counters)) {
                    rx = counters.Rx;
                    tx = counters.Tx;
                }

                candidates.Add(new LinuxNetCandidate(
                    Name: name,
                    Kind: kind,
                    IsVirtual: isVirtual,
                    IsUp: isUp,
                    HasDefaultGateway: hasGateway,
                    TotalBytes: rx + tx,
                    RxBytes: rx,
                    TxBytes: tx));
            }
            catch {
                // Ignorujeme chybu čtení konkrétního rozhraní
            }
        }

        static int GetPriorityScore(LinuxNetCandidate c) {
            if (c.IsUp && c.HasDefaultGateway) {
                if (c.Kind == LinuxNetKind.Wired) return 100;
                if (c.Kind == LinuxNetKind.Wifi) return 90;
                if (!c.IsVirtual) return 80;
                return 70;
            }
            if (c.IsUp) {
                bool hasTraffic = c.TotalBytes > 0;
                if (c.Kind == LinuxNetKind.Wired) return hasTraffic ? 65 : 60;
                if (c.Kind == LinuxNetKind.Wifi) return hasTraffic ? 55 : 50;
                if (!c.IsVirtual) return hasTraffic ? 45 : 40;
                return hasTraffic ? 35 : 30;
            }
            // Neaktivní fallback (jen pro název při offline stavu)
            if (c.Kind == LinuxNetKind.Wired) return 20;
            if (c.Kind == LinuxNetKind.Wifi) return 15;
            if (!c.IsVirtual) return 10;
            return 0;
        }

        return candidates
            .Where(c => !requireActive || c.IsUp || c.HasDefaultGateway)
            .OrderByDescending(GetPriorityScore)
            .ThenByDescending(c => c.TotalBytes)
            .FirstOrDefault();
    }

    private static string DetectNetworkAdapterName() {
        try {
            var best = SelectPreferredLinuxNetInterface(requireActive: false);
            if (best != null) {
                return best.Kind switch {
                    LinuxNetKind.Wired => $"Ethernet ({best.Name})",
                    LinuxNetKind.Wifi => $"Wi-Fi ({best.Name})",
                    _ => best.Name
                };
            }
        }
        catch { }
        return "Network";
    }

    private static (string Name, int TotalGb) DetectSystemDiskIdentity() {
        int totalGb = 0;
        try {
            var rootDrive = new DriveInfo("/");
            totalGb = (int)Math.Round(rootDrive.TotalSize / 1024.0 / 1024.0 / 1024.0);
        }
        catch {
            // Ignorujeme chybu čtení DriveInfo
        }

        try {
            string? rootDev = null;
            foreach (string line in File.ReadLines("/proc/mounts")) {
                string[] parts = line.Split(' ');
                if (parts.Length >= 2 && parts[1] == "/" && parts[0].StartsWith("/dev/")) {
                    rootDev = Path.GetFileName(parts[0]);
                    break;
                }
            }

            if (!string.IsNullOrEmpty(rootDev)) {
                string baseDisk = rootDev;
                if (baseDisk.StartsWith("nvme") && baseDisk.Contains('p')) {
                    baseDisk = baseDisk[..baseDisk.LastIndexOf('p')];
                }
                else {
                    baseDisk = new string(baseDisk.TakeWhile(c => !char.IsDigit(c)).ToArray());
                }

                string modelPath = $"/sys/class/block/{baseDisk}/device/model";
                if (File.Exists(modelPath)) {
                    string model = File.ReadAllText(modelPath).Trim();
                    if (!string.IsNullOrEmpty(model)) {
                        return (model, totalGb);
                    }
                }
            }

            foreach (string dir in Directory.GetDirectories("/sys/class/block")) {
                string modelFile = Path.Combine(dir, "device", "model");
                if (File.Exists(modelFile)) {
                    string model = File.ReadAllText(modelFile).Trim();
                    if (!string.IsNullOrEmpty(model)) {
                        return (model, totalGb);
                    }
                }
            }
        }
        catch {
            // Fallback na obecný název disku
        }

        return ("Linux System Disk", totalGb);
    }

    private DiskStats ReadSystemDiskStats() {
        int usedPct = 0;
        int usedGb = 0;
        try {
            var rootDrive = new DriveInfo("/");
            long total = rootDrive.TotalSize;
            long used = total - rootDrive.AvailableFreeSpace;
            if (total > 0) {
                usedGb = (int)Math.Round(used / 1024.0 / 1024.0 / 1024.0);
                usedPct = (int)Math.Round((double)used / total * 100.0);
            }
        }
        catch {
            // Ignorujeme chybu čtení kapacity disku
        }

        return new DiskStats {
            UsedPercent = usedPct,
            UsedGb = usedGb,
            Temp = ReadSensorMilliValue(_diskTempFile)
        };
    }

    private int ReadCpuLoad() {
        try {
            string? firstLine = File.ReadLines("/proc/stat").FirstOrDefault();
            if (firstLine == null || !firstLine.StartsWith("cpu ")) {
                return 0;
            }

            string[] parts = firstLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            ulong user = ulong.Parse(parts[1]);
            ulong nice = ulong.Parse(parts[2]);
            ulong system = ulong.Parse(parts[3]);
            ulong idle = ulong.Parse(parts[4]);
            ulong iowait = parts.Length > 5 ? ulong.Parse(parts[5]) : 0;
            ulong irq = parts.Length > 6 ? ulong.Parse(parts[6]) : 0;
            ulong softirq = parts.Length > 7 ? ulong.Parse(parts[7]) : 0;
            ulong steal = parts.Length > 8 ? ulong.Parse(parts[8]) : 0;

            ulong idleAll = idle + iowait;
            ulong total = idleAll + user + nice + system + irq + softirq + steal;

            ulong totalDelta = total - _prevCpuTotal;
            ulong idleDelta = idleAll - _prevCpuIdle;

            _prevCpuTotal = total;
            _prevCpuIdle = idleAll;

            if (totalDelta == 0) {
                return 0;
            }

            double usage = (double)(totalDelta - idleDelta) / totalDelta * 100.0;
            return (int)Math.Clamp(Math.Round(usage), 0, 100);
        }
        catch {
            return 0;
        }
    }

    private static string? FindCpuTempFile() {
        const string hwmonBase = "/sys/class/hwmon";
        if (!Directory.Exists(hwmonBase)) {
            return null;
        }

        foreach (string dir in Directory.GetDirectories(hwmonBase)) {
            string nameFile = Path.Combine(dir, "name");
            if (!File.Exists(nameFile)) {
                continue;
            }

            string sensorName = File.ReadAllText(nameFile).Trim().ToLowerInvariant();
            if (sensorName is "k10temp" or "zenpower" or "coretemp" or "cpu_thermal") {
                string tempFile = Path.Combine(dir, "temp1_input");
                if (File.Exists(tempFile)) {
                    return tempFile;
                }
            }
        }
        return null;
    }

    private static string? FindCpuFanFile() {
        const string hwmonBase = "/sys/class/hwmon";
        if (!Directory.Exists(hwmonBase)) {
            return null;
        }

        string? fallbackFan = null;

        foreach (string dir in Directory.GetDirectories(hwmonBase)) {
            string nameFile = Path.Combine(dir, "name");
            string sensorName = File.Exists(nameFile) ? File.ReadAllText(nameFile).Trim().ToLowerInvariant() : "";
            if (sensorName is "amdgpu" or "nouveau" or "nvidia") {
                continue;
            }

            try {
                var fanInputs = Directory.GetFiles(dir, "fan*_input");
                foreach (string fanFile in fanInputs) {
                    string labelFile = fanFile.Replace("_input", "_label");
                    if (File.Exists(labelFile)) {
                        string label = File.ReadAllText(labelFile).Trim().ToLowerInvariant();
                        if (label.Contains("cpu")) {
                            return fanFile;
                        }
                    }

                    fallbackFan ??= fanFile;
                }
            }
            catch {
                // Ignorovat případnou chybu přístupových práv
            }
        }
        return fallbackFan;
    }

    private static string? FindNvmeTempFile() {
        const string hwmonBase = "/sys/class/hwmon";
        if (!Directory.Exists(hwmonBase)) {
            return null;
        }

        foreach (string dir in Directory.GetDirectories(hwmonBase)) {
            string nameFile = Path.Combine(dir, "name");
            if (!File.Exists(nameFile)) {
                continue;
            }

            string sensorName = File.ReadAllText(nameFile).Trim().ToLowerInvariant();
            if (sensorName is "nvme" or "drivetemp") {
                string tempFile = Path.Combine(dir, "temp1_input");
                if (File.Exists(tempFile)) {
                    return tempFile;
                }
            }
        }
        return null;
    }

    private static string? FindCpuRaplFile() {
        const string raplPath = "/sys/class/powercap/intel-rapl:0/energy_uj";
        if (File.Exists(raplPath)) {
            return raplPath;
        }
        return null;
    }

    private int ReadCpuPowerWatts() {
        if (_cpuEnergyFile == null) {
            return 0;
        }

        try {
            long currentUj = long.Parse(File.ReadAllText(_cpuEnergyFile).Trim());
            var now = DateTime.UtcNow;
            double seconds = (now - _prevCpuEnergyTime).TotalSeconds;

            int watts = 0;
            if (seconds > 0 && _prevCpuEnergyUj > 0 && currentUj >= _prevCpuEnergyUj) {
                double deltaJoules = (currentUj - _prevCpuEnergyUj) / 1_000_000.0;
                watts = (int)Math.Round(deltaJoules / seconds);
            }

            _prevCpuEnergyUj = currentUj;
            _prevCpuEnergyTime = now;
            return Math.Clamp(watts, 0, 500);
        }
        catch {
            return 0;
        }
    }

    private static int ReadSensorMilliValue(string? filePath) {
        if (filePath == null || !File.Exists(filePath)) {
            return 0;
        }

        try {
            return int.Parse(File.ReadAllText(filePath).Trim()) / 1000;
        }
        catch {
            return 0;
        }
    }

    private static int ReadRawIntFile(string? filePath) {
        if (filePath == null || !File.Exists(filePath)) {
            return 0;
        }

        try {
            return int.Parse(File.ReadAllText(filePath).Trim());
        }
        catch {
            return 0;
        }
    }

    private static int ReadCpuFreqMhz() {
        const string freqPath = "/sys/devices/system/cpu/cpu0/cpufreq/scaling_cur_freq";
        try {
            if (File.Exists(freqPath)) {
                return int.Parse(File.ReadAllText(freqPath).Trim()) / 1000;
            }
        }
        catch {
            // Ignorujeme chybu čtení frekvence
        }
        return 0;
    }

    private static RamStats ReadRamStats() {
        try {
            long totalKb = 0;
            long availKb = 0;

            foreach (string line in File.ReadLines("/proc/meminfo")) {
                if (line.StartsWith("MemTotal:")) {
                    totalKb = ParseMemInfoKb(line);
                }
                else if (line.StartsWith("MemAvailable:")) {
                    availKb = ParseMemInfoKb(line);
                    break;
                }
            }

            if (totalKb > 0) {
                long usedKb = totalKb - availKb;
                int usedMb = (int)(usedKb / 1024);
                int loadPercent = (int)Math.Round((double)usedKb / totalKb * 100.0);
                return new RamStats { Load = loadPercent, UsedMb = usedMb };
            }
        }
        catch {
            // Ignorujeme chybu čtení meminfo
        }
        return new RamStats();
    }

    private static long ParseMemInfoKb(string line) {
        string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2 && long.TryParse(parts[1], out long val)) {
            return val;
        }
        return 0;
    }

    private static (string Vendor, string Name) DetectLinuxGpuIdentity() {
        // 1. Nejdříve zkusíme moderní NVIDIA kartu přes proprietární ovladač (nvidia-smi)
        string? nvidiaName = ReadNvidiaGpuName();
        if (!string.IsNullOrEmpty(nvidiaName)) {
            if (!nvidiaName.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase)) {
                nvidiaName = "NVIDIA " + nvidiaName;
            }
            return ("NVIDIA", nvidiaName);
        }

        const string drmPath = "/sys/class/drm";
        if (Directory.Exists(drmPath)) {
            bool hasNouveauNvidia = false;
            bool hasIntel = false;

            foreach (string cardDir in Directory.GetDirectories(drmPath, "card*")) {
                string cardName = Path.GetFileName(cardDir);
                if (cardName.Contains('-')) {
                    continue;
                }

                string vendorFile = Path.Combine(cardDir, "device", "vendor");
                if (!File.Exists(vendorFile)) {
                    continue;
                }

                string vendorHex = File.ReadAllText(vendorFile).Trim().ToLowerInvariant();
                // 2. Moderní AMD GPU (amdgpu)
                if (vendorHex == "0x1002") {
                    return ("AMD", TryReadPciGpuName("AMD") ?? "AMD Radeon Graphics");
                }
                else if (vendorHex == "0x10de") {
                    hasNouveauNvidia = true;
                }
                else if (vendorHex == "0x8086") {
                    hasIntel = true;
                }
            }

            // 3. Fallback pro starší NVIDIA GPU na open-source ovladači nouveau
            if (hasNouveauNvidia) {
                string? pciName = TryReadPciGpuName("NVIDIA");
                if (!string.IsNullOrEmpty(pciName) && !pciName.StartsWith("NVIDIA", StringComparison.OrdinalIgnoreCase)) {
                    pciName = "NVIDIA " + pciName;
                }
                return ("NVIDIA", pciName ?? "NVIDIA Graphics (nouveau)");
            }

            // 4. Integrovaná / dedikovaná Intel GPU
            if (hasIntel) {
                return ("Intel", TryReadPciGpuName("Intel") ?? "Intel Integrated Graphics");
            }
        }
        return ("Unknown", "Generic Linux GPU");
    }

    private static string? TryReadPciGpuName(string vendorFilter) {
        try {
            var psi = new ProcessStartInfo("lspci") {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) {
                return null;
            }

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1000);

            foreach (string line in output.Split('\n')) {
                if ((line.Contains("VGA compatible controller", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("3D controller", StringComparison.OrdinalIgnoreCase) ||
                     line.Contains("Display controller", StringComparison.OrdinalIgnoreCase)) &&
                    line.Contains(vendorFilter, StringComparison.OrdinalIgnoreCase)) {
                    int colonIdx = line.IndexOf(": ", StringComparison.Ordinal);
                    if (colonIdx > 0) {
                        string raw = line[(colonIdx + 2)..].Trim();
                        // Pokud je v názvu model v hranatých závorkách (např. "NVIDIA Corporation GF116 [GeForce GT 545] (rev a1)"),
                        // vytáhneme poslední pár závorek pro čistý název na displeji.
                        int lastOpen = raw.LastIndexOf('[');
                        int lastClose = lastOpen >= 0 ? raw.IndexOf(']', lastOpen + 1) : -1;
                        if (lastOpen >= 0 && lastClose > lastOpen + 1) {
                            return raw[(lastOpen + 1)..lastClose].Trim();
                        }

                        int revIdx = raw.IndexOf(" (rev ", StringComparison.OrdinalIgnoreCase);
                        return revIdx > 0 ? raw[..revIdx].Trim() : raw;
                    }
                }
            }
        }
        catch {
            // Ignorujeme chybu při absenci lspci
        }
        return null;
    }

    private static string ReadMotherboardName() {
        try {
            const string dmiBase = "/sys/devices/virtual/dmi/id";
            string vendorFile = Path.Combine(dmiBase, "board_vendor");
            string nameFile = Path.Combine(dmiBase, "board_name");

            string vendor = File.Exists(vendorFile) ? File.ReadAllText(vendorFile).Trim() : "";
            string name = File.Exists(nameFile) ? File.ReadAllText(nameFile).Trim() : "";

            string combined = $"{vendor} {name}".Trim();
            if (string.IsNullOrEmpty(combined)) {
                return "Linux Motherboard";
            }
            return combined;
        }
        catch {
            return "Linux Motherboard";
        }
    }

    private static string ReadLinuxRamName(int totalRamGb) {
        const string cacheFile = "/tmp/openfrontbase_ram_info";
        try {
            if (File.Exists(cacheFile)) {
                string cached = File.ReadAllText(cacheFile).Trim();
                if (!string.IsNullOrEmpty(cached)) {
                    return cached;
                }
            }
        }
        catch {
            // Ignorujeme chybu čtení cache
        }

        try {
            var psi = new ProcessStartInfo("dmidecode", "-t memory") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc != null) {
                string output = proc.StandardOutput.ReadToEnd();
                proc.WaitForExit(1000);

                if (proc.ExitCode == 0 && !string.IsNullOrWhiteSpace(output)) {
                    string parsed = ParseDmidecodeMemory(output, totalRamGb);
                    if (!string.IsNullOrEmpty(parsed)) {
                        return parsed;
                    }
                }
            }
        }
        catch {
            // Ignorujeme chybu při spuštění dmidecode bez root práv
        }

        return $"{totalRamGb} GB System RAM";
    }

    private static string ParseDmidecodeMemory(string dmiOutput, int totalRamGb) {
        string manufacturer = "";
        string partNumber = "";
        string memType = "";
        string speed = "";

        foreach (string rawLine in dmiOutput.Split('\n')) {
            string line = rawLine.Trim();
            if (line.StartsWith("Manufacturer:") && string.IsNullOrEmpty(manufacturer)) {
                string val = line["Manufacturer:".Length..].Trim();
                if (val is not "Unknown" and not "Not Specified" and not "None") {
                    manufacturer = val;
                }
            }
            else if (line.StartsWith("Part Number:") && string.IsNullOrEmpty(partNumber)) {
                string val = line["Part Number:".Length..].Trim();
                if (val is not "Unknown" and not "Not Specified" and not "None") {
                    partNumber = val;
                }
            }
            else if (line.StartsWith("Type:") && string.IsNullOrEmpty(memType)) {
                string val = line["Type:".Length..].Trim();
                if (val.StartsWith("DDR")) {
                    memType = val;
                }
            }
            else if (line.StartsWith("Configured Memory Speed:") && string.IsNullOrEmpty(speed)) {
                string val = line["Configured Memory Speed:".Length..].Trim();
                if (!val.Contains("Unknown")) {
                    speed = val;
                }
            }
        }

        var parts = new List<string>();
        if (!string.IsNullOrEmpty(manufacturer)) {
            parts.Add(manufacturer);
        }
        if (!string.IsNullOrEmpty(partNumber)) {
            parts.Add(partNumber);
        }
        if (!string.IsNullOrEmpty(memType)) {
            parts.Add(memType);
        }
        if (!string.IsNullOrEmpty(speed)) {
            parts.Add($"({speed})");
        }

        if (parts.Count > 0) {
            return string.Join(" ", parts);
        }
        return $"{totalRamGb} GB System RAM";
    }

    /// <summary>
    /// CZ: Zjistí dostupný GPU backend — nejdříve moderní GPU (nvidia-smi / amdgpu), až poté starší GPU (nouveau).
    /// EN: Detects available GPU backend — modern GPUs first (nvidia-smi / amdgpu), then legacy GPUs (nouveau).
    /// </summary>
    private static GpuBackend DetectGpuBackend() {
        // 1. Nová / moderní GPU: proprietární NVIDIA (nvidia-smi) nebo AMD (amdgpu)
        if (TryReadNvidiaGpu() != null) {
            return GpuBackend.NvidiaSmi;
        }
        if (TryReadAmdGpu() != null) {
            return GpuBackend.AmdSysfs;
        }

        // 2. Stará / legacy GPU: open-source ovladač nouveau
        if (TryReadNouveauGpu(0) != null) {
            return GpuBackend.Nouveau;
        }

        return GpuBackend.Unknown;
    }

    private GpuStats ReadGpuStats() {
        return _gpuBackend switch {
            GpuBackend.NvidiaSmi => TryReadNvidiaGpu() ?? TryReadAmdGpu() ?? TryReadNouveauGpu(_nouveauVramTotalMb) ?? new GpuStats(),
            GpuBackend.AmdSysfs => TryReadAmdGpu() ?? TryReadNouveauGpu(_nouveauVramTotalMb) ?? new GpuStats(),
            GpuBackend.Nouveau => TryReadNouveauGpu(_nouveauVramTotalMb) ?? new GpuStats(),
            _ => TryReadNvidiaGpu() ?? TryReadAmdGpu() ?? TryReadNouveauGpu(_nouveauVramTotalMb) ?? new GpuStats()
        };
    }

    private static string? ReadNvidiaGpuName() {
        try {
            var psi = new ProcessStartInfo("nvidia-smi", "--query-gpu=name --format=csv,noheader") {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) {
                return null;
            }
            string output = proc.StandardOutput.ReadToEnd().Trim();
            if (!proc.WaitForExit(4000)) {
                return null;
            }
            if (proc.ExitCode == 0 && !string.IsNullOrEmpty(output)) {
                return output.Split('\n')[0].Trim();
            }
            return null;
        }
        catch {
            return null;
        }
    }

    private static GpuStats? TryReadNvidiaGpu() {
        try {
            var psi = new ProcessStartInfo(
                "nvidia-smi",
                "--query-gpu=utilization.gpu,temperature.gpu,clocks.current.graphics,memory.used,memory.total,fan.speed,power.draw --format=csv,noheader,nounits") {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) {
                return null;
            }

            string line = proc.StandardOutput.ReadLine() ?? string.Empty;
            if (!proc.WaitForExit(4000)) {
                return null;
            }

            if (proc.ExitCode != 0 || string.IsNullOrWhiteSpace(line)) {
                return null;
            }

            string[] parts = line.Split(',', StringSplitOptions.TrimEntries);
            if (parts.Length < 7) {
                return null;
            }

            int powerWatts = 0;
            if (double.TryParse(parts[6], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawWatts)) {
                powerWatts = (int)Math.Round(rawWatts);
            }

            int load = 0;
            if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawLoad)) {
                load = (int)Math.Round(rawLoad);
            }

            int temp = 0;
            if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawTemp)) {
                temp = (int)Math.Round(rawTemp);
            }

            int freq = 0;
            if (double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawFreq)) {
                freq = (int)Math.Round(rawFreq);
            }

            int used = 0;
            if (double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawUsed)) {
                used = (int)Math.Round(rawUsed);
            }

            int total = 0;
            if (double.TryParse(parts[4], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawTotal)) {
                total = (int)Math.Round(rawTotal);
            }

            int fan = 0;
            if (double.TryParse(parts[5], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawFan)) {
                fan = (int)Math.Round(rawFan);
            }

            return new GpuStats {
                Load = load,
                Temp = temp,
                Freq = freq,
                VramUsedMb = used,
                VramTotalMb = total,
                FanPercent = fan,
                PowerWatts = powerWatts
            };
        }
        catch {
            return null;
        }
    }

    private static GpuStats? TryReadAmdGpu() {
        const string drmPath = "/sys/class/drm";
        if (!Directory.Exists(drmPath)) {
            return null;
        }

        foreach (string cardDir in Directory.GetDirectories(drmPath, "card*")) {
            string busyFile = Path.Combine(cardDir, "device", "gpu_busy_percent");
            if (!File.Exists(busyFile)) {
                continue;
            }

            try {
                int load = int.Parse(File.ReadAllText(busyFile).Trim());
                int vramUsedMb = 0;
                int vramTotalMb = 0;

                string vramUsedFile = Path.Combine(cardDir, "device", "mem_info_vram_used");
                string vramTotalFile = Path.Combine(cardDir, "device", "mem_info_vram_total");

                if (File.Exists(vramUsedFile)) {
                    vramUsedMb = (int)(long.Parse(File.ReadAllText(vramUsedFile).Trim()) / (1024 * 1024));
                }
                if (File.Exists(vramTotalFile)) {
                    vramTotalMb = (int)(long.Parse(File.ReadAllText(vramTotalFile).Trim()) / (1024 * 1024));
                }

                int temp = 0;
                int powerWatts = 0;
                int fanPct = 0;
                int fanRpm = 0;

                string hwmonDir = Path.Combine(cardDir, "device", "hwmon");
                if (Directory.Exists(hwmonDir)) {
                    string? firstHwmon = Directory.GetDirectories(hwmonDir).FirstOrDefault();
                    if (firstHwmon != null) {
                        temp = ReadSensorMilliValue(Path.Combine(firstHwmon, "temp1_input"));
                        string powerFile = Path.Combine(firstHwmon, "power1_average");
                        if (File.Exists(powerFile) && long.TryParse(File.ReadAllText(powerFile).Trim(), out long uW)) {
                            powerWatts = (int)Math.Round(uW / 1_000_000.0);
                        }

                        string pwmFile = Path.Combine(firstHwmon, "pwm1");
                        if (File.Exists(pwmFile) && int.TryParse(File.ReadAllText(pwmFile).Trim(), out int pwm)) {
                            fanPct = (int)Math.Round(pwm / 255.0 * 100.0);
                        }

                        string fanInputFile = Path.Combine(firstHwmon, "fan1_input");
                        if (File.Exists(fanInputFile) && int.TryParse(File.ReadAllText(fanInputFile).Trim(), out int rpm)) {
                            fanRpm = rpm;
                        }
                    }
                }

                return new GpuStats {
                    Load = load,
                    Temp = temp,
                    FanPercent = fanPct,
                    FanRpm = fanRpm,
                    PowerWatts = powerWatts,
                    VramUsedMb = vramUsedMb,
                    VramTotalMb = vramTotalMb
                };
            }
            catch {
                // Ignorujeme chybu čtení karty
            }
        }
        return null;
    }

    /// <summary>
    /// CZ: Fallback pro starší NVIDIA GPU používající open-source ovladač nouveau (hwmon + volitelně debugfs pstate).
    /// EN: Fallback for legacy NVIDIA GPUs using the open-source nouveau driver (hwmon + optional debugfs pstate).
    /// </summary>
    private static GpuStats? TryReadNouveauGpu(int cachedVramTotalMb) {
        const string drmPath = "/sys/class/drm";
        if (!Directory.Exists(drmPath)) {
            return null;
        }

        foreach (string cardDir in Directory.GetDirectories(drmPath, "card*")) {
            string cardName = Path.GetFileName(cardDir);
            if (cardName.Contains('-')) {
                continue;
            }

            if (!IsNouveauCard(cardDir)) {
                continue;
            }

            try {
                int temp = 0;
                int powerWatts = 0;
                int fanPct = 0;
                int fanRpm = 0;

                string hwmonDir = Path.Combine(cardDir, "device", "hwmon");
                if (Directory.Exists(hwmonDir)) {
                    string? firstHwmon = Directory.GetDirectories(hwmonDir).FirstOrDefault();
                    if (firstHwmon != null) {
                        temp = ReadSensorMilliValue(Path.Combine(firstHwmon, "temp1_input"));

                        string powerAvgFile = Path.Combine(firstHwmon, "power1_average");
                        string powerInputFile = Path.Combine(firstHwmon, "power1_input");
                        string? powerFile = File.Exists(powerAvgFile) ? powerAvgFile : (File.Exists(powerInputFile) ? powerInputFile : null);
                        if (powerFile != null && long.TryParse(File.ReadAllText(powerFile).Trim(), out long uW)) {
                            powerWatts = (int)Math.Round(uW / 1_000_000.0);
                        }

                        string pwmFile = Path.Combine(firstHwmon, "pwm1");
                        if (File.Exists(pwmFile) && int.TryParse(File.ReadAllText(pwmFile).Trim(), out int pwm)) {
                            double pwmMax = 255.0;
                            string pwmMaxFile = Path.Combine(firstHwmon, "pwm1_max");
                            if (File.Exists(pwmMaxFile) && int.TryParse(File.ReadAllText(pwmMaxFile).Trim(), out int maxVal) && maxVal > 0) {
                                pwmMax = maxVal;
                            }
                            fanPct = Math.Clamp((int)Math.Round(pwm / pwmMax * 100.0), 0, 100);
                        }

                        string fanInputFile = Path.Combine(firstHwmon, "fan1_input");
                        if (File.Exists(fanInputFile) && int.TryParse(File.ReadAllText(fanInputFile).Trim(), out int rpm)) {
                            fanRpm = rpm;
                        }
                    }
                }

                int freqMhz = TryReadNouveauCoreClockMhz(cardName);

                return new GpuStats {
                    Load = 0, // nouveau v sysfs nevystavuje procentuální vytížení GPU
                    Temp = temp,
                    Freq = freqMhz,
                    FanPercent = fanPct,
                    FanRpm = fanRpm,
                    PowerWatts = powerWatts,
                    VramUsedMb = 0, // nouveau v sysfs nevystavuje aktuálně obsazenou VRAM
                    VramTotalMb = cachedVramTotalMb
                };
            }
            catch {
                // Ignorujeme chybu čtení nouveau karty
            }
        }
        return null;
    }

    private static bool IsNouveauCard(string cardDir) {
        try {
            string vendorFile = Path.Combine(cardDir, "device", "vendor");
            if (!File.Exists(vendorFile)) {
                return false;
            }

            string vendorHex = File.ReadAllText(vendorFile).Trim().ToLowerInvariant();
            if (vendorHex != "0x10de") {
                return false;
            }

            string driverLink = Path.Combine(cardDir, "device", "driver");
            if (Directory.Exists(driverLink)) {
                FileSystemInfo? resolved = Directory.ResolveLinkTarget(driverLink, returnFinalTarget: true);
                string driverName = Path.GetFileName(resolved?.FullName ?? driverLink);
                if (driverName.Equals("nouveau", StringComparison.OrdinalIgnoreCase)) {
                    return true;
                }
            }

            string hwmonDir = Path.Combine(cardDir, "device", "hwmon");
            if (Directory.Exists(hwmonDir)) {
                foreach (string hDir in Directory.GetDirectories(hwmonDir)) {
                    string nameFile = Path.Combine(hDir, "name");
                    if (File.Exists(nameFile) && File.ReadAllText(nameFile).Trim().Equals("nouveau", StringComparison.OrdinalIgnoreCase)) {
                        return true;
                    }
                }
            }
        }
        catch {
            // Ignorujeme chybu přístupu k sysfs
        }
        return false;
    }

    private static int TryReadNouveauCoreClockMhz(string cardName) {
        try {
            if (!cardName.StartsWith("card", StringComparison.Ordinal)) {
                return 0;
            }

            string cardIndex = cardName["card".Length..];
            string pstateFile = $"/sys/kernel/debug/dri/{cardIndex}/pstate";
            if (!File.Exists(pstateFile)) {
                return 0;
            }

            string? activeLine = null;
            foreach (string line in File.ReadLines(pstateFile)) {
                if (line.Contains('*')) {
                    activeLine = line;
                    break;
                }
            }

            if (activeLine != null) {
                var match = Regex.Match(activeLine, @"core\s+(\d+)\s*MHz", RegexOptions.IgnoreCase);
                if (match.Success && int.TryParse(match.Groups[1].Value, out int mhz)) {
                    return mhz;
                }
            }
        }
        catch {
            // /sys/kernel/debug vyžaduje root práva — bez nich vracíme 0
        }
        return 0;
    }

    private static int TryReadNouveauVramTotalMb() {
        try {
            var psi = new ProcessStartInfo("glxinfo", "-B") {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) {
                return 0;
            }

            string output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(1000);
            if (proc.ExitCode != 0) {
                return 0;
            }

            var match = Regex.Match(output, @"Video memory:\s*(\d+)\s*MB", RegexOptions.IgnoreCase);
            if (match.Success && int.TryParse(match.Groups[1].Value, out int mb)) {
                return mb;
            }
        }
        catch {
            // glxinfo není dostupné nebo neběží X11/Wayland session
        }
        return 0;
    }

    private NetStats ReadNetworkSpeed() {
        try {
            var active = SelectPreferredLinuxNetInterface(requireActive: true);
            if (active == null) {
                _activeNetInterface = null;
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

            // Při přepnutí rozhraní (např. Ethernet <-> Wi-Fi) resetujeme předchozí čítač, aby nevznikl falešný skok
            if (!string.Equals(_activeNetInterface, active.Name, StringComparison.Ordinal)) {
                _activeNetInterface = active.Name;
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
    }
}
