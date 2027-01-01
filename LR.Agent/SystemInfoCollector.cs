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

    public static AgentSystemInfo Collect(string dataDirectory)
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
        info.Gpus = ReadGpus();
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
            var startInfo = new ProcessStartInfo("nvidia-smi", "--query-gpu=name,memory.total,memory.used,utilization.gpu,temperature.gpu --format=csv,noheader,nounits")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var process = Process.Start(startInfo);
            if (process is not null)
            {
                // Read both pipes asynchronously so a full stderr/stdout buffer can't deadlock,
                // and bound the wait so a hung nvidia-smi (e.g. driver issue) can't block forever.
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

                try { Task.WaitAll(new Task[] { stdoutTask, stderrTask }, 1000); } catch { /* output unavailable */ }

                if (exited && stdoutTask.Status == TaskStatus.RanToCompletion)
                {
                    var output = stdoutTask.Result;
                    foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        // The last four columns are fixed numeric fields; anything before them is
                        // the GPU name, which may itself contain commas.
                        var p = line.Split(',');
                        if (p.Length < 5) continue;
                        var name = string.Join(",", p[..^4]).Trim();
                        gpus.Add(new AgentGpuInfo
                        {
                            Name = name,
                            Vendor = "NVIDIA",
                            MemoryTotalBytes = ParseLong(p[^4]) is { } t ? t * 1024 * 1024 : null,
                            MemoryUsedBytes = ParseLong(p[^3]) is { } u ? u * 1024 * 1024 : null,
                            UtilizationPercent = ParseInt(p[^2]),
                            TemperatureC = ParseDouble(p[^1]),
                        });
                    }
                }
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
