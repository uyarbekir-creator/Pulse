using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Media = System.Windows.Media;
using Drawing = System.Drawing;
using WinForms = System.Windows.Forms;

namespace Pulse;

public partial class MainWindow : Window
{
    private readonly Settings _settings;
    private readonly SpeedMonitor _monitor = new();
    private readonly SystemMonitor _sysMonitor = new();
    private readonly UsageTracker _usage = new();
    private readonly DispatcherTimer _timer = new();

    // Experimental subsystems.
    private readonly OutageMonitor _outage;
    private readonly WeatherMonitor _weather = new();
    private readonly HistoryRecorder _history = new();
    private readonly AppTrafficMonitor _perApp = new();
    private readonly GeigerPlayer _geiger = new();
    private bool _embedded;
    private DateTime _lastTopTake = DateTime.UtcNow;

    // Traffic particles.
    private sealed class Particle
    {
        public required System.Windows.Shapes.Ellipse Shape;
        public double Y;
        public double VelocityY;
    }
    private readonly DispatcherTimer _particleTimer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private readonly List<Particle> _particles = new();
    private readonly Random _rng = new();
    private double _particleCreditDown, _particleCreditUp;

    // Only two particle colors ever occur; share one frozen brush each
    // instead of allocating a new SolidColorBrush per spawn (up to ~44/sec).
    private static readonly Media.SolidColorBrush ParticleDownBrush = FrozenBrush(0x90, 0x81, 0xC7, 0x84);
    private static readonly Media.SolidColorBrush ParticleUpBrush = FrozenBrush(0x90, 0xBA, 0x68, 0xC8);

    private static Media.SolidColorBrush FrozenBrush(byte a, byte r, byte g, byte b)
    {
        var brush = new Media.SolidColorBrush(Media.Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    private WinForms.NotifyIcon? _trayIcon;
    private Drawing.Icon? _trayIconImage;
    private bool _trayIconIsStatic;

    // Speed history for the sparkline (fixed 60 samples, shifted left).
    private const int HistoryLength = 60;
    private readonly double[] _downHistory = new double[HistoryLength];
    private readonly double[] _upHistory = new double[HistoryLength];
    // System-stat histories (percent 0-100) share the network cursor pair so
    // every sparkline advances in lockstep.
    private readonly double[] _cpuHistory = new double[HistoryLength];
    private readonly double[] _ramHistory = new double[HistoryLength];
    private readonly double[] _gpuHistory = new double[HistoryLength];
    private int _historyHead;  // ring-buffer write cursor
    private int _historyCount; // samples held so far, caps at HistoryLength

    private long? _pingMs;
    private bool _pingInFlight;

    private bool _userHidden;          // hidden via tray/hotkey (vs fullscreen auto-hide)
    private bool _hiddenByFullscreen;
    private bool _hotkeyRegistered;

    // Win32 interop.
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WM_HOTKEY = 0x0312;
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_MINIMIZE = 0xF020;
    private const int HOTKEY_ID = 1;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint VK_S = 0x53;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // Pin-to-desktop: keep the window glued to the bottom of the z-order.
    private const int WM_WINDOWPOSCHANGING = 0x0046;
    private static readonly IntPtr HWND_BOTTOM = new(1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS
    {
        public IntPtr hwnd;
        public IntPtr hwndInsertAfter;
        public int x, y, cx, cy;
        public uint flags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    private const uint GW_HWNDLAST = 1;
    private const uint GW_HWNDPREV = 3;

    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder sb, int max);

    private bool _allowZOrderChange;

    /// <summary>
    /// Walks the z-order from the bottom up and returns the lowest window
    /// that is not part of the desktop itself (Progman/WorkerW). Inserting
    /// the widget below that window pins it directly above the wallpaper —
    /// plain HWND_BOTTOM would put it UNDER the wallpaper window, invisible.
    /// </summary>
    private IntPtr FindLowestNonDesktopWindow(IntPtr own)
    {
        IntPtr w = GetWindow(GetTopWindow(IntPtr.Zero), GW_HWNDLAST);
        var sb = new System.Text.StringBuilder(64);
        int guard = 0;
        while (w != IntPtr.Zero && guard++ < 500)
        {
            if (w != own)
            {
                sb.Clear();
                GetClassName(w, sb, 64);
                string cls = sb.ToString();
                if (cls != "Progman" && cls != "WorkerW")
                    return w;
            }
            w = GetWindow(w, GW_HWNDPREV);
        }
        return IntPtr.Zero;
    }

    public MainWindow()
    {
        InitializeComponent();
        _settings = Settings.Load();
        _monitor.AdapterFilterId = _settings.AdapterId;
        InitFrames();

        _outage = new OutageMonitor(() => _settings.PingHost);
        _outage.Recovered += duration =>
            _trayIcon?.ShowBalloonTip(4000, "Internet restored",
                $"Connection was down for {OutageMonitor.FormatDuration(duration)}.",
                WinForms.ToolTipIcon.Info);

        _timer.Tick += (_, _) => OnTick();
        _particleTimer.Tick += (_, _) => ParticleTick();

        // Win+D (show desktop) minimizes every window, including tool windows.
        // A widget should survive it: restore immediately without activating.
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
                if (_embedded)
                    ApplyEmbedded(); // re-assert bottom z-order
            }
        };
        SourceInitialized += OnSourceInitialized;
        Loaded += OnLoaded;
        Closing += OnClosing;
        MouseLeftButtonDown += OnMouseLeftButtonDown;

        BuildContextMenu();
    }

    /// <summary>Called by App after construction.</summary>
    public void InitializeFromSettings()
    {
        // Upgrade a legacy Run-key autostart entry (which Windows ignores for
        // elevated apps) to a working logon Scheduled Task.
        StartupManager.MigrateIfNeeded();

        ApplySettings();
        SetupTray();

        // Start sampling immediately (independent of visibility so the tray
        // tooltip stays live even when the widget is hidden).
        _monitor.Sample();
        RestartTimer();
        CheckForUpdatesBackground();

        // Always show on launch. Hiding is per-session only — persisting a
        // hidden state made the widget seem to vanish after a reboot.
        ShowWidget();
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        // Apply tool-window extended style so we don't appear in Alt-Tab.
        var helper = new WindowInteropHelper(this);
        int exStyle = GetWindowLong(helper.Handle, GWL_EXSTYLE);
        exStyle |= WS_EX_TOOLWINDOW;
        exStyle &= ~WS_EX_APPWINDOW;
        SetWindowLong(helper.Handle, GWL_EXSTYLE, exStyle);

        HwndSource.FromHwnd(helper.Handle)?.AddHook(WndProc);
        ApplyClickThrough();
        ApplyHotkey();
        ApplyEmbedded();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            if (_userHidden) ShowWidget(); else HideWidget();
            handled = true;
        }
        else if (msg == WM_SYSCOMMAND && (wParam.ToInt32() & 0xFFF0) == SC_MINIMIZE)
        {
            // Swallow minimize requests (Win+D "show desktop" and the like) —
            // the StateChanged handler catches whatever bypasses this message.
            handled = true;
        }
        else if (msg == WM_WINDOWPOSCHANGING && _embedded && !_allowZOrderChange)
        {
            // Pinned to desktop: freeze the z-order so clicks can't raise the
            // widget above other windows (its position above the wallpaper is
            // set once in ApplyEmbedded).
            var wp = Marshal.PtrToStructure<WINDOWPOS>(lParam);
            wp.flags |= SWP_NOZORDER;
            Marshal.StructureToPtr(wp, lParam, false);
        }
        return IntPtr.Zero;
    }

    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        // Position after layout so ActualWidth/Height are known.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyPosition));
    }

    // ---------------------------------------------------------------- Timer

    private void RestartTimer()
    {
        _timer.Stop();
        _timer.Interval = TimeSpan.FromSeconds(Math.Max(0.25, _settings.RefreshIntervalSeconds));
        _timer.Start();
    }

    private void OnTick()
    {
        _monitor.Sample();
        // Only sample system counters when the AIO panel is on, so the
        // default network-only widget never touches PerformanceCounter.
        if (_settings.ShowSystemStats)
            _sysMonitor.Sample();
        _usage.Add(_monitor.LastDeltaBytes);

        string down;
        string up;
        string downInt;
        string upInt;
        if (!_monitor.HasNetwork)
        {
            down = downInt = "—";
            up = upInt = "—";
        }
        else
        {
            down = SpeedMonitor.Format(_monitor.DownloadBytesPerSec, _settings.Unit);
            up = SpeedMonitor.Format(_monitor.UploadBytesPerSec, _settings.Unit);
            downInt = SpeedMonitor.FormatInteger(_monitor.DownloadBytesPerSec, _settings.Unit);
            upInt = SpeedMonitor.FormatInteger(_monitor.UploadBytesPerSec, _settings.Unit);
        }

        DownText.Text = down;
        UpText.Text = up;
        CDownText.Text = down;
        CUpText.Text = up;
        TinyDownText.Text = downInt;
        TinyUpText.Text = upInt;

        _history.Record(_monitor.DownloadBytesPerSec, _monitor.UploadBytesPerSec, _pingMs);
        _geiger.SetRate(_monitor.DownloadBytesPerSec + _monitor.UploadBytesPerSec);

        UpdateInfoLine();
        UpdateWeather();
        UpdateSystemStats(); // writes text + raw history samples, before the cursor advances
        UpdateGraph();       // writes down/up history and advances the shared ring cursor
        UpdateSystemGraphs();// redraws CPU/RAM/GPU sparklines from the now-advanced cursor
        UpdateTopApp();
        UpdateTray(down, up);
        UpdatePing();
        UpdateFullscreenHide();
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s.Substring(0, max);

    // ------------------------------------------------------------ Ping/info

    private async void UpdatePing()
    {
        if (!_settings.ShowPing || _pingInFlight)
            return;

        _pingInFlight = true;
        _pingMs = await NetworkPing.PingAsync(_settings.PingHost, 1000);
        _pingInFlight = false;
    }

    private void UpdateInfoLine()
    {
        bool mini = _settings.ViewMode == ViewMode.Mini;
        bool tiny = _settings.ViewMode == ViewMode.Tiny;
        PingPanel.Visibility = (!tiny && _settings.ShowPing) ? Visibility.Visible : Visibility.Collapsed;
        PingHeader.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        CMiniPingText.Visibility = Visibility.Collapsed;
        TinyPingText.Visibility = _settings.ShowPing ? Visibility.Visible : Visibility.Collapsed;

        if (_settings.ShowPing)
        {
            string ping = _pingMs.HasValue ? $"{_pingMs} ms" : "— ms";
            PingText.Text = ping;
            TinyPingText.Text = ping;
        }

        if (mini || tiny)
        {
            InfoText.Visibility = Visibility.Collapsed;
            return;
        }

        var parts = new List<string>();
        if (_settings.ShowUsage)
            parts.Add($"{UsageTracker.FormatBytes(_usage.TodayBytes)} today");
        if (_settings.OutageLogging && _outage.IsDown)
            parts.Add("⚠ offline");

        if (parts.Count == 0)
        {
            InfoText.Visibility = Visibility.Collapsed;
            return;
        }
        InfoText.Visibility = Visibility.Visible;
        InfoText.Text = string.Join("  ·  ", parts);
    }

    // ---------------------------------------------------------------- Graph

    private void UpdateGraph()
    {
        _downHistory[_historyHead] = _monitor.DownloadBytesPerSec;
        _upHistory[_historyHead] = _monitor.UploadBytesPerSec;
        _historyHead = (_historyHead + 1) % HistoryLength;
        if (_historyCount < HistoryLength)
            _historyCount++;

        if (!_settings.ShowGraph)
            return;

        double w = GraphCanvas.Width;
        double h = GraphCanvas.Height;

        // Floor of 10 KB/s so idle noise doesn't fill the whole graph.
        double max = 10 * 1024;
        for (int i = 0; i < HistoryLength; i++)
        {
            if (_downHistory[i] > max) max = _downHistory[i];
            if (_upHistory[i] > max) max = _upHistory[i];
        }

        DownLine.Points = BuildPoints(_downHistory, max, w, h);
        UpLine.Points = BuildPoints(_upHistory, max, w, h);
    }

    private Media.PointCollection BuildPoints(double[] data, double max, double w, double h)
    {
        // Oldest slot: index 0 while still filling, else the ring's write
        // cursor (about to be overwritten, so it holds the oldest sample).
        int oldest = _historyCount < HistoryLength ? 0 : _historyHead;

        var pts = new Media.PointCollection();
        for (int k = 0; k < _historyCount; k++)
        {
            // Same temporal-position formula the old shifting-array version
            // used, so newest is always pinned to the right edge (x = w).
            int i = HistoryLength - _historyCount + k;
            int idx = (oldest + k) % HistoryLength;
            double x = (double)i / (HistoryLength - 1) * w;
            double y = h - 1 - Math.Min(1.0, data[idx] / max) * (h - 2);
            pts.Add(new System.Windows.Point(x, y));
        }
        return pts;
    }

    // -------------------------------------------------------------- Weather

    private void UpdateWeather()
    {
        WeatherPanel.Visibility = _settings.ShowWeather ? Visibility.Visible : Visibility.Collapsed;
        if (!_settings.ShowWeather)
            return;

        if (!_weather.Available)
        {
            WeatherTempText.Text = "—";
            WeatherMiniTempText.Text = "—";
            TinyWeatherText.Text = "—";
            WeatherHighRun.Text = "—";
            WeatherLowRun.Text = "";
            WeatherCityText.Text = "";
            return;
        }

        string degree = _settings.WeatherFahrenheit ? "°F" : "°C";
        string tempStr = $"{_weather.CurrentTemp:0}{degree}";
        WeatherTempText.Text = tempStr;
        WeatherMiniTempText.Text = tempStr;
        TinyWeatherText.Text = tempStr;
        WeatherHighRun.Text = $"H {_weather.HighTemp:0}°";
        WeatherLowRun.Text = $"L {_weather.LowTemp:0}°";
        WeatherCityText.Text = Truncate(_weather.City, 14);
    }

    /// <summary>The °F/°C radio pair inside the weather frame.</summary>
    private void OnWeatherUnitChecked(object sender, RoutedEventArgs e)
    {
        if (_syncingWeatherUnit)
            return; // we're setting IsChecked ourselves; not a user click

        bool fahrenheit = ReferenceEquals(sender, WeatherFahrenheitRadio);
        if (fahrenheit == _settings.WeatherFahrenheit)
            return;

        _settings.WeatherFahrenheit = fahrenheit;
        _weather.Fahrenheit = fahrenheit; // refetches in the new unit
        _settings.Save();
    }

    private bool _syncingWeatherUnit;

    private void SyncWeatherUnitRadios()
    {
        _syncingWeatherUnit = true;
        WeatherFahrenheitRadio.IsChecked = _settings.WeatherFahrenheit;
        WeatherCelsiusRadio.IsChecked = !_settings.WeatherFahrenheit;
        _syncingWeatherUnit = false;
    }

    // ---------------------------------------------------------- AIO monitor

    private void UpdateSystemStats()
    {
        bool on = _settings.ShowSystemStats;
        CpuPanel.Visibility = on && _settings.ShowCpu ? Visibility.Visible : Visibility.Collapsed;
        RamPanel.Visibility = on && _settings.ShowRam ? Visibility.Visible : Visibility.Collapsed;
        GpuPanel.Visibility = on && _settings.ShowGpu ? Visibility.Visible : Visibility.Collapsed;
        DiskPanel.Visibility = on && _settings.ShowDisk ? Visibility.Visible : Visibility.Collapsed;

        // This runs every tick; only re-fit the layout when something actually
        // appeared or disappeared, instead of thrashing it once a second.
        CheckVisibilityChanged();

        if (!on)
            return;

        double ramPct = _sysMonitor.RamTotalBytes > 0
            ? 100.0 * _sysMonitor.RamUsedBytes / _sysMonitor.RamTotalBytes
            : 0;
        double gpuPct = _sysMonitor.GpuAvailable ? _sysMonitor.GpuPercent : 0;
        bool mini = _settings.ViewMode == ViewMode.Mini;
        bool normal = _settings.ViewMode == ViewMode.Normal;

        if (_settings.ShowCpu)
        {
            string cpuPctStr = $"{_sysMonitor.CpuPercent:0}%";
            CpuText.Text = cpuPctStr;
            TinyCpuText.Text = cpuPctStr;
            CpuGhzText.Text = _sysMonitor.CpuGhz > 0 ? $"{_sysMonitor.CpuGhz:0.00} GHz" : "";
            if (normal && _sysMonitor.CpuTempC.HasValue)
            {
                CpuTempText.Text = $"{_sysMonitor.CpuTempC.Value:0}°C";
                CpuTempText.Visibility = Visibility.Visible;
            }
            else
            {
                CpuTempText.Visibility = Visibility.Collapsed;
            }

            if (_sysMonitor.TopCpuProcessName.Length > 0)
            {
                CpuTopText.Text = Truncate(_sysMonitor.TopCpuProcessName, 10);
                CpuTopValText.Text = $"{_sysMonitor.TopCpuProcessPercent:0}%";
            }
            else
            {
                CpuTopText.Text = "—";
                CpuTopValText.Text = "";
            }
        }

        const double bytesPerGb = 1024.0 * 1024.0 * 1024.0;

        if (_settings.ShowRam)
        {
            double ramUsedGb = _sysMonitor.RamUsedBytes / bytesPerGb;
            double ramTotalGb = _sysMonitor.RamTotalBytes / bytesPerGb;
            string ramPctStr = $"{ramPct:0}%";
            RamPercentText.Text = ramPctStr;
            TinyRamText.Text = ramPctStr;
            RamText.Text = $"{ramUsedGb:0.0}/{ramTotalGb:0.0} GB";
            if (_sysMonitor.TopRamProcessName.Length > 0)
            {
                RamTopText.Text = Truncate(_sysMonitor.TopRamProcessName, 10);
                RamTopValText.Text = UsageTracker.FormatBytes(_sysMonitor.TopRamProcessBytes);
            }
            else
            {
                RamTopText.Text = "—";
                RamTopValText.Text = "";
            }
        }

        if (_settings.ShowGpu)
        {
            GpuNameText.Text = _sysMonitor.ActiveGpuShortName;
            string gpuStr = _sysMonitor.GpuAvailable ? $"{gpuPct:0}%" : "—";
            GpuText.Text = gpuStr;
            TinyGpuText.Text = gpuStr;
            // GPU temperature is shown only in Normal mode (hidden in Mini & Tiny).
            if (normal && _sysMonitor.GpuTempC.HasValue)
            {
                GpuTempText.Text = $"{_sysMonitor.GpuTempC.Value:0}°C";
                GpuTempText.Visibility = Visibility.Visible;
            }
            else
            {
                GpuTempText.Visibility = Visibility.Collapsed;
            }
            if (_sysMonitor.GpuVramTotalBytes > 0)
            {
                double vramUsedGb = _sysMonitor.GpuVramUsedBytes / bytesPerGb;
                double vramTotalGb = _sysMonitor.GpuVramTotalBytes / bytesPerGb;
                GpuVramText.Text = $"{vramUsedGb:0.0}/{vramTotalGb:0.0} GB";
                GpuVramText.Visibility = Visibility.Visible;
            }
            else
            {
                GpuVramText.Visibility = Visibility.Collapsed;
            }
            if (_sysMonitor.TopGpuProcessName.Length > 0)
            {
                GpuTopText.Text = Truncate(_sysMonitor.TopGpuProcessName, 10);
                GpuTopValText.Text = $"{_sysMonitor.TopGpuProcessPercent:0}%";
            }
            else
            {
                GpuTopText.Text = "—";
                GpuTopValText.Text = "";
            }
        }

        if (_settings.ShowDisk)
        {
            string readInt = $"{UsageTracker.FormatBytesInteger((long)_sysMonitor.DiskReadBytesPerSec)}/s";
            string writeInt = $"{UsageTracker.FormatBytesInteger((long)_sysMonitor.DiskWriteBytesPerSec)}/s";
            DiskReadText.Text = UsageTracker.FormatDiskNormal((long)_sysMonitor.DiskReadBytesPerSec);
            DiskWriteText.Text = UsageTracker.FormatDiskNormal((long)_sysMonitor.DiskWriteBytesPerSec);
            DiskMiniReadText.Text = readInt;
            DiskMiniWriteText.Text = writeInt;
            TinyDiskReadText.Text = UsageTracker.FormatDiskTinyMb(_sysMonitor.DiskReadBytesPerSec);
            TinyDiskWriteText.Text = UsageTracker.FormatDiskTinyMb(_sysMonitor.DiskWriteBytesPerSec);
            DiskSpaceText.Text = string.Join("\n", _sysMonitor.DriveSpaces.Select(d =>
            {
                double usedGb = d.UsedBytes / bytesPerGb;
                double totalGb = d.TotalBytes / bytesPerGb;
                double pct = d.TotalBytes > 0 ? 100.0 * d.UsedBytes / d.TotalBytes : 0;
                return $"{d.Letter}{usedGb:0}/{totalGb:0} GB({pct:0}%)";
            }));
        }

        // Record raw samples at the not-yet-advanced cursor, same slot
        // UpdateGraph is about to write the network samples into.
        _cpuHistory[_historyHead] = _sysMonitor.CpuPercent;
        _ramHistory[_historyHead] = ramPct;
        _gpuHistory[_historyHead] = gpuPct;
    }

    private void UpdateSystemGraphs()
    {
        if (!_settings.ShowSystemStats)
            return;

        if (_settings.ShowCpu && _settings.ShowCpuGraph)
            CpuLine.Points = BuildPoints(_cpuHistory, 100, CpuGraph.Width, CpuGraph.Height);
        if (_settings.ShowRam && _settings.ShowRamGraph)
            RamLine.Points = BuildPoints(_ramHistory, 100, RamGraph.Width, RamGraph.Height);
        if (_settings.ShowGpu && _settings.ShowGpuGraph)
            GpuLine.Points = BuildPoints(_gpuHistory, 100, GpuGraph.Width, GpuGraph.Height);
    }

    // ------------------------------------------------------ Modular frames

    // Every section is a Canvas child placed into a generated slot. Dragging a
    // frame by the grip in its lower-left corner swaps it with whichever frame
    // the pointer is over — frames never move freely, so they can't overlap or
    // drift. The resulting order lives in settings and survives restarts.
    private const double FrameGap = 4; // gap left between frames

    private Dictionary<string, Border> _frames = new();

    private Border? _dragFrame;
    private string? _dragId;

    private bool _inRelayout;
    private bool _relayoutPending;
    private bool _boundsPending;
    private string _lastVisibilitySignature = "";
    private double _lastEqualizedWidth;

    private void InitFrames()
    {
        _frames = new Dictionary<string, Border>
        {
            ["Network"] = NetworkFrame,
            ["Cpu"] = CpuPanel,
            ["Ram"] = RamPanel,
            ["Gpu"] = GpuPanel,
            ["Disk"] = DiskPanel,
            ["Weather"] = WeatherPanel,
        };

        // Content-driven size changes (drive list growing a line or widening,
        // font change) must re-fit the window. Trigger a full relayout only
        // when a frame actually exceeds the current equalized width, so it
        // never recurses.
        foreach (var frame in _frames.Values)
            frame.SizeChanged += (_, e) =>
            {
                if (_inRelayout) return;
                if (e.WidthChanged && frame.ActualWidth > _lastEqualizedWidth + 0.5)
                    RequestRelayout();
                else
                    RequestBoundsUpdate();
            };
    }

    // ---------------------------------------------------------- Nocturne skin

    // The widget's single look, taken from the "Nocturne" design system: a
    // near-neutral blue-grey ground with the frames raised onto their own
    // surface tone and separated by hairlines, 8px radii and a soft ambient
    // shadow. Values are that system's tokens.
    private static readonly Media.SolidColorBrush NocturneHairline = FrozenBrush(0xFF, 0x3F, 0x42, 0x4D);
    private static readonly Media.SolidColorBrush NocturneText = FrozenBrush(0xFF, 0xE9, 0xE9, 0xED);

    /// <summary>
    /// Lifts each frame onto the surface tone, faded to match the card. The
    /// hairline stays fully opaque at every setting so the frames keep their
    /// shape even when the fills have gone completely.
    /// </summary>
    private void ApplyFrameSkin(byte fillAlpha)
    {
        // Keep alpha >= 1 so Win32 layered hit-testing still catches clicks
        // everywhere inside every box even when Opacity is slid down to 0%.
        byte hitAlpha = fillAlpha == 0 ? (byte)1 : fillAlpha;
        var surface = new Media.SolidColorBrush(
            Media.Color.FromArgb(hitAlpha, 0x23, 0x25, 0x32)); // --color-surface
        surface.Freeze();

        double radius = 8 * _settings.ScaleFactor; // --radius-md
        foreach (var frame in _frames.Values)
        {
            frame.Background = surface;
            frame.BorderBrush = NocturneHairline;
            frame.CornerRadius = new CornerRadius(radius);
        }

        double tinyRadius = 5 * _settings.ScaleFactor;
        foreach (var box in new[] { TinyNetBox, TinyCpuBox, TinyRamBox, TinyGpuBox, TinyDiskBox, TinyWeatherBox })
        {
            box.Background = surface;
            box.BorderBrush = NocturneHairline;
            box.CornerRadius = new CornerRadius(tinyRadius);
        }
    }

    private static bool IsShown(UIElement e) => e.Visibility == Visibility.Visible;

    /// <summary>Re-fits the layout only when the set of visible frames changed
    /// (called every tick, so it must stay cheap and quiet otherwise).</summary>
    private void CheckVisibilityChanged()
    {
        var sb = new System.Text.StringBuilder(_frames.Count);
        foreach (var frame in _frames.Values)
            sb.Append(IsShown(frame) ? '1' : '0');
        string signature = sb.ToString();
        if (signature == _lastVisibilitySignature)
            return;
        _lastVisibilitySignature = signature;
        RequestRelayout();
    }

    private static double CanvasLeft(UIElement e)
    {
        double v = Canvas.GetLeft(e);
        return double.IsNaN(v) ? 0 : v;
    }

    private static double CanvasTop(UIElement e)
    {
        double v = Canvas.GetTop(e);
        return double.IsNaN(v) ? 0 : v;
    }

    /// <summary>Full re-fit: equalize AIO widths, seed any missing positions,
    /// place every frame, resize the canvas. Deferred so frames have been
    /// measured (ActualWidth/Height) before it runs.</summary>
    private void RequestRelayout()
    {
        if (_relayoutPending)
            return;
        _relayoutPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _relayoutPending = false;
            RelayoutFrames();
        }));
    }

    private void RequestBoundsUpdate()
    {
        if (_boundsPending || _inRelayout)
            return;
        _boundsPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            _boundsPending = false;
            UpdateCanvasBounds();
        }));
    }

    private void RelayoutFrames()
    {
        if (_inRelayout || _frames.Count == 0)
            return;
        _inRelayout = true;
        try
        {
            ApplyEqualFrameWidths();
            EnsureFrameOrder();
            LayoutFrames();
            UpdateCanvasBounds();
        }
        finally
        {
            _inRelayout = false;
        }
    }

    /// <summary>
    /// Gives every frame the same width so they line up in columns wherever
    /// the user drags them, while each keeps its natural height — matching
    /// heights too made every frame as tall as the tallest and wasted a lot
    /// of vertical space. The old layout got equal widths from a shared-size
    /// Grid column; as independent Canvas children it has to be applied by
    /// hand. MinWidth is cleared before measuring, otherwise each pass would
    /// ratchet upward and frames could never shrink back after the font size
    /// drops or a metric is switched off.
    /// </summary>
    private void ApplyEqualFrameWidths()
    {
        foreach (var frame in _frames.Values)
        {
            frame.MinWidth = 0;
            frame.MinHeight = 0; // height is content-driven; clear any earlier value
        }
        FrameCanvas.UpdateLayout();

        double widest = 0;
        foreach (var frame in _frames.Values)
        {
            if (!IsShown(frame))
                continue;
            widest = Math.Max(widest, frame.ActualWidth);
        }
        if (widest <= 0)
            return;

        _lastEqualizedWidth = widest;
        foreach (var frame in _frames.Values)
            frame.MinWidth = widest;
        FrameCanvas.UpdateLayout();
    }

    /// <summary>Arrangement order used on a fresh install.</summary>
    private static readonly string[] DefaultFrameOrder =
        { "Network", "Cpu", "Ram", "Gpu", "Disk", "Weather" };

    /// <summary>
    /// Frames live in a flow of slots rather than at free coordinates, so the
    /// order list is the whole layout state. Repairs it on load: fills in a
    /// fresh default, migrates an older free-position layout by reading the
    /// arrangement top-to-bottom, and reconciles ids added or removed by an
    /// upgrade.
    /// </summary>
    private void EnsureFrameOrder()
    {
        var order = _settings.FrameOrder;

        if (order.Count == 0 && _settings.FramePositions.Count > 0)
        {
            // Migrate from the old free-positioning layout: read the frames in
            // reading order so the user's arrangement roughly survives.
            order.AddRange(_settings.FramePositions
                .Where(kv => kv.Value.Length >= 2 && _frames.ContainsKey(kv.Key))
                .OrderBy(kv => kv.Value[1])
                .ThenBy(kv => kv.Value[0])
                .Select(kv => kv.Key));
            _settings.FramePositions.Clear();
        }

        // Drop ids this build no longer has, and append any it gained.
        order.RemoveAll(id => !_frames.ContainsKey(id));
        var seen = new HashSet<string>(order);
        foreach (string id in DefaultFrameOrder)
            if (_frames.ContainsKey(id) && seen.Add(id))
                order.Add(id);
    }

    /// <summary>
    /// Places the visible frames into a left-to-right, top-to-bottom flow —
    /// one column when SysSingleColumn is set, otherwise two. Because every
    /// slot is derived from the running total, frames can never overlap and
    /// never drift; reordering the list is the only way to move one.
    /// </summary>
    private void LayoutFrames()
    {
        var visible = _settings.FrameOrder
            .Where(id => _frames.TryGetValue(id, out var f) && IsShown(f))
            .Select(id => _frames[id])
            .ToList();
        if (visible.Count == 0)
            return;

        double columnWidth = visible.Max(f => f.ActualWidth); // equalized already
        int perRow = _settings.SysSingleColumn ? 1 : 2;

        double rowTop = 0, rowHeight = 0;
        for (int i = 0; i < visible.Count; i++)
        {
            int column = i % perRow;
            if (column == 0 && i > 0)
            {
                rowTop += rowHeight + FrameGap;
                rowHeight = 0;
            }
            Canvas.SetLeft(visible[i], column * (columnWidth + FrameGap));
            Canvas.SetTop(visible[i], rowTop);
            rowHeight = Math.Max(rowHeight, visible[i].ActualHeight);
        }
    }

    /// <summary>
    /// A Canvas has no intrinsic size, so the window's SizeToContent has
    /// nothing to measure until its Width/Height are set from the frames'
    /// bounding box.
    /// </summary>
    private void UpdateCanvasBounds()
    {
        double width = 0, height = 0;
        foreach (var frame in _frames.Values)
        {
            if (!IsShown(frame))
                continue;
            width = Math.Max(width, CanvasLeft(frame) + frame.ActualWidth);
            height = Math.Max(height, CanvasTop(frame) + frame.ActualHeight);
        }
        FrameCanvas.Width = Math.Max(0, width);
        FrameCanvas.Height = Math.Max(0, height);
    }

    private void ResetFrameLayout()
    {
        _settings.FrameOrder.Clear();
        _settings.FramePositions.Clear();
        RelayoutFrames();
        _settings.Save();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyPosition));
    }

    // -------------------------------------------------------- Frame dragging

    private void OnGripDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border grip || grip.Tag is not string id)
            return;
        if (!_frames.TryGetValue(id, out var frame))
            return;

        _dragFrame = frame;
        _dragId = id;
        frame.Opacity = 0.6; // the only visual cue, since the frame stays in its slot
        grip.CaptureMouse();

        // Critical: the window itself handles MouseLeftButtonDown with
        // DragMove(). Without swallowing the event here, grabbing a grip would
        // drag the whole widget instead of the frame.
        e.Handled = true;
    }

    // Fully qualified: WinForms also defines MouseEventArgs.
    private void OnGripMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragFrame == null || _dragId == null)
            return;
        if (sender is not Border grip || !grip.IsMouseCaptured)
            return;

        // Frames never follow the cursor — they only trade slots. Whichever
        // frame the pointer is over swaps places with the dragged one, so the
        // layout stays a tidy flow and two frames can never overlap.
        var point = e.GetPosition(FrameCanvas);
        string? targetId = FrameIdAt(point, excludeId: _dragId);
        if (targetId != null)
        {
            SwapFrames(_dragId, targetId);
            LayoutFrames();
            UpdateCanvasBounds();
        }
        e.Handled = true;
    }

    /// <summary>Visible frame whose slot contains this canvas point, if any.</summary>
    private string? FrameIdAt(System.Windows.Point point, string? excludeId)
    {
        foreach (var (id, frame) in _frames)
        {
            if (id == excludeId || !IsShown(frame))
                continue;
            double x = CanvasLeft(frame), y = CanvasTop(frame);
            if (point.X >= x && point.X <= x + frame.ActualWidth &&
                point.Y >= y && point.Y <= y + frame.ActualHeight)
                return id;
        }
        return null;
    }

    private void SwapFrames(string a, string b)
    {
        var order = _settings.FrameOrder;
        int i = order.IndexOf(a), j = order.IndexOf(b);
        if (i < 0 || j < 0)
            return;
        (order[i], order[j]) = (order[j], order[i]);
    }

    private void OnGripUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is Border grip && grip.IsMouseCaptured)
            grip.ReleaseMouseCapture();

        if (_dragFrame != null)
        {
            _dragFrame.Opacity = 1;
            LayoutFrames();
            UpdateCanvasBounds();
            _settings.Save();
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyPosition));
        }

        _dragFrame = null;
        _dragId = null;
        e.Handled = true;
    }

    // ------------------------------------------------- Experimental features

    private void UpdateTopApp()
    {
        if (!_settings.PerAppStats)
        {
            TopAppPanel.Visibility = Visibility.Collapsed;
            return;
        }

        TopAppPanel.Visibility = Visibility.Visible;
        if (!_perApp.IsRunning)
        {
            SetTopApp(AppTrafficMonitor.IsElevated
                ? "per-app: unavailable"
                : "run as administrator", "");
            return;
        }

        var now = DateTime.UtcNow;
        double elapsed = (now - _lastTopTake).TotalSeconds;
        if (elapsed < 0.9)
            return;
        _lastTopTake = now;

        var top = _perApp.TakeTop();
        if (top == null || top.Value.Bytes < 2048)
        {
            SetTopApp("top: —", "");
            return;
        }
        SetTopApp(Truncate(top.Value.Name, 14),
            SpeedMonitor.Format(top.Value.Bytes / elapsed, _settings.Unit));
    }

    private void SetTopApp(string name, string speed)
    {
        TopAppNameText.Text = name;
        TopAppSpeedText.Text = speed;
    }

    private void ParticleTick()
    {
        const double dt = 0.033;
        double w = ParticleCanvas.ActualWidth;
        double h = ParticleCanvas.ActualHeight;
        if (w <= 0 || h <= 0 || !IsVisible)
            return;

        static double SpawnRate(double bps) =>
            bps < 300 ? 0 : Math.Min(22, 3.0 * Math.Log10(bps / 100.0));

        _particleCreditDown += SpawnRate(_monitor.DownloadBytesPerSec) * dt;
        _particleCreditUp += SpawnRate(_monitor.UploadBytesPerSec) * dt;

        while (_particleCreditDown >= 1 && _particles.Count < 70)
        {
            _particleCreditDown -= 1;
            SpawnParticle(down: true, w, h);
        }
        while (_particleCreditUp >= 1 && _particles.Count < 70)
        {
            _particleCreditUp -= 1;
            SpawnParticle(down: false, w, h);
        }

        for (int i = _particles.Count - 1; i >= 0; i--)
        {
            var p = _particles[i];
            p.Y += p.VelocityY * dt;
            System.Windows.Controls.Canvas.SetTop(p.Shape, p.Y);
            if (p.Y < -6 || p.Y > h + 6)
            {
                ParticleCanvas.Children.Remove(p.Shape);
                _particles.RemoveAt(i);
            }
        }
    }

    private void SpawnParticle(bool down, double w, double h)
    {
        double size = 2 + _rng.NextDouble() * 2;
        var shape = new System.Windows.Shapes.Ellipse
        {
            Width = size,
            Height = size,
            Fill = down ? ParticleDownBrush : ParticleUpBrush
        };

        double y = down ? -4 : h + 4;
        double vy = (28 + _rng.NextDouble() * 45) * (down ? 1 : -1);

        System.Windows.Controls.Canvas.SetLeft(shape, _rng.NextDouble() * Math.Max(1, w - size));
        System.Windows.Controls.Canvas.SetTop(shape, y);
        ParticleCanvas.Children.Add(shape);
        _particles.Add(new Particle { Shape = shape, Y = y, VelocityY = vy });
    }

    private void ClearParticles()
    {
        foreach (var p in _particles)
            ParticleCanvas.Children.Remove(p.Shape);
        _particles.Clear();
        _particleCreditDown = _particleCreditUp = 0;
    }

    private void ApplyEmbedded()
    {
        _embedded = _settings.DesktopEmbedded;
        ApplyTopmost();

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        if (_embedded)
        {
            // Pin just above the desktop/wallpaper windows (NOT absolute
            // bottom — that hides the widget behind the wallpaper).
            IntPtr above = FindLowestNonDesktopWindow(handle);
            _allowZOrderChange = true;
            SetWindowPos(handle, above != IntPtr.Zero ? above : HWND_BOTTOM,
                0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            _allowZOrderChange = false;
        }
    }

    private void ApplyTopmost() => Topmost = !_embedded && _settings.AlwaysOnTop;

    /// <summary>Longest string SpeedMonitor.Format can plausibly produce for a unit.</summary>
    private static string WidestSpeedSample(SpeedUnit unit) => unit switch
    {
        SpeedUnit.MBps => "999.9 MB/s",
        SpeedUnit.Auto => "999.99 Gbps",
        _ => "9999 Mbps",
    };

    /// <summary>Longest string SpeedMonitor.FormatInteger can plausibly produce for Tiny mode.</summary>
    private static string WidestIntegerSpeedSample(SpeedUnit unit) => unit switch
    {
        SpeedUnit.MBps => "999 MB/s",
        SpeedUnit.Auto => "999 Kbps",
        _ => "9999 Mbps",
    };

    // ------------------------------------------------------------- Settings

    private void ApplySettings()
    {
        // Opacity only fades the card's background fill (applied in
        // ApplyTheme), not the window itself — text/arrows/numbers must stay
        // fully readable even when the background is slid down to 0%.
        ApplyTopmost();

        ViewMode mode = _settings.ViewMode;
        bool mini = mode == ViewMode.Mini;
        bool tiny = mode == ViewMode.Tiny;

        // In Mini mode, Network stays 2-row StackedPanel so the whole widget stays narrow.
        bool compact = !mini && _settings.CompactLayout;
        StackedPanel.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        CompactPanel.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;

        // Tiny mode hides the modular frame grid and shows the single-line bar inside the header.
        FrameCanvas.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        ParticleCanvas.Visibility = tiny ? Visibility.Collapsed : Visibility.Visible;
        TinyBarPanel.Visibility = tiny ? Visibility.Visible : Visibility.Collapsed;
        TitleBarGrid.Margin = tiny ? new Thickness(2, 0, 1, 0) : new Thickness(2, 0, 1, 4);

        // Size dropdown button label + subtle active highlight.
        SizeModeLabel.Text = $"{mode} ▾";
        bool nonDefault = mode != ViewMode.Normal;
        SizeModeBadge.Background = new Media.SolidColorBrush(
            nonDefault ? Media.Color.FromArgb(0x40, 0x40, 0xC4, 0xFF) : Media.Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
        SizeModeBadge.BorderBrush = new Media.SolidColorBrush(
            nonDefault ? Media.Color.FromArgb(0xCC, 0x40, 0xC4, 0xFF) : Media.Color.FromArgb(0x66, 0xE8, 0xEA, 0xF6));
        UpdateSizeMenuChecks();

        double baseSize = _settings.FontSize * _settings.ScaleFactor;
        double charW = baseSize * 0.56;
        AppTitleText.FontSize = baseSize + 2;
        AppTitleBloom.FontSize = baseSize + 2;
        DownText.FontSize = baseSize;
        UpText.FontSize = baseSize;
        CDownText.FontSize = baseSize;
        CUpText.FontSize = baseSize;
        // Ping header/number match the download/upload numbers exactly.
        PingText.FontSize = baseSize;
        CMiniPingText.FontSize = baseSize;
        PingHeader.FontSize = baseSize;
        NetworkHeader.FontSize = baseSize;

        // Arrows are filled Paths; scale them with the font.
        double arrowW = baseSize * 0.95;
        double arrowH = baseSize;
        DownArrow.Width = UpArrow.Width = CDownArrow.Width = CUpArrow.Width = arrowW;
        DownArrow.Height = UpArrow.Height = CDownArrow.Height = CUpArrow.Height = arrowH;
        // All secondary text matches the main speed numbers — one font size
        // for the whole widget, per user preference.
        InfoText.FontSize = baseSize;
        TopAppNameText.FontSize = baseSize;
        TopAppSpeedText.FontSize = baseSize;

        // Reserve enough width for the longest string this unit can produce
        // (both fonts are monospace) so the widget doesn't resize every time
        // a digit is added or dropped as the speed value changes.
        double numberWidth = WidestSpeedSample(_settings.Unit).Length * baseSize * 0.56 + 2;
        DownText.MinWidth = UpText.MinWidth = CDownText.MinWidth = CUpText.MinWidth = numberWidth;

        // Fixed cell widths for the per-app talker line: name reserves 12
        // monospace chars, speed reserves the widest value — so neither a
        // long app name nor a changing speed shifts the number or the frame.
        TopAppNameText.MinWidth = 12 * baseSize * 0.56 + 2;
        TopAppSpeedText.MinWidth = numberWidth;

        ApplyTheme();

        double pad = (mini || tiny ? 3 : 4) * _settings.ScaleFactor;
        RootBorder.Padding = new Thickness(pad + 1, pad, pad + 1, pad);
        RootBorder.CornerRadius = new CornerRadius((tiny ? 9 : 12) * _settings.ScaleFactor);

        Thickness framePad = mini ? new Thickness(4, 2, 4, 2) : new Thickness(6, 4, 6, 4);
        foreach (var frame in _frames.Values)
            frame.Padding = framePad;

        GraphCanvas.Width = 115 * _settings.ScaleFactor;
        GraphCanvas.Height = 20 * _settings.ScaleFactor;
        GraphCanvas.Visibility = (!mini && !tiny && _settings.ShowGraph) ? Visibility.Visible : Visibility.Collapsed;
        PingPanel.Visibility = (!tiny && _settings.ShowPing) ? Visibility.Visible : Visibility.Collapsed;
        PingHeader.Visibility = mini ? Visibility.Collapsed : Visibility.Visible;
        PingPanel.Margin = mini ? new Thickness(0, 1, 4, 0) : new Thickness(0, 3, 6, 10);
        CMiniPingText.Visibility = Visibility.Collapsed;
        InfoText.Visibility = (!mini && !tiny && _settings.ShowUsage) ? Visibility.Visible : Visibility.Collapsed;

        // AIO system monitor. Per-frame visibility is refreshed every tick in
        // UpdateSystemStats, this only handles sizing/theming/backend.
        _sysMonitor.Backend = _settings.GpuBackend;
        _sysMonitor.SelectedGpuLuid = _settings.GpuLuid;
        GpuNameText.Text = _sysMonitor.ActiveGpuShortName;
        foreach (var tb in new[]
                 {
                     CpuText, CpuTempText, CpuGhzText, CpuTopText, CpuTopValText,
                     RamPercentText, RamText, RamTopText, RamTopValText,
                     GpuNameText, GpuText, GpuTempText, GpuVramText, GpuTopText, GpuTopValText,
                     DiskReadLabel, DiskWriteLabel, DiskReadText, DiskWriteText,
                     DiskMiniReadLabel, DiskMiniReadText, DiskMiniWriteLabel, DiskMiniWriteText, DiskSpaceText,
                     CpuHeader, RamHeader, GpuHeader, DiskHeader,
                     WeatherHeader, WeatherTempText, WeatherMiniTempText, WeatherRangeText, WeatherCityText
                 })
            tb.FontSize = baseSize;

        // Tiny bar font sizing + per-module box visibility
        double tinySize = Math.Max(11, baseSize * 0.86);
        double tinyCharW = tinySize * 0.56;
        TinyDownArrow.Width = TinyUpArrow.Width = tinySize * 0.82;
        TinyDownArrow.Height = TinyUpArrow.Height = tinySize * 0.88;
        foreach (var tb in new[]
                 {
                     TinyDownText, TinyUpText, TinyPingText,
                     TinyCpuLabel, TinyCpuText, TinyRamLabel, TinyRamText,
                     TinyGpuLabel, TinyGpuText,
                     TinyDiskReadLabel, TinyDiskReadText, TinyDiskWriteLabel, TinyDiskWriteText,
                     TinyWeatherText
                 })
            tb.FontSize = tinySize;

        TinyCpuBox.Visibility = (_settings.ShowSystemStats && _settings.ShowCpu) ? Visibility.Visible : Visibility.Collapsed;
        TinyRamBox.Visibility = (_settings.ShowSystemStats && _settings.ShowRam) ? Visibility.Visible : Visibility.Collapsed;
        TinyGpuBox.Visibility = (_settings.ShowSystemStats && _settings.ShowGpu) ? Visibility.Visible : Visibility.Collapsed;
        TinyDiskBox.Visibility = (_settings.ShowSystemStats && _settings.ShowDisk) ? Visibility.Visible : Visibility.Collapsed;
        TinyWeatherBox.Visibility = _settings.ShowWeather ? Visibility.Visible : Visibility.Collapsed;

        // Mini mode: narrow cards — CPU shows GHz on right; Disk collapses to 1-line R/W;
        // Weather shows temp left + horizontal °F/°C right; GPU temp & Weather H/L hidden.
        var fullVis = mini ? Visibility.Collapsed : Visibility.Visible;
        var miniVis = mini ? Visibility.Visible : Visibility.Collapsed;
        CpuSpacerRow.MinHeight = mini ? 0 : 14;
        CpuGhzText.Visibility = Visibility.Visible;
        CpuTopRow.Visibility = fullVis;
        RamTopRow.Visibility = fullVis;
        GpuNameText.Visibility = fullVis;
        GpuTopRow.Visibility = fullVis;
        if (mini)
        {
            CpuTempText.Visibility = Visibility.Collapsed;
            GpuTempText.Visibility = Visibility.Collapsed;
        }
        DiskRatesGrid.Visibility = fullVis;
        DiskDivider.Visibility = fullVis;
        DiskSpaceText.Visibility = fullVis;
        DiskMiniPanel.Visibility = miniVis;
        WeatherTempText.Visibility = fullVis;
        WeatherRangeText.Visibility = fullVis;
        WeatherCityText.Visibility = fullVis;
        WeatherMiniTempText.Visibility = miniVis;
        WeatherUnitStack.Orientation = mini ? System.Windows.Controls.Orientation.Horizontal : System.Windows.Controls.Orientation.Vertical;
        WeatherFahrenheitRadio.Margin = mini ? new Thickness(0, 0, 5, 0) : new Thickness(0, 0, 0, 3);
        NetworkGrip.Visibility = CpuGrip.Visibility = RamGrip.Visibility =
            GpuGrip.Visibility = DiskGrip.Visibility = WeatherGrip.Visibility = fullVis;

        // Small muted "Top:" sub-labels for CPU/RAM/GPU top-using process
        double topLabelSize = Math.Max(10, baseSize * 0.85);
        CpuTopLabel.FontSize = RamTopLabel.FontSize = GpuTopLabel.FontSize = topLabelSize;

        // The in-frame unit picker rides a bit smaller than the reading.
        WeatherFahrenheitRadio.FontSize = Math.Max(9, baseSize * 0.8);
        WeatherCelsiusRadio.FontSize = WeatherFahrenheitRadio.FontSize;

        // Weather polls only while its frame is shown.
        _weather.Fahrenheit = _settings.WeatherFahrenheit;
        _weather.Enabled = _settings.ShowWeather;
        WeatherPanel.Visibility = _settings.ShowWeather ? Visibility.Visible : Visibility.Collapsed;
        SyncWeatherUnitRadios();

        // Fixed MinWidths across ALL dynamic fields in ALL modes so digits changing NEVER shifts layout.
        PingText.MinWidth = 6 * charW + 2;
        CpuText.MinWidth = RamPercentText.MinWidth = GpuText.MinWidth = 4 * charW + 1;
        CpuTempText.MinWidth = GpuTempText.MinWidth = 4 * charW + 2;
        CpuGhzText.MinWidth = 8 * charW + 2;
        RamText.MinWidth = GpuVramText.MinWidth = 12 * charW + 2;
        WeatherTempText.MinWidth = WeatherMiniTempText.MinWidth = 4 * charW + 2;
        CpuTopText.MinWidth = RamTopText.MinWidth = GpuTopText.MinWidth = 10 * charW + 2;
        CpuTopValText.MinWidth = GpuTopValText.MinWidth = 4 * charW + 1;
        RamTopValText.MinWidth = 8 * charW + 2;

        DiskReadText.MinWidth = DiskWriteText.MinWidth = 9.5 * charW + 2;       // "999.9 MB/s"
        DiskMiniReadText.MinWidth = DiskMiniWriteText.MinWidth = 8 * charW + 2; // "999 MB/s"

        // Tiny mode locked MinWidths (zero shifting when digits change)
        double tinySpeedW = WidestIntegerSpeedSample(_settings.Unit).Length * tinyCharW + 1;
        TinyDownText.MinWidth = TinyUpText.MinWidth = tinySpeedW;
        TinyPingText.MinWidth = 5.6 * tinyCharW;
        TinyCpuText.MinWidth = TinyRamText.MinWidth = TinyGpuText.MinWidth = 3.8 * tinyCharW;
        TinyDiskReadText.MinWidth = TinyDiskWriteText.MinWidth = 8.4 * tinyCharW; // "99.9 MB/s"
        TinyWeatherText.MinWidth = 4.2 * tinyCharW;

        double graphW = 56 * _settings.ScaleFactor;
        double graphH = 14 * _settings.ScaleFactor;
        CpuGraph.Width = RamGraph.Width = GpuGraph.Width = graphW;
        CpuGraph.Height = RamGraph.Height = GpuGraph.Height = graphH;
        CpuGraph.Visibility = (!mini && !tiny && _settings.ShowSystemStats && _settings.ShowCpuGraph) ? Visibility.Visible : Visibility.Collapsed;
        RamGraph.Visibility = (!mini && !tiny && _settings.ShowSystemStats && _settings.ShowRamGraph) ? Visibility.Visible : Visibility.Collapsed;
        GpuGraph.Visibility = (!mini && !tiny && _settings.ShowSystemStats && _settings.ShowGpuGraph) ? Visibility.Visible : Visibility.Collapsed;

        if (_monitor.AdapterFilterId != _settings.AdapterId)
        {
            _monitor.AdapterFilterId = _settings.AdapterId;
            _monitor.Reset();
        }

        // Experimental subsystems.
        _outage.Enabled = _settings.OutageLogging;
        _geiger.Volume = _settings.GeigerVolume;
        bool geigerWasEnabled = _geiger.Enabled;
        _geiger.Enabled = _settings.GeigerMode;
        if (_settings.GeigerMode && !geigerWasEnabled)
            _geiger.ClickOnce(); // audible feedback that the mode is on
        ApplyTitlePulse();
        if (_settings.PerAppStats)
            _perApp.Start();
        else
            _perApp.Stop();
        TopAppPanel.Visibility = (!mini && !tiny && _settings.PerAppStats) ? Visibility.Visible : Visibility.Collapsed;
        if (_settings.TrafficParticles)
        {
            _particleTimer.Start();
        }
        else
        {
            _particleTimer.Stop();
            ClearParticles();
        }
        ApplyEmbedded();

        ApplyClickThrough();
        ApplyHotkey();
        UpdateMenuChecks();

        RestartTimer();
        // Font/scale changes resize the frames, so re-fit the canvas (and with
        // it the window) before re-applying the window position.
        RequestRelayout();
        // Re-apply position after size may have changed.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyPosition));
    }

    /// <summary>
    /// Paints the Nocturne look, faded by the transparency slider. Only the
    /// fills follow the slider — the frames' hairline borders and all text
    /// stay fully opaque, so the layout is still readable with the card wound
    /// all the way down to invisible.
    /// </summary>
    private void ApplyTheme()
    {
        double opacity = Math.Clamp(_settings.Opacity, 0.0, 1.0);
        byte alpha = (byte)Math.Round(255 * opacity);

        RootBorder.Background = new Media.SolidColorBrush(
            Media.Color.FromArgb(alpha, 0x16, 0x18, 0x26)); // --color-bg
        RootBorder.BorderBrush = NocturneHairline;
        InfoText.Foreground = new Media.SolidColorBrush(Media.Color.FromRgb(0xE2, 0xE8, 0xF0));

        ApplyFrameSkin(alpha);
    }

    private Media.Animation.Storyboard? _titlePulseStoryboard;

    private void ApplyTitlePulse()
    {
        if (_settings.TitlePulse)
        {
            if (_titlePulseStoryboard == null)
            {
                var ease = new Media.Animation.SineEase { EasingMode = Media.Animation.EasingMode.EaseInOut };
                var dur = TimeSpan.FromSeconds(2.2);

                // Fades down to 0.02 (nearly dark) and up to 1.0 (full brightness).
                var textAnim = new Media.Animation.DoubleAnimation(0.02, 1.0, dur) { EasingFunction = ease };
                Media.Animation.Storyboard.SetTarget(textAnim, AppTitleText);
                Media.Animation.Storyboard.SetTargetProperty(textAnim, new PropertyPath(OpacityProperty));

                // Intense white-hot core halo + rainbow neon bloom at peak brightness.
                var glowAnim = new Media.Animation.DoubleAnimation(0.0, 1.0, dur) { EasingFunction = ease };
                Media.Animation.Storyboard.SetTarget(glowAnim, TitleGlow);
                Media.Animation.Storyboard.SetTargetProperty(glowAnim, new PropertyPath(Media.Effects.DropShadowEffect.OpacityProperty));

                var bloomAnim = new Media.Animation.DoubleAnimation(0.0, 0.95, dur) { EasingFunction = ease };
                Media.Animation.Storyboard.SetTarget(bloomAnim, AppTitleBloom);
                Media.Animation.Storyboard.SetTargetProperty(bloomAnim, new PropertyPath(OpacityProperty));

                var sb = new Media.Animation.Storyboard
                {
                    RepeatBehavior = Media.Animation.RepeatBehavior.Forever,
                    AutoReverse = true
                };
                Media.Animation.Timeline.SetDesiredFrameRate(sb, 18);
                sb.Children.Add(textAnim);
                sb.Children.Add(glowAnim);
                sb.Children.Add(bloomAnim);
                _titlePulseStoryboard = sb;
            }
            _titlePulseStoryboard.Begin(this, true);
        }
        else
        {
            _titlePulseStoryboard?.Stop(this);
            AppTitleText.Opacity = 1.0;
            TitleGlow.Opacity = 0.0;
            AppTitleBloom.Opacity = 0.0;
        }
    }

    private string _latestReleaseUrl = UpdateChecker.ReleasesPageUrl;

    private async void CheckForUpdatesBackground()
    {
        try
        {
            await Task.Delay(3000);
            var info = await UpdateChecker.CheckAsync();
            if (info.UpdateAvailable)
            {
                _latestReleaseUrl = info.ReleaseUrl;
                Dispatcher.Invoke(() =>
                {
                    UpdateBadgeButton.ToolTip = $"Update available ({info.LatestVersion}) — click to download";
                    UpdateBadgeButton.Visibility = Visibility.Visible;
                });
            }
        }
        catch { }
    }

    private void OnUpdateBadgeClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _latestReleaseUrl,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private ContextMenu? _sizeMenu;

    private void EnsureSizeMenu()
    {
        if (_sizeMenu != null) return;
        var menu = new ContextMenu();
        foreach (ViewMode m in Enum.GetValues<ViewMode>())
        {
            var item = new MenuItem { Header = m.ToString(), IsCheckable = true, Tag = m };
            item.Click += (_, _) => SetViewMode(m);
            menu.Items.Add(item);
        }
        _sizeMenu = menu;
        UpdateSizeMenuChecks();
    }

    private void UpdateSizeMenuChecks()
    {
        if (_sizeMenu == null) return;
        foreach (var obj in _sizeMenu.Items)
        {
            if (obj is MenuItem mi && mi.Tag is ViewMode m)
                mi.IsChecked = m == _settings.ViewMode;
        }
    }

    private void OnSizeModeClick(object sender, RoutedEventArgs e)
    {
        EnsureSizeMenu();
        if (_sizeMenu == null) return;
        UpdateSizeMenuChecks();
        _sizeMenu.PlacementTarget = SizeModeButton;
        _sizeMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        _sizeMenu.IsOpen = true;
    }

    private void SetViewMode(ViewMode mode)
    {
        if (_settings.ViewMode == mode) return;

        // Capture current screen anchor before resizing so free-floating windows
        // stay glued to whichever corner (e.g. bottom-left) the user placed them in.
        double oldLeft = Left;
        double oldTop = Top;
        double oldRight = Left + ActualWidth;
        double oldBottom = Top + ActualHeight;
        var wa = SystemParameters.WorkArea;
        bool anchorRight = (oldLeft + ActualWidth / 2.0) > (wa.Left + wa.Width / 2.0);
        bool anchorBottom = (oldTop + ActualHeight / 2.0) > (wa.Top + wa.Height / 2.0);

        _settings.ViewMode = mode;
        _settings.Save();
        ApplySettings();

        if (mode != ViewMode.Tiny)
            RelayoutFrames();

        // Re-anchor after WPF finishes measuring the new size.
        Dispatcher.BeginInvoke(DispatcherPriority.Render, new Action(() =>
        {
            UpdateLayout();
            if (_settings.DockCorner != DockCorner.None)
            {
                ApplyPosition();
            }
            else
            {
                Left = anchorRight ? oldRight - ActualWidth : oldLeft;
                Top = anchorBottom ? oldBottom - ActualHeight : oldTop;
                EnsureOnScreen();
                _settings.WindowLeft = Left;
                _settings.WindowTop = Top;
                _settings.Save();
            }
        }));
    }

    private void OnNetworkFrameMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Swallow click on frame so DragMove() doesn't eat the second click of a double-click.
        e.Handled = true;
        if (e.ClickCount == 2)
            OpenSpeedTest();
    }

    private void OnSystemFrameMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "taskmgr",
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    private void OnDiskFrameMouseDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (e.ClickCount == 2)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = "shell:MyComputerFolder",
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    private void OnWeatherFrameMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Ignore clicks on the °F / °C unit radio buttons.
        if (WeatherFahrenheitRadio.IsMouseOver || WeatherCelsiusRadio.IsMouseOver)
            return;

        e.Handled = true;
        if (e.ClickCount != 2)
            return;

        try
        {
            string query = string.IsNullOrWhiteSpace(_weather.City)
                ? "weather"
                : $"weather {_weather.City}";
            string url = $"https://www.google.com/search?q={Uri.EscapeDataString(query)}";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void OnMenuIconClick(object sender, RoutedEventArgs e)
    {
        if (_widgetMenu == null) return;
        _widgetMenu.PlacementTarget = MenuIconButton;
        _widgetMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        _widgetMenu.IsOpen = true;
    }

    private void OnTitleBarMouseDown(object sender, MouseButtonEventArgs e)
    {
        OnMouseLeftButtonDown(sender, e);
        e.Handled = true;
    }

    private void ApplyClickThrough()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        int exStyle = GetWindowLong(handle, GWL_EXSTYLE);
        if (_settings.ClickThrough)
            exStyle |= WS_EX_TRANSPARENT;
        else
            exStyle &= ~WS_EX_TRANSPARENT;
        SetWindowLong(handle, GWL_EXSTYLE, exStyle);
    }

    private void ApplyHotkey()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        if (_settings.HotkeyEnabled && !_hotkeyRegistered)
        {
            _hotkeyRegistered = RegisterHotKey(handle, HOTKEY_ID, MOD_CONTROL | MOD_ALT, VK_S);
        }
        else if (!_settings.HotkeyEnabled && _hotkeyRegistered)
        {
            UnregisterHotKey(handle, HOTKEY_ID);
            _hotkeyRegistered = false;
        }
    }

    // ------------------------------------------------------------- Position

    private void ApplyPosition()
    {
        if (_settings.DockCorner != DockCorner.None)
        {
            DockTo(_settings.DockCorner);
            return;
        }

        if (!double.IsNaN(_settings.WindowLeft) && !double.IsNaN(_settings.WindowTop))
        {
            Left = _settings.WindowLeft;
            Top = _settings.WindowTop;
            EnsureOnScreen();
        }
        else
        {
            DockTo(DockCorner.BottomRight); // sensible first-run default
        }
    }

    private void DockTo(DockCorner corner)
    {
        var wa = SystemParameters.WorkArea; // DIPs, excludes taskbar
        const double margin = 8;

        Left = corner is DockCorner.TopLeft or DockCorner.BottomLeft
            ? wa.Left + margin
            : wa.Right - ActualWidth - margin;
        Top = corner is DockCorner.TopLeft or DockCorner.TopRight
            ? wa.Top + margin
            : wa.Bottom - ActualHeight - margin;
    }

    private void EnsureOnScreen()
    {
        var wa = SystemParameters.WorkArea;
        if (Left + ActualWidth > wa.Right) Left = wa.Right - ActualWidth;
        if (Top + ActualHeight > wa.Bottom) Top = wa.Bottom - ActualHeight;
        if (Left < wa.Left) Left = wa.Left;
        if (Top < wa.Top) Top = wa.Top;
    }

    // ------------------------------------------------------------- Dragging

    private void OnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { }

            // Dragging cancels docking and stores the new position.
            _settings.DockCorner = DockCorner.None;
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
            _settings.Save();
            UpdateMenuChecks();
        }
    }

    // --------------------------------------------------------- Context menus

    private static (DockCorner Corner, string Label)[] DockOptions => DockCornerOptions.All;

    private ContextMenu? _widgetMenu;
    private MenuItem? _wpfDockMenu;
    private MenuItem? _wpfTopItem;
    private readonly Dictionary<DockCorner, WinForms.ToolStripMenuItem> _trayDockItems = new();
    private WinForms.ToolStripMenuItem? _topMenuItem;
    private WinForms.ToolStripMenuItem? _clickThroughMenuItem;
    private WinForms.ToolStripMenuItem? _startupMenuItem;

    private void BuildContextMenu()
    {
        var menu = new ContextMenu();

        var showHide = new MenuItem { Header = "Hide Widget" };
        showHide.Click += (_, _) =>
        {
            if (_userHidden) ShowWidget(); else HideWidget();
        };
        menu.Opened += (_, _) => showHide.Header = _userHidden ? "Show Widget" : "Hide Widget";

        var settingsItem = new MenuItem { Header = "Settings…" };
        settingsItem.Click += (_, _) => OpenSettings();

        var speedTestItem = new MenuItem { Header = "Speed Test…" };
        speedTestItem.Click += (_, _) => OpenSpeedTest();

        var historyItem = new MenuItem { Header = "History (24 h)…" };
        historyItem.Click += (_, _) => OpenHistory();

        _wpfDockMenu = new MenuItem { Header = "Dock to Corner" };
        foreach (var (corner, label) in DockOptions)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, Tag = corner };
            item.Click += (_, _) => SetDock(corner);
            _wpfDockMenu.Items.Add(item);
        }

        _wpfTopItem = new MenuItem { Header = "Always on Top", IsCheckable = true };
        _wpfTopItem.IsChecked = _settings.AlwaysOnTop;
        _wpfTopItem.Click += (_, _) => ToggleAlwaysOnTop(_wpfTopItem.IsChecked);

        var startupItem = new MenuItem { Header = "Start with Windows", IsCheckable = true };
        startupItem.IsChecked = StartupManager.IsEnabled();
        startupItem.Click += (_, _) => ToggleStartup(startupItem.IsChecked);
        menu.Opened += (_, _) =>
        {
            startupItem.IsChecked = StartupManager.IsEnabled();
            UpdateMenuChecks();
        };

        var resetLayoutItem = new MenuItem { Header = "Reset Frame Layout" };
        resetLayoutItem.Click += (_, _) => ResetFrameLayout();

        var exitItem = new MenuItem { Header = "Exit" };
        exitItem.Click += (_, _) => ExitApp();

        menu.Items.Add(showHide);
        menu.Items.Add(settingsItem);
        menu.Items.Add(speedTestItem);
        menu.Items.Add(historyItem);
        menu.Items.Add(_wpfDockMenu);
        menu.Items.Add(_wpfTopItem);
        menu.Items.Add(startupItem);
        menu.Items.Add(resetLayoutItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);

        // Store menu for the top-right 3-line menu button instead of right-click.
        _widgetMenu = menu;
        RootBorder.ContextMenu = null;
    }

    // ------------------------------------------------------------- Tray icon

    private void SetupTray()
    {
        _trayIconImage = TrayIconRenderer.CreateArrowsIcon();
        _trayIconIsStatic = true;
        _trayIcon = new WinForms.NotifyIcon
        {
            Icon = _trayIconImage,
            Visible = true,
            Text = "Pulse"
        };

        var menu = new WinForms.ContextMenuStrip();

        var showHide = new WinForms.ToolStripMenuItem("Show/Hide Widget");
        showHide.Click += (_, _) => { if (_userHidden) ShowWidget(); else HideWidget(); };

        var settingsItem = new WinForms.ToolStripMenuItem("Settings…");
        settingsItem.Click += (_, _) => OpenSettings();

        var speedTestItem = new WinForms.ToolStripMenuItem("Speed Test…");
        speedTestItem.Click += (_, _) => OpenSpeedTest();

        var historyItem = new WinForms.ToolStripMenuItem("History (24 h)…");
        historyItem.Click += (_, _) => OpenHistory();

        var dockMenu = new WinForms.ToolStripMenuItem("Dock to Corner");
        foreach (var (corner, label) in DockOptions)
        {
            var item = new WinForms.ToolStripMenuItem(label) { Checked = corner == _settings.DockCorner };
            item.Click += (_, _) => SetDock(corner);
            dockMenu.DropDownItems.Add(item);
            _trayDockItems[corner] = item;
        }

        _topMenuItem = new WinForms.ToolStripMenuItem("Always on Top")
        {
            CheckOnClick = true,
            Checked = _settings.AlwaysOnTop
        };
        _topMenuItem.Click += (_, _) => ToggleAlwaysOnTop(_topMenuItem!.Checked);

        _clickThroughMenuItem = new WinForms.ToolStripMenuItem("Click-Through (ignore mouse)")
        {
            CheckOnClick = true,
            Checked = _settings.ClickThrough
        };
        _clickThroughMenuItem.Click += (_, _) =>
        {
            _settings.ClickThrough = _clickThroughMenuItem!.Checked;
            _settings.Save();
            ApplyClickThrough();
        };

        _startupMenuItem = new WinForms.ToolStripMenuItem("Start with Windows")
        {
            CheckOnClick = true,
            Checked = StartupManager.IsEnabled()
        };
        _startupMenuItem.Click += (_, _) => ToggleStartup(_startupMenuItem!.Checked);

        var resetLayoutItem = new WinForms.ToolStripMenuItem("Reset Frame Layout");
        resetLayoutItem.Click += (_, _) => ResetFrameLayout();

        var exitItem = new WinForms.ToolStripMenuItem("Exit");
        exitItem.Click += (_, _) => ExitApp();

        menu.Items.Add(showHide);
        menu.Items.Add(settingsItem);
        menu.Items.Add(speedTestItem);
        menu.Items.Add(historyItem);
        menu.Items.Add(dockMenu);
        menu.Items.Add(_topMenuItem);
        menu.Items.Add(_clickThroughMenuItem);
        menu.Items.Add(_startupMenuItem);
        menu.Items.Add(resetLayoutItem);
        menu.Items.Add(new WinForms.ToolStripSeparator());
        menu.Items.Add(exitItem);

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => { if (_userHidden) ShowWidget(); else HideWidget(); };
    }

    private void UpdateTray(string down, string up)
    {
        if (_trayIcon == null)
            return;

        string tip = $"↓ {down}  ↑ {up}";
        if (_settings.ShowUsage)
            tip += $" | {UsageTracker.FormatBytes(_usage.TodayBytes)} today";
        _trayIcon.Text = Truncate(tip, 63);

        if (_settings.TrayNumbers)
        {
            SetTrayIcon(TrayIconRenderer.CreateSpeedIcon(
                _monitor.DownloadBytesPerSec, _monitor.UploadBytesPerSec,
                _settings.Unit, _monitor.HasNetwork), isStatic: false);
        }
        else if (!_trayIconIsStatic)
        {
            SetTrayIcon(TrayIconRenderer.CreateArrowsIcon(), isStatic: true);
        }
    }

    private void SetTrayIcon(Drawing.Icon icon, bool isStatic)
    {
        var old = _trayIconImage;
        _trayIconImage = icon;
        _trayIconIsStatic = isStatic;
        if (_trayIcon != null)
            _trayIcon.Icon = icon;
        old?.Dispose();
    }

    private void UpdateMenuChecks()
    {
        foreach (var (corner, item) in _trayDockItems)
            item.Checked = corner == _settings.DockCorner;
        if (_wpfDockMenu != null)
        {
            foreach (var obj in _wpfDockMenu.Items)
            {
                if (obj is MenuItem mi && mi.Tag is DockCorner c)
                    mi.IsChecked = c == _settings.DockCorner;
            }
        }
        if (_topMenuItem != null) _topMenuItem.Checked = _settings.AlwaysOnTop;
        if (_wpfTopItem != null) _wpfTopItem.IsChecked = _settings.AlwaysOnTop;
        if (_clickThroughMenuItem != null) _clickThroughMenuItem.Checked = _settings.ClickThrough;
    }

    // ------------------------------------------------------------- Actions

    private void ShowWidget()
    {
        _userHidden = false;
        _hiddenByFullscreen = false;
        Show();
        Visibility = Visibility.Visible;
        ApplyTopmost();
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ApplyPosition));
    }

    private void HideWidget()
    {
        _userHidden = true;
        Hide();
    }

    private void UpdateFullscreenHide()
    {
        if (_userHidden || _embedded)
            return;

        if (!_settings.HideWhenFullscreen)
        {
            if (_hiddenByFullscreen)
            {
                _hiddenByFullscreen = false;
                Visibility = Visibility.Visible;
            }
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;

        if (_hiddenByFullscreen)
        {
            // Come back as soon as our spot is no longer covered — e.g. after
            // Win+D shows the desktop while a game still owns the foreground.
            if (!FullscreenDetector.IsSpotStillCovered(handle))
            {
                _hiddenByFullscreen = false;
                Visibility = Visibility.Visible;
            }
            return;
        }

        if (FullscreenDetector.IsForegroundFullscreen(handle))
        {
            _hiddenByFullscreen = true;
            Visibility = Visibility.Hidden;
        }
    }

    private void SetDock(DockCorner corner)
    {
        _settings.DockCorner = corner;
        _settings.Save();
        UpdateMenuChecks();
        if (corner != DockCorner.None)
            ApplyPosition();
    }

    private void ToggleAlwaysOnTop(bool enabled)
    {
        _settings.AlwaysOnTop = enabled;
        _settings.Save();
        ApplyTopmost();
        UpdateMenuChecks();
    }

    private void ToggleStartup(bool enabled)
    {
        StartupManager.SetEnabled(enabled);
        if (_startupMenuItem != null)
            _startupMenuItem.Checked = StartupManager.IsEnabled();
    }

    private SettingsWindow? _settingsWindow;

    private void OpenSettings()
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(_settings, _usage);
        _settingsWindow.SettingsChanged += () =>
        {
            _settings.Save();
            ApplySettings();
        };
        _settingsWindow.SpeedTestRequested += OpenSpeedTest;
        _settingsWindow.HistoryRequested += OpenHistory;
        _settingsWindow.ElevateRequested += RestartElevated;
        _settingsWindow.Closed += (_, _) =>
        {
            _settings.Save();
            _settingsWindow = null;
        };
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }

    private SpeedTestWindow? _speedTestWindow;

    private void OpenSpeedTest()
    {
        if (_speedTestWindow != null)
        {
            _speedTestWindow.Activate();
            return;
        }
        _speedTestWindow = new SpeedTestWindow();
        _speedTestWindow.Closed += (_, _) => _speedTestWindow = null;
        _speedTestWindow.Show();
        _speedTestWindow.Activate();
    }

    private HistoryWindow? _historyWindow;

    private void OpenHistory()
    {
        if (_historyWindow != null)
        {
            _historyWindow.Activate();
            return;
        }
        _historyWindow = new HistoryWindow(_history, _usage, _outage);
        _historyWindow.Closed += (_, _) => _historyWindow = null;
        _historyWindow.Show();
        _historyWindow.Activate();
    }

    /// <summary>
    /// Relaunches the app elevated (one UAC prompt) so ETW per-app stats can
    /// run, then exits this instance. No-ops if the user declines the prompt.
    /// </summary>
    private void RestartElevated()
    {
        if (AppTrafficMonitor.IsElevated)
            return;

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Environment.ProcessPath!,
                UseShellExecute = true,
                Verb = "runas"
            });
        }
        catch
        {
            return; // UAC declined or launch failed — keep running as-is
        }
        ExitApp();
    }

    private void ExitApp()
    {
        _timer.Stop();
        _particleTimer.Stop();
        _settings.Save();
        _usage.Save();
        _history.Save();
        _outage.Dispose();
        _perApp.Dispose();
        _sysMonitor.Dispose();
        _weather.Dispose();
        _geiger.Dispose();
        _embedded = false;

        if (_hotkeyRegistered)
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
                UnregisterHotKey(handle, HOTKEY_ID);
            _hotkeyRegistered = false;
        }

        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        _trayIconImage?.Dispose();
        System.Windows.Application.Current.Shutdown();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        // The window's own close (e.g. Alt+F4) hides to tray instead of exiting.
        // Real exit goes through ExitApp which calls Application.Shutdown.
        if (System.Windows.Application.Current.ShutdownMode == ShutdownMode.OnExplicitShutdown
            && _trayIcon != null && _trayIcon.Visible)
        {
            e.Cancel = true;
            HideWidget();
        }
    }
}
