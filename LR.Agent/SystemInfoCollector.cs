using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

using LR.Core.Agents;

namespace LR.Agent;

/// <summary>
/// Best-effort hardware and usage snapshot: CPU, memory, CPU temperature, the data directory's
/// disk, IP addresses, and NVIDIA GPUs via <c>nvidia-smi</c> when it's installed. Anything that
/// can't be read is left null.
/// </summary>
public static class SystemInfoCollector
{
    private static readonly TimeSpan GpuCacheTtl = TimeSpan.FromSeconds(2);
    private static (ulong Idle, ulong Total)? _lastCpu;
    private static readonly object CpuLock = new();
    private static List<AgentGpuInfo>? _cachedGpus;
    private static DateTime _gpuCachedAt;

    public sealed record AgentServerProcessHint(Guid InstanceId, int? WrapperPid, int? ServerPid, bool ServerRunning);

    public static AgentSystemInfo Collect(string dataDirectory)
        => Collect(dataDirectory, serverHints: null);

    public static AgentSystemInfo Collect(string dataDirectory, IEnumerable<AgentServerProcessHint>? serverHints)
    {
        var info = new AgentSystemInfo
        {
            ProcessorCount = Environment.ProcessorCount,
            Uptime = TimeSpan.FromMilliseconds(Environment.TickCount64),
        };

        try { ReadMemory(info); } catch { /* unavailable */ }
        try
        {
            var full = Path.GetFullPath(dataDirectory);
            var root = Path.GetPathRoot(full);
            // On Windows ask only for the data folder's own drive: enumerating every drive probes
            // network/offline ones and can take tens of seconds. On Linux the drive list is the mount
            // table (cheap), and the longest matching mount point is the filesystem the data lives on.
            var drive = OperatingSystem.IsWindows()
                ? (root is null ? null : new DriveInfo(root))
                : DriveInfo.GetDrives()
                    .Where(d => full.StartsWith(d.RootDirectory.FullName, StringComparison.Ordinal) && d.IsReady)
                    .OrderByDescending(d => d.RootDirectory.FullName.Length)
                    .FirstOrDefault() ?? (root is null ? null : new DriveInfo(root));
            if (drive is not null)
            {
                info.DiskTotalBytes = drive.TotalSize;
                info.DiskFreeBytes = drive.AvailableFreeSpace;
            }
        }
        catch { /* unavailable */ }
        try { info.CpuPercent = SampleCpuPercent(); } catch { /* unavailable */ }
        try { info.CpuTemperatureC = ReadCpuTemperature(); } catch { /* unavailable */ }
        try
        {
            info.IpAddresses = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString())
                .Distinct()
                .ToList();
        }
        catch { /* unavailable */ }
        try { info.CpuPackageWatts = ReadCpuPackageWatts(); } catch { /* unavailable */ }
        info.Gpus = ReadGpus();
        try { info.Servers = ReadServerMemory(serverHints, info.Gpus); } catch { /* unavailable */ }
        return info;
    }

    private static void ReadMemory(AgentSystemInfo info)
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                var parts = line.Split(':', 2);
                if (parts.Length != 2) continue;
                var kb = long.TryParse(parts[1].Trim().Split(' ')[0], out var v) ? v * 1024 : (long?)null;
                if (parts[0] == "MemTotal") info.TotalMemoryBytes = kb;
                else if (parts[0] == "MemAvailable") info.AvailableMemoryBytes = kb;
            }
            return;
        }

        if (OperatingSystem.IsWindows())
        {
            var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref status))
            {
                info.TotalMemoryBytes = (long)status.TotalPhys;
                info.AvailableMemoryBytes = (long)status.AvailPhys;
                return;
            }
        }

        info.TotalMemoryBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    }

    /// <summary>CPU busy % since the previous sample (null on the very first one).</summary>
    private static double? SampleCpuPercent()
    {
        (ulong Idle, ulong Total)? now = null;
        if (OperatingSystem.IsLinux() && File.Exists("/proc/stat"))
        {
            var fields = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1)
                .Select(f => ulong.Parse(f, CultureInfo.InvariantCulture)).ToArray();
            ulong idle = fields[3] + (fields.Length > 4 ? fields[4] : 0);
            now = (idle, (ulong)fields.Aggregate(0UL, (a, b) => a + b));
        }
        else if (OperatingSystem.IsWindows() && GetSystemTimes(out var idleTime, out var kernel, out var user))
        {
            // Kernel time includes idle time.
            now = (idleTime, kernel + user);
        }
        if (now is null) return null;

        lock (CpuLock)
        {
            var previous = _lastCpu;
            _lastCpu = now;
            if (previous is null || now.Value.Total <= previous.Value.Total) return null;
            double total = now.Value.Total - previous.Value.Total;
            double idle = now.Value.Idle - previous.Value.Idle;
            return Math.Round(Math.Clamp((1 - idle / total) * 100, 0, 100), 1);
        }
    }

    /// <summary>
    /// Best-effort CPU temperature in °C. Windows reads ACPI thermal zones via WMI; Linux reads
    /// thermal-zone and hwmon sensors. Values outside 0–150 °C are ignored, and any failure leaves
    /// the result null rather than fabricating a reading.
    /// </summary>
    private static double? ReadCpuTemperature()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return ReadWindowsCpuTemperature();
            if (OperatingSystem.IsLinux()) return ReadLinuxCpuTemperature();
        }
        catch
        {
            // unavailable
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static double? ReadWindowsCpuTemperature()
    {
        double? max = null;
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"root\WMI", "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature");
            using var results = searcher.Get();
            foreach (ManagementBaseObject item in results)
            {
                using var zone = item;
                try
                {
                    var raw = zone["CurrentTemperature"];
                    if (raw is null) continue;
                    // ACPI reports tenths of Kelvin.
                    var tenthsKelvin = Convert.ToDouble(raw, CultureInfo.InvariantCulture);
                    var celsius = tenthsKelvin / 10.0 - 273.15;
                    if (double.IsFinite(celsius) && celsius >= 0 && celsius <= 150)
                        max = max is null ? celsius : Math.Max(max.Value, celsius);
                }
                catch
                {
                    // Skip malformed/unreadable thermal zone entries.
                }
            }
        }
        catch
        {
            // WMI unavailable or the machine exposes no ACPI thermal zones.
        }
        return max;
    }

    private static double? ReadLinuxCpuTemperature()
    {
        double? max = null;

        void Consider(string file)
        {
            try
            {
                if (!File.Exists(file)) return;
                var text = File.ReadAllText(file).Trim();
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var millidegrees)) return;
                var celsius = millidegrees / 1000.0;
                if (!double.IsFinite(celsius) || celsius < 0 || celsius > 150) return;
                max = max is null ? celsius : Math.Max(max.Value, celsius);
            }
            catch
            {
                // Unreadable or disappearing sysfs entry.
            }
        }

        static bool IsCpuSensorName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            var name = value.ToLowerInvariant();
            return name.Contains("coretemp") || name.Contains("k10temp") || name.Contains("zenpower")
                || name.Contains("x86_pkg_temp") || name.Contains("cpu") || name.Contains("soc")
                || name.Contains("package") || name.Contains("acpitz");
        }

        try
        {
            if (Directory.Exists("/sys/class/thermal"))
            {
                foreach (var zone in Directory.EnumerateDirectories("/sys/class/thermal", "thermal_zone*"))
                {
                    try
                    {
                        var typeFile = Path.Combine(zone, "type");
                        var type = File.Exists(typeFile) ? File.ReadAllText(typeFile).Trim() : null;
                        if (!IsCpuSensorName(type)) continue;
                        Consider(Path.Combine(zone, "temp"));
                    }
                    catch { /* skip this zone */ }
                }
            }
        }
        catch { /* unavailable */ }

        try
        {
            if (Directory.Exists("/sys/class/hwmon"))
            {
                foreach (var hwmon in Directory.EnumerateDirectories("/sys/class/hwmon", "hwmon*"))
                {
                    try
                    {
                        var nameFile = Path.Combine(hwmon, "name");
                        var chip = File.Exists(nameFile) ? File.ReadAllText(nameFile).Trim() : null;
                        if (!IsCpuSensorName(chip)) continue;
                        foreach (var file in Directory.EnumerateFiles(hwmon, "temp*_input"))
                            Consider(file);
                    }
                    catch { /* skip this hwmon device */ }
                }
            }
        }
        catch { /* unavailable */ }

        return max;
    }

    /// <summary>NVIDIA GPUs via nvidia-smi, cached briefly so 5 s sampling gets fresh readings.</summary>
    private static List<AgentGpuInfo> ReadGpus()
    {
        if (_cachedGpus is not null && DateTime.UtcNow - _gpuCachedAt < GpuCacheTtl)
            return _cachedGpus;

        var gpus = new List<AgentGpuInfo>();
        try
        {
            // One query for all scalar metrics (name last-column parsing handles commas in the
            // GPU name). Extra fields are optional for the driver and come back as "[N/A]".
            const string extendedQuery =
                "--query-gpu=name,memory.total,memory.used,memory.free,utilization.gpu,temperature.gpu," +
                "power.draw,power.max_limit,enforced.power.limit,clocks.current.sm,clocks.current.memory," +
                "clocks.current.graphics,pstate,fan.speed --format=csv,noheader,nounits";
            var output = RunNvidiaSmi(extendedQuery);
            if (!string.IsNullOrWhiteSpace(output))
            {
                foreach (var line in SplitLines(output))
                {
                    // The last 13 columns are fixed fields; everything before them is the GPU name.
                    var p = line.Split(',');
                    if (p.Length < 14)
                        continue;
                    int o = p.Length - 13;
                    var name = string.Join(",", p[..o]).Trim();
                    gpus.Add(new AgentGpuInfo
                    {
                        Name = name,
                        Vendor = "NVIDIA",
                        MemoryTotalBytes = MiB(ParseLong(p[o])),
                        MemoryUsedBytes = MiB(ParseLong(p[o + 1])),
                        MemoryFreeBytes = MiB(ParseLong(p[o + 2])),
                        UtilizationPercent = ParseInt(p[o + 3]),
                        TemperatureC = ParseDouble(p[o + 4]),
                        PowerDrawWatts = ParseDouble(p[o + 5]),
                        PowerMaxLimitWatts = ParseDouble(p[o + 6]),
                        PowerLimitWatts = ParseDouble(p[o + 7]),
                        SmClockMhz = ParseDouble(p[o + 8]),
                        MemClockMhz = ParseDouble(p[o + 9]),
                        GraphicsClockMhz = ParseDouble(p[o + 10]),
                        PState = ParseState(p[o + 11]),
                        FanPercent = ParseDouble(p[o + 12]),
                    });
                }
            }

            // Older drivers may not support every extended field. Fall back to the legacy query.
            if (gpus.Count == 0)
            {
                var legacy = RunNvidiaSmi(
                    "--query-gpu=name,memory.total,memory.used,utilization.gpu,temperature.gpu --format=csv,noheader,nounits");
                if (!string.IsNullOrWhiteSpace(legacy))
                {
                    foreach (var line in SplitLines(legacy))
                    {
                        var p = line.Split(',');
                        if (p.Length < 5)
                            continue;
                        gpus.Add(new AgentGpuInfo
                        {
                            Name = string.Join(",", p[..^4]).Trim(),
                            Vendor = "NVIDIA",
                            MemoryTotalBytes = MiB(ParseLong(p[^4])),
                            MemoryUsedBytes = MiB(ParseLong(p[^3])),
                            UtilizationPercent = ParseInt(p[^2]),
                            TemperatureC = ParseDouble(p[^1]),
                        });
                    }
                }
            }

            if (gpus.Count > 0)
            {
                ApplyThrottleReasons(gpus);
                ApplyProcesses(gpus);
            }
        }
        catch
        {
            // No NVIDIA driver / nvidia-smi not on PATH.
        }

        _cachedGpus = gpus;
        _gpuCachedAt = DateTime.UtcNow;
        return gpus;
    }

    /// <summary>
    /// Runs nvidia-smi with a bounded wait, asynchronously draining both pipes so a full
    /// stdout/stderr buffer can't deadlock. Returns null on failure/timeout.
    /// </summary>
    private static string? RunNvidiaSmi(string arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo("nvidia-smi", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo);
            if (process is null)
                return null;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            bool exited;
            try
            {
                exited = process.WaitForExit(3000);
            }
            catch
            {
                exited = false;
            }

            if (!exited)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                try { process.WaitForExit(500); } catch { /* already gone */ }
            }

            try { Task.WaitAll([stdoutTask, stderrTask], 1000); } catch { /* output unavailable */ }

            return exited && stdoutTask.Status == TaskStatus.RanToCompletion ? stdoutTask.Result : null;
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> SplitLines(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static void ApplyThrottleReasons(List<AgentGpuInfo> gpus)
    {
        // The first column is the raw active bitmask (bit 0 is Idle and is active at idle — never
        // treat that as a throttle). The named columns tell us which non-idle reasons are active.
        var query =
            "--query-gpu=clocks_event_reasons.active,clocks_event_reasons.sw_power_cap," +
            "clocks_event_reasons.sw_thermal_slowdown,clocks_event_reasons.hw_thermal_slowdown," +
            "clocks_event_reasons.hw_power_brake_slowdown --format=csv,noheader";
        var output = RunNvidiaSmi(query);
        if (string.IsNullOrWhiteSpace(output))
            return;

        string[] reasonNames =
        [
            "sw_power_cap", "sw_thermal_slowdown", "hw_thermal_slowdown", "hw_power_brake_slowdown",
        ];
        var lines = SplitLines(output).ToList();
        for (int i = 0; i < gpus.Count && i < lines.Count; i++)
        {
            var cols = lines[i].Split(',');
            if (cols.Length < 5)
                continue;
            for (int r = 0; r < reasonNames.Length; r++)
            {
                var value = cols[r + 1].Trim();
                if (value.StartsWith("Active", StringComparison.OrdinalIgnoreCase))
                    gpus[i].ThrottleReasons.Add(reasonNames[r]);
            }
        }
    }

    private static void ApplyProcesses(List<AgentGpuInfo> gpus)
    {
        var output = RunNvidiaSmi("--query-compute-apps=pid,process_name,used_memory --format=csv,noheader,nounits");
        if (string.IsNullOrWhiteSpace(output))
            return;

        var processes = new List<AgentGpuProcessInfo>();
        foreach (var line in SplitLines(output))
        {
            var p = line.Split(',');
            if (p.Length < 3)
                continue;
            if (ParseInt(p[0]) is not { } pid)
                continue;
            var usedMib = ParseLong(p[^1]);
            var rawName = string.Join(",", p[1..^1]).Trim();
            var name = ProcessBasename(rawName);
            processes.Add(new AgentGpuProcessInfo
            {
                Pid = pid,
                Name = name,
                GpuMemoryBytes = MiB(usedMib),
                RssBytes = ReadProcessRssBytes(pid),
            });
        }

        if (processes.Count > 0)
            gpus[0].Processes = processes;
    }

    private static List<AgentServerMemoryInfo> ReadServerMemory(
        IEnumerable<AgentServerProcessHint>? hints, List<AgentGpuInfo> gpus)
    {
        var results = new List<AgentServerMemoryInfo>();
        if (hints is null)
            return results;

        var gpuProcesses = gpus.SelectMany(g => g.Processes ?? []).ToList();
        foreach (var hint in hints)
        {
            var roots = new List<int>();
            if (hint.WrapperPid is > 0) roots.Add(hint.WrapperPid.Value);
            if (hint.ServerPid is > 0) roots.Add(hint.ServerPid.Value);
            var tree = CollectProcessTreePids(roots);

            long? rss = null;
            if (tree.Count > 0)
            {
                long sum = 0;
                bool any = false;
                foreach (var pid in tree)
                {
                    if (ReadProcessRssBytes(pid) is { } value) { sum += value; any = true; }
                }
                rss = any ? sum : null;
            }

            long? gpuMemory = null;
            if (gpuProcesses.Count > 0)
            {
                var matches = gpuProcesses.Where(p => tree.Contains(p.Pid)).ToList();
                if (matches.Count > 0)
                    gpuMemory = matches.Sum(p => p.GpuMemoryBytes ?? 0);
                else if (hint.ServerRunning)
                    gpuMemory = 0;
            }

            results.Add(new AgentServerMemoryInfo
            {
                ServerInstanceId = hint.InstanceId,
                WrapperPid = hint.WrapperPid,
                ServerPid = hint.ServerPid,
                GpuMemoryBytes = gpuMemory,
                RssBytes = rss,
                ProcessCount = tree.Count,
                ServerRunning = hint.ServerRunning,
            });
        }

        return results;
    }

    private static List<int> CollectProcessTreePids(List<int> roots)
    {
        var result = new List<int>();
        var seen = new HashSet<int>();
        var queue = new Queue<int>(roots);
        const int maxProcesses = 128;
        while (queue.Count > 0 && result.Count < maxProcesses)
        {
            var pid = queue.Dequeue();
            if (pid <= 0 || !seen.Add(pid))
                continue;
            if (!ProcessExists(pid))
                continue;
            result.Add(pid);
            if (!OperatingSystem.IsLinux())
                continue;
            try
            {
                var childrenFile = $"/proc/{pid}/task/{pid}/children";
                if (!File.Exists(childrenFile))
                    continue;
                foreach (var token in File.ReadAllText(childrenFile).Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (int.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out var child))
                        queue.Enqueue(child);
                }
            }
            catch
            {
                // Process exited or /proc entry unreadable.
            }
        }
        return result;
    }

    private static bool ProcessExists(int pid)
    {
        if (OperatingSystem.IsLinux())
            return Directory.Exists($"/proc/{pid}");
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static long? ReadProcessRssBytes(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var statusPath = $"/proc/{pid}/status";
                if (!File.Exists(statusPath))
                    return null;
                foreach (var line in File.ReadLines(statusPath))
                {
                    if (!line.StartsWith("VmRSS:", StringComparison.Ordinal))
                        continue;
                    var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var kb))
                        return kb * 1024;
                    return null;
                }
                return null;
            }
            if (OperatingSystem.IsWindows())
            {
                using var process = Process.GetProcessById(pid);
                if (process.HasExited) return null;
                return process.WorkingSet64;
            }
        }
        catch
        {
            // Process exited or not accessible.
        }
        return null;
    }

    private static string ProcessBasename(string raw)
    {
        var trimmed = raw.Trim();
        var slash = trimmed.LastIndexOfAny(['/', '\\']);
        var name = slash >= 0 ? trimmed[(slash + 1)..] : trimmed;
        if (string.IsNullOrWhiteSpace(name)) name = "unknown";
        return name.Length <= 128 ? name : name[..128];
    }

    // RAPL package energy state (Linux root agents can read /sys/class/powercap; non-root gets EPERM).
    private static readonly object RaplLock = new();
    private static ulong? _lastRaplEnergyUj;
    private static long _lastRaplTicks;

    private static double? ReadCpuPackageWatts()
    {
        if (!OperatingSystem.IsLinux())
            return null;
        try
        {
            const string energyPath = "/sys/class/powercap/intel-rapl:0/energy_uj";
            if (!File.Exists(energyPath))
                return null;
            if (!ulong.TryParse(File.ReadAllText(energyPath).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var energy))
                return null;

            ulong maxRange = 0;
            const string maxPath = "/sys/class/powercap/intel-rapl:0/max_energy_range_uj";
            if (File.Exists(maxPath))
                ulong.TryParse(File.ReadAllText(maxPath).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out maxRange);

            var nowTicks = Stopwatch.GetTimestamp();
            lock (RaplLock)
            {
                double? watts = null;
                if (_lastRaplEnergyUj is { } previous && _lastRaplTicks > 0)
                {
                    ulong delta;
                    if (energy >= previous)
                        delta = energy - previous;
                    else if (maxRange > 0)
                        delta = maxRange - previous + energy; // counter wrapped
                    else
                        delta = 0;

                    var dt = (double)(nowTicks - _lastRaplTicks) / Stopwatch.Frequency;
                    if (dt > 0 && delta > 0)
                    {
                        var value = (delta / 1_000_000.0) / dt;
                        if (double.IsFinite(value) && value >= 0 && value <= 2000)
                            watts = Math.Round(value, 1);
                    }
                }
                _lastRaplEnergyUj = energy;
                _lastRaplTicks = nowTicks;
                return watts;
            }
        }
        catch
        {
            return null; // EPERM on non-root / no RAPL
        }
    }

    private static long? MiB(long? mib) => mib is { } v ? v * 1024 * 1024 : null;

    private static string? ParseState(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrWhiteSpace(value) || value.Contains("N/A", StringComparison.OrdinalIgnoreCase) || value.Contains('['))
            return null;
        return value.Length <= 16 ? value : value[..16];
    }

    private static double? ParseDouble(string? raw) =>
        double.TryParse(raw?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value)
            ? value
            : null;

    private static long? ParseLong(string? raw) =>
        long.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static int? ParseInt(string? raw) =>
        int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);
}
