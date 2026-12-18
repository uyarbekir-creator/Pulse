using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// Samples CPU / RAM / GPU / Disk load for the optional AIO system monitor
/// panel. Same shape as <see cref="SpeedMonitor"/>: plain read-only
/// properties updated by a parameterless Sample(). Internally throttled to
/// one real sample per second — the widget timer can tick as fast as 0.25s
/// and GPU Engine counter enumeration is too expensive for that rate.
/// </summary>
public class SystemMonitor : IDisposable
{
    private DateTime _lastSample = DateTime.MinValue;

    /// <summary>CPU load 0-100 across all cores.</summary>
    public double CpuPercent { get; private set; }

    /// <summary>Live CPU clock frequency in GHz (base MHz * % Processor Performance), 0 if unavailable.</summary>
    public double CpuGhz { get; private set; }

    /// <summary>CPU temperature in °C when exposed by ACPI Thermal Zone counters, else null.</summary>
    public double? CpuTempC { get; private set; }

    public long RamUsedBytes { get; private set; }
    public long RamTotalBytes { get; private set; }

    /// <summary>Name of the process using the most CPU right now (empty until known).</summary>
    public string TopCpuProcessName { get; private set; } = "";
    public double TopCpuProcessPercent { get; private set; }

    /// <summary>Name of the process using the most RAM right now (empty until known).</summary>
    public string TopRamProcessName { get; private set; } = "";
    public long TopRamProcessBytes { get; private set; }

    /// <summary>GPU load 0-100 (3D engine). Meaningless when !GpuAvailable.</summary>
    public double GpuPercent { get; private set; }

    /// <summary>False when the selected GPU backend can't produce a value.</summary>
    public bool GpuAvailable { get; private set; }

    /// <summary>Process currently doing the most 3D work (empty when idle).</summary>
    public string TopGpuProcessName { get; private set; } = "";
    public double TopGpuProcessPercent { get; private set; }

    /// <summary>Short display name of the active GPU (e.g. "RTX 5080").</summary>
    public string ActiveGpuShortName { get; private set; } = "";

    /// <summary>GPU temperature in °C (NVIDIA via nvidia-smi), else null.</summary>
    public double? GpuTempC { get; private set; }

    /// <summary>GPU VRAM used/total in bytes (NVIDIA via nvidia-smi), else 0.</summary>
    public long GpuVramUsedBytes { get; private set; }
    public long GpuVramTotalBytes { get; private set; }

    public readonly record struct GpuAdapterInfo(
        string LuidKey,
        string Name,
        string ShortName,
        bool IsDiscrete,
        uint VendorId,
        ulong DedicatedVramBytes);

    public double DiskReadBytesPerSec { get; private set; }
    public double DiskWriteBytesPerSec { get; private set; }

    public readonly record struct DriveSpace(string Letter, long UsedBytes, long TotalBytes);

    /// <summary>Every ready fixed drive (typically C:, D:, ...), sorted by letter.</summary>
    public IReadOnlyList<DriveSpace> DriveSpaces { get; private set; } = Array.Empty<DriveSpace>();

    private GpuBackend _backend = GpuBackend.Generic;
    private string _selectedGpuLuid = "";
    private GpuAdapterInfo? _activeGpu;

    /// <summary>GPU sampling method. Changing it re-probes availability.</summary>
    public GpuBackend Backend
    {
        get => _backend;
        set
        {
            if (_backend == value)
                return;
            _backend = value;
            _nvidiaSmiWorks = null;
            GpuAvailable = false;
        }
    }

    /// <summary>
    /// Target GPU LUID ("luid_0x..._0x..."). Empty = auto-select (discrete GPU
    /// first, falling back to integrated GPU if no discrete GPU exists).
    /// </summary>
    public string SelectedGpuLuid
    {
        get => _selectedGpuLuid;
        set
        {
            string next = value ?? "";
            if (_selectedGpuLuid == next)
                return;
            _selectedGpuLuid = next;
            ResolveActiveGpu();
        }
    }

    public SystemMonitor()
    {
        ResolveActiveGpu();
    }

    private void ResolveActiveGpu()
    {
        var gpus = EnumerateGpus();
        if (gpus.Count == 0)
        {
            _activeGpu = null;
            ActiveGpuShortName = "";
            return;
        }

        GpuAdapterInfo chosen = gpus[0]; // already sorted: discrete first, highest VRAM first
        if (!string.IsNullOrEmpty(_selectedGpuLuid))
        {
            foreach (var g in gpus)
            {
                if (g.LuidKey.Equals(_selectedGpuLuid, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = g;
                    break;
                }
            }
        }

        _activeGpu = chosen;
        ActiveGpuShortName = chosen.ShortName;
    }

    /// <summary>
    /// Enumerates hardware GPUs via DXGI, sorted with discrete GPUs first
    /// (highest dedicated VRAM first) and integrated GPUs after.
    /// Software renderers (Microsoft Basic Render Driver) are excluded.
    /// </summary>
    public static IReadOnlyList<GpuAdapterInfo> EnumerateGpus()
    {
        var list = new List<GpuAdapterInfo>();
        try
        {
            Guid factoryGuid = new("770aae78-f26f-4dba-a829-253c83d1b387"); // IDXGIFactory1
            int hr = CreateDXGIFactory1(ref factoryGuid, out IntPtr factoryPtr);
            if (hr != 0 || factoryPtr == IntPtr.Zero)
                return list;

            try
            {
                IntPtr vtable = Marshal.ReadIntPtr(factoryPtr);
                // IDXGIFactory1::EnumAdapters1 is vtable slot 12
                var enumAdapters1 = Marshal.GetDelegateForFunctionPointer<EnumAdapters1Delegate>(
                    Marshal.ReadIntPtr(vtable, 12 * IntPtr.Size));

                var seenLuids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (uint idx = 0; ; idx++)
                {
                    int ehr = enumAdapters1(factoryPtr, idx, out IntPtr adapterPtr);
                    if (ehr != 0 || adapterPtr == IntPtr.Zero)
                        break;

                    try
                    {
                        IntPtr aVtable = Marshal.ReadIntPtr(adapterPtr);
                        // IDXGIAdapter1::GetDesc1 is vtable slot 10
                        var getDesc1 = Marshal.GetDelegateForFunctionPointer<GetDesc1Delegate>(
                            Marshal.ReadIntPtr(aVtable, 10 * IntPtr.Size));

                        if (getDesc1(adapterPtr, out DXGI_ADAPTER_DESC1 desc) == 0)
                        {
                            const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2;
                            if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                                continue;

                            string luidKey = $"luid_0x{desc.AdapterLuidHigh:X8}_0x{desc.AdapterLuidLow:X8}";
                            if (!seenLuids.Add(luidKey))
                                continue;

                            string name = (desc.Description ?? "").Trim();
                            ulong vram = desc.DedicatedVideoMemory.ToUInt64();
                            // Discrete GPUs have dedicated VRAM (>= 1 GB) or NVIDIA vendor ID.
                            bool isDiscrete = vram >= 1024UL * 1024 * 1024 || desc.VendorId == 0x10DE;
                            list.Add(new GpuAdapterInfo(
                                luidKey,
                                name,
                                ShortenGpuName(name, isDiscrete),
                                isDiscrete,
                                desc.VendorId,
                                vram));
                        }
                    }
                    finally
                    {
                        Marshal.Release(adapterPtr);
                    }
                }
            }
            finally
            {
                Marshal.Release(factoryPtr);
            }
        }
        catch
        {
            // DXGI unavailable — leave list empty and fall back to aggregate counters.
        }

        list.Sort((a, b) =>
        {
            int d = b.IsDiscrete.CompareTo(a.IsDiscrete);
            return d != 0 ? d : b.DedicatedVramBytes.CompareTo(a.DedicatedVramBytes);
        });
        return list;
    }

    private static string ShortenGpuName(string fullName, bool isDiscrete)
    {
        if (string.IsNullOrWhiteSpace(fullName))
            return "";

        string s = fullName
            .Replace("(R)", "", StringComparison.OrdinalIgnoreCase)
            .Replace("(TM)", "", StringComparison.OrdinalIgnoreCase)
            .Trim();

        string[] prefixes =
        {
            "NVIDIA GeForce ", "NVIDIA ",
            "AMD Radeon ", "AMD ",
            "Intel Arc ", "Intel "
        };
        foreach (string p in prefixes)
        {
            if (s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                string rest = s.Substring(p.Length).Trim();
                if (rest.Length > 0)
                {
                    s = p.StartsWith("Intel Arc", StringComparison.OrdinalIgnoreCase)
                        ? "Arc " + rest
                        : rest;
                }
                break;
            }
        }

        if (s.Equals("Graphics", StringComparison.OrdinalIgnoreCase))
            return isDiscrete ? fullName : "iGPU";

        if (s.EndsWith(" Graphics", StringComparison.OrdinalIgnoreCase) && s.Length > " Graphics".Length + 2)
            s = s.Substring(0, s.Length - " Graphics".Length).Trim();

        return s.Length > 18 ? s.Substring(0, 18).Trim() : s;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int EnumAdapters1Delegate(IntPtr factory, uint adapterIndex, out IntPtr adapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int GetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 desc);

    [DllImport("dxgi.dll")]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    // ------------------------------------------------------------- Counters

    private bool _countersCreated;
    private PerformanceCounter? _cpuCounter;
    private PerformanceCounter? _cpuPerfCounter;
    private double _cpuBaseMhz;
    private PerformanceCounter? _cpuTempCounter;
    private PerformanceCounter? _diskReadCounter;
    private PerformanceCounter? _diskWriteCounter;

    /// <summary>
    /// Created lazily on the first Sample() so users who never enable the
    /// AIO panel pay no perf-counter cost at all. The counters are rate
    /// counters: the first NextValue() only establishes a baseline (returns
    /// zero), matching SpeedMonitor's first-sample idiom.
    /// </summary>
    private void EnsureCounters()
    {
        if (_countersCreated)
            return;
        _countersCreated = true;

        _cpuCounter = TryCreateCounter("Processor", "% Processor Time", "_Total");
        _cpuPerfCounter = TryCreateCounter("Processor Information", "% Processor Performance", "_Total");
        _cpuBaseMhz = ReadCpuBaseMhz();
        _diskReadCounter = TryCreateCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
        _diskWriteCounter = TryCreateCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
        _cpuTempCounter = TryCreateThermalZoneCounter();
    }

    private static double ReadCpuBaseMhz()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 0)
                return mhz;
        }
        catch { }
        return 0;
    }

    private static PerformanceCounter? TryCreateThermalZoneCounter()
    {
        try
        {
            var cat = new PerformanceCounterCategory("Thermal Zone Information");
            foreach (string inst in cat.GetInstanceNames())
            {
                try
                {
                    var c = new PerformanceCounter("Thermal Zone Information", "Temperature", inst);
                    double cVal = c.NextValue() - 273.15;
                    if (cVal >= 15 && cVal <= 115)
                        return c;
                    c.Dispose();
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    private static PerformanceCounter? TryCreateCounter(string category, string counter, string instance)
    {
        try
        {
            var c = new PerformanceCounter(category, counter, instance);
            c.NextValue(); // baseline
            return c;
        }
        catch
        {
            // Category missing/corrupt on this machine — metric shows 0.
            return null;
        }
    }

    private static double SafeNext(PerformanceCounter? counter)
    {
        try
        {
            return counter?.NextValue() ?? 0;
        }
        catch
        {
            return 0;
        }
    }

    // --------------------------------------------------------------- Sample

    public void Sample()
    {
        var now = DateTime.UtcNow;
        if (_lastSample != DateTime.MinValue && (now - _lastSample).TotalMilliseconds < 1000)
            return;
        _lastSample = now;

        bool firstRealSample = !_countersCreated;
        EnsureCounters();

        if (firstRealSample)
        {
            // The counters were just created a moment ago inside
            // EnsureCounters(); "% Processor Time" needs a real elapsed gap
            // between two raw reads to compute a stable percentage, and
            // back-to-back reads with no delay can report garbage (verified:
            // 100%, 66% on an idle machine) rather than the 0 this class'
            // doc comment promises. Consume this reading as the baseline —
            // same "first sample = baseline, report zero" idiom SpeedMonitor
            // uses — real numbers start next cycle, which the throttle above
            // guarantees is >=1s later.
            SafeNext(_cpuCounter);
            SafeNext(_cpuPerfCounter);
            SafeNext(_diskReadCounter);
            SafeNext(_diskWriteCounter);
            CpuPercent = 0;
            CpuGhz = _cpuBaseMhz > 0 ? _cpuBaseMhz / 1000.0 : 0;
            DiskReadBytesPerSec = 0;
            DiskWriteBytesPerSec = 0;
        }
        else
        {
            CpuPercent = Math.Clamp(SafeNext(_cpuCounter), 0, 100);
            if (_cpuBaseMhz > 0 && _cpuPerfCounter != null)
            {
                double perfPct = SafeNext(_cpuPerfCounter);
                if (perfPct > 0)
                    CpuGhz = (_cpuBaseMhz * (perfPct / 100.0)) / 1000.0;
            }
            DiskReadBytesPerSec = Math.Max(0, SafeNext(_diskReadCounter));
            DiskWriteBytesPerSec = Math.Max(0, SafeNext(_diskWriteCounter));
        }

        SampleRam();
        SampleCpuTemp();
        SampleDiskSpace();
        SampleTopProcesses();

        // The generic counters are the only source of a per-process GPU
        // breakdown (nvidia-smi reports compute clients, not graphics), so
        // they run either way. When the active GPU is NVIDIA, also query
        // nvidia-smi asynchronously for temperature + VRAM (and headline %
        // when the NVIDIA backend is selected).
        SampleGpuGeneric();
        bool isNvidia = _activeGpu == null || _activeGpu.Value.VendorId == 0x10DE;
        if (isNvidia)
        {
            SampleGpuNvidia(overwritePercent: _backend == GpuBackend.Nvidia);
        }
        else
        {
            GpuTempC = null;
            GpuVramUsedBytes = 0;
            GpuVramTotalBytes = 0;
        }
    }

    private void SampleCpuTemp()
    {
        if (_cpuTempCounter == null)
        {
            CpuTempC = null;
            return;
        }
        try
        {
            double c = _cpuTempCounter.NextValue() - 273.15;
            CpuTempC = (c >= 15 && c <= 115) ? c : null;
        }
        catch
        {
            CpuTempC = null;
        }
    }

    // ------------------------------------------------------------------ RAM

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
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
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    private void SampleRam()
    {
        var status = new MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>()
        };
        if (GlobalMemoryStatusEx(ref status))
        {
            RamTotalBytes = (long)status.ullTotalPhys;
            RamUsedBytes = (long)(status.ullTotalPhys - status.ullAvailPhys);
        }
    }

    // ------------------------------------------------------------ Top process

    private DateTime _lastProcessSample = DateTime.MinValue;
    private Dictionary<int, TimeSpan> _prevCpuTimes = new();

    /// <summary>
    /// Finds the busiest process by CPU (normalized to 0-100 across all
    /// cores, matching modern Task Manager) and the biggest by working set.
    /// CPU needs a delta between two samples, so the first call after
    /// startup (or after a >1s gap) reports nothing for CPU. Every
    /// enumerated Process must be disposed, not just the winners, or their
    /// handles leak.
    /// </summary>
    private void SampleTopProcesses()
    {
        var now = DateTime.UtcNow;
        double elapsedSec = _lastProcessSample == DateTime.MinValue
            ? 0
            : (now - _lastProcessSample).TotalSeconds;
        var newCpuTimes = new Dictionary<int, TimeSpan>();

        string bestCpuName = "";
        double bestCpuPct = 0;
        string bestRamName = "";
        long bestRamBytes = 0;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == 0) // System Idle Process: not a real app, always dominates
                    continue;

                TimeSpan cpuTime = proc.TotalProcessorTime;
                newCpuTimes[proc.Id] = cpuTime;

                if (elapsedSec > 0 && _prevCpuTimes.TryGetValue(proc.Id, out var prevTime))
                {
                    double pct = (cpuTime - prevTime).TotalMilliseconds
                        / (elapsedSec * 1000.0) / Environment.ProcessorCount * 100.0;
                    if (pct > bestCpuPct)
                    {
                        bestCpuPct = pct;
                        bestCpuName = proc.ProcessName;
                    }
                }

                long ram = proc.WorkingSet64;
                if (ram > bestRamBytes)
                {
                    bestRamBytes = ram;
                    bestRamName = proc.ProcessName;
                }
            }
            catch
            {
                // Access denied (protected/elevated processes) or the
                // process exited mid-enumeration — just skip it.
            }
            finally
            {
                proc.Dispose();
            }
        }

        _prevCpuTimes = newCpuTimes;
        _lastProcessSample = now;

        if (bestCpuName.Length > 0)
        {
            TopCpuProcessName = bestCpuName;
            TopCpuProcessPercent = Math.Clamp(bestCpuPct, 0, 100);
        }
        if (bestRamName.Length > 0)
        {
            TopRamProcessName = bestRamName;
            TopRamProcessBytes = bestRamBytes;
        }
    }

    // ----------------------------------------------------------- Disk space

    private void SampleDiskSpace()
    {
        try
        {
            var drives = DriveInfo.GetDrives()
                .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                .OrderBy(d => d.Name)
                .Select(d => new DriveSpace(
                    d.Name.TrimEnd('\\'),
                    d.TotalSize - d.AvailableFreeSpace,
                    d.TotalSize))
                .ToList();
            if (drives.Count > 0)
                DriveSpaces = drives;
        }
        catch
        {
            // Drives momentarily unavailable — keep the previous numbers.
        }
    }

    // ---------------------------------------------------------- GPU generic

    private PerformanceCounterCategory? _gpuCategory;
    private bool _gpuCategoryBroken;

    // "Utilization Percentage" is a rate counter: a freshly created counter
    // always reads 0. Counters must therefore live across samples, keyed by
    // instance name; the instance list itself (one instance per process) is
    // re-enumerated every sample because instances come and go with processes.
    private readonly Dictionary<string, PerformanceCounter> _gpuCounters = new();

    private void SampleGpuGeneric()
    {
        if (_gpuCategoryBroken)
        {
            GpuAvailable = false;
            return;
        }

        try
        {
            _gpuCategory ??= new PerformanceCounterCategory("GPU Engine");
            string[] names = _gpuCategory.GetInstanceNames();

            // Filter to the active GPU's LUID when known so discrete and
            // integrated GPUs don't get summed together.
            string? targetLuid = _activeGpu?.LuidKey;
            var live = new HashSet<string>();
            var byPid = new Dictionary<int, double>();
            double total = 0;
            foreach (string name in names)
            {
                if (!name.Contains("engtype_3D"))
                    continue;
                if (!string.IsNullOrEmpty(targetLuid) &&
                    !name.Contains(targetLuid, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!_gpuCounters.TryGetValue(name, out var counter))
                {
                    try
                    {
                        counter = new PerformanceCounter("GPU Engine", "Utilization Percentage", name);
                        _gpuCounters[name] = counter;
                    }
                    catch
                    {
                        continue; // process exited between enumerate and create
                    }
                }

                try
                {
                    double value = counter.NextValue();
                    total += value;
                    live.Add(name);

                    // Instance names carry the owning process ("pid_1234_luid_…"),
                    // which is how Task Manager attributes GPU use per app.
                    int pid = ParsePid(name);
                    if (pid > 0)
                        byPid[pid] = byPid.TryGetValue(pid, out double sum) ? sum + value : value;
                }
                catch
                {
                    counter.Dispose();
                    _gpuCounters.Remove(name);
                }
            }

            // Drop counters whose processes are gone.
            foreach (string stale in _gpuCounters.Keys.Where(k => !live.Contains(k)).ToList())
            {
                _gpuCounters[stale].Dispose();
                _gpuCounters.Remove(stale);
            }

            UpdateTopGpuProcess(byPid);
            GpuPercent = Math.Clamp(total, 0, 100);
            GpuAvailable = true;
        }
        catch
        {
            // "GPU Engine" category doesn't exist on this machine; don't
            // retry every second.
            _gpuCategoryBroken = true;
            GpuAvailable = false;
        }
    }

    // Pid -> process name, so the busiest GPU app doesn't cost a process
    // lookup every second. Bounded rather than expiring: pids can be recycled,
    // but a stale name in a one-second widget readout is harmless.
    private readonly Dictionary<int, string> _gpuPidNames = new();

    /// <summary>Extracts 1234 from a "pid_1234_luid_…_engtype_3D" instance name.</summary>
    private static int ParsePid(string instanceName)
    {
        const string prefix = "pid_";
        if (!instanceName.StartsWith(prefix, StringComparison.Ordinal))
            return -1;
        int start = prefix.Length;
        int end = start;
        while (end < instanceName.Length && char.IsDigit(instanceName[end]))
            end++;
        return end > start && int.TryParse(instanceName.AsSpan(start, end - start), out int pid)
            ? pid
            : -1;
    }

    private void UpdateTopGpuProcess(Dictionary<int, double> byPid)
    {
        int topPid = -1;
        double topValue = 0;
        foreach (var (pid, value) in byPid)
        {
            if (value > topValue)
            {
                topValue = value;
                topPid = pid;
            }
        }

        // Below ~1% everything is noise; report idle rather than naming
        // whichever background process twitched.
        if (topPid <= 0 || topValue < 1.0)
        {
            TopGpuProcessName = "";
            TopGpuProcessPercent = 0;
            return;
        }

        TopGpuProcessName = ResolveProcessName(topPid);
        TopGpuProcessPercent = Math.Clamp(topValue, 0, 100);
    }

    private string ResolveProcessName(int pid)
    {
        if (_gpuPidNames.TryGetValue(pid, out string? cached))
            return cached;

        string name = "";
        try
        {
            using var proc = Process.GetProcessById(pid);
            name = proc.ProcessName;
        }
        catch
        {
            // Process exited, or access denied on a protected one.
        }

        if (_gpuPidNames.Count > 256)
            _gpuPidNames.Clear();
        _gpuPidNames[pid] = name;
        return name;
    }

    // ----------------------------------------------------------- GPU nvidia

    private bool? _nvidiaSmiWorks; // null = not probed yet
    private volatile bool _nvidiaQueryInFlight;
    private DateTime _lastNvidiaQuery = DateTime.MinValue;

    private void SampleGpuNvidia(bool overwritePercent)
    {
        if (_nvidiaSmiWorks == false)
        {
            if (overwritePercent) GpuAvailable = false;
            return;
        }
        // Poll every 2s when only fetching temp/VRAM, or 1s when also driving GPU %.
        int minGapMs = overwritePercent ? 900 : 1900;
        if (_lastNvidiaQuery != DateTime.MinValue &&
            (DateTime.UtcNow - _lastNvidiaQuery).TotalMilliseconds < minGapMs)
            return;
        if (_nvidiaQueryInFlight)
            return;
        _nvidiaQueryInFlight = true;
        _lastNvidiaQuery = DateTime.UtcNow;

        // Run off the UI thread — Process.Start + WaitForExit can take
        // hundreds of ms and must never stall the widget timer.
        Task.Run(() =>
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "nvidia-smi",
                    Arguments = "--query-gpu=utilization.gpu,temperature.gpu,memory.used,memory.total --format=csv,noheader,nounits",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    _nvidiaSmiWorks = false;
                    if (overwritePercent) GpuAvailable = false;
                    return;
                }

                string line = proc.StandardOutput.ReadLine() ?? "";
                if (!proc.WaitForExit(2000))
                {
                    try { proc.Kill(); } catch { }
                    _nvidiaSmiWorks = false;
                    if (overwritePercent) GpuAvailable = false;
                    return;
                }

                var parts = line.Split(',');
                var inv = System.Globalization.CultureInfo.InvariantCulture;
                if (proc.ExitCode == 0 && parts.Length >= 4)
                {
                    if (overwritePercent && double.TryParse(parts[0].Trim(), inv, out double util))
                    {
                        GpuPercent = Math.Clamp(util, 0, 100);
                        GpuAvailable = true;
                    }
                    if (double.TryParse(parts[1].Trim(), inv, out double temp))
                        GpuTempC = temp;
                    if (double.TryParse(parts[2].Trim(), inv, out double memUsedMb) &&
                        double.TryParse(parts[3].Trim(), inv, out double memTotalMb) &&
                        memTotalMb > 0)
                    {
                        GpuVramUsedBytes = (long)(memUsedMb * 1024 * 1024);
                        GpuVramTotalBytes = (long)(memTotalMb * 1024 * 1024);
                    }
                    _nvidiaSmiWorks = true;
                }
                else
                {
                    _nvidiaSmiWorks = false;
                    if (overwritePercent) GpuAvailable = false;
                }
            }
            catch
            {
                // nvidia-smi not installed (Win32Exception) or failed.
                _nvidiaSmiWorks = false;
                if (overwritePercent) GpuAvailable = false;
            }
            finally
            {
                _nvidiaQueryInFlight = false;
            }
        });
    }

    // -------------------------------------------------------------- Dispose

    public void Dispose()
    {
        _cpuCounter?.Dispose();
        _cpuPerfCounter?.Dispose();
        _cpuTempCounter?.Dispose();
        _diskReadCounter?.Dispose();
        _diskWriteCounter?.Dispose();
        foreach (var counter in _gpuCounters.Values)
            counter.Dispose();
        _gpuCounters.Clear();
    }
}
