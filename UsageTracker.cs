using System.IO;
using System.Text.Json;

namespace Pulse;

/// <summary>
/// Accumulates total bytes transferred today and this month, persisted to
/// %APPDATA%\Pulse\usage.json so totals survive restarts.
/// </summary>
public class UsageTracker
{
    private class UsageData
    {
        public string Day { get; set; } = "";
        public long DayBytes { get; set; }
        public string Month { get; set; } = "";
        public long MonthBytes { get; set; }
    }

    private UsageData _data = new();
    private DateTime _lastSave = DateTime.MinValue;

    public long TodayBytes => _data.DayBytes;
    public long MonthBytes => _data.MonthBytes;

    public static string UsagePath => Path.Combine(Settings.AppDataDir, "usage.json");

    public UsageTracker()
    {
        try
        {
            if (File.Exists(UsagePath))
                _data = JsonSerializer.Deserialize<UsageData>(File.ReadAllText(UsagePath)) ?? new UsageData();
        }
        catch
        {
            _data = new UsageData();
        }
        Rollover();
    }

    /// <summary>Adds bytes to the running totals; autosaves every ~30 seconds.</summary>
    public void Add(long bytes)
    {
        Rollover();
        if (bytes > 0)
        {
            _data.DayBytes += bytes;
            _data.MonthBytes += bytes;
        }
        if ((DateTime.UtcNow - _lastSave).TotalSeconds > 30)
            Save();
    }

    private void Rollover()
    {
        string day = DateTime.Now.ToString("yyyy-MM-dd");
        string month = DateTime.Now.ToString("yyyy-MM");
        if (_data.Day != day) { _data.Day = day; _data.DayBytes = 0; }
        if (_data.Month != month) { _data.Month = month; _data.MonthBytes = 0; }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Settings.AppDataDir);
            File.WriteAllText(UsagePath, JsonSerializer.Serialize(_data));
            _lastSave = DateTime.UtcNow;
        }
        catch
        {
            // Best-effort persistence.
        }
    }

    public static string FormatBytes(long b)
    {
        if (b >= 1L << 30) return $"{b / (double)(1L << 30):0.00} GB";
        if (b >= 1L << 20) return $"{b / (double)(1L << 20):0.0} MB";
        return $"{b / (double)(1L << 10):0.0} KB";
    }

    /// <summary>
    /// Integer-only formatter (no decimals, minimum unit KB, max 3 digits before
    /// rolling up to the next unit) for compact Mini readouts.
    /// </summary>
    public static string FormatBytesInteger(long b)
    {
        double kb = b / 1024.0;
        if (kb < 999.5) return $"{kb:0} KB";
        double mb = kb / 1024.0;
        if (mb < 999.5) return $"{mb:0} MB";
        double gb = mb / 1024.0;
        return $"{gb:0} GB";
    }

    /// <summary>
    /// Normal-mode Disk rate: integer KB/s (no decimals), switching to 1-decimal MB/s and GB/s.
    /// </summary>
    public static string FormatDiskNormal(long bytesPerSec)
    {
        if (bytesPerSec >= 1L << 30) return $"{bytesPerSec / (double)(1L << 30):0.0} GB/s";
        if (bytesPerSec >= 1L << 20) return $"{bytesPerSec / (double)(1L << 20):0.0} MB/s";
        return $"{bytesPerSec / 1024.0:0} KB/s";
    }

    /// <summary>
    /// Tiny-mode Disk rate: always starts at MB/s (no KB).
    /// &lt;= 50 KB/s shows "0.0 MB/s"; above 50 KB/s rounds to 1 decimal ("0.1 MB/s", "5.8 MB/s").
    /// </summary>
    public static string FormatDiskTinyMb(double bytesPerSec)
    {
        if (bytesPerSec <= 50.0 * 1024.0)
            return "0.0 MB/s";
        double mb = bytesPerSec / (1024.0 * 1024.0);
        double rounded = Math.Max(0.1, Math.Round(mb, 1, MidpointRounding.AwayFromZero));
        if (rounded >= 1000.0)
            return $"{rounded / 1024.0:0.0} GB/s";
        return $"{rounded:0.0} MB/s";
    }
}
