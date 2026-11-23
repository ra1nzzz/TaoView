using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Ultra-low-overhead pure Win32/COM system metrics collector:
/// CPU (GetSystemTimes + registry MHz), GPU (display adapter name + optional D3DKMT counter),
/// Process/Thread counts (psapi GetPerformanceInfo), RAM (GlobalMemoryStatusEx), Disks (cached 15s),
/// Volume (Core Audio COM), IME (GetKeyboardLayout + ImmGetDefaultIMEWnd), Network (cached 5s),
/// and safe EmptyWorkingSet memory boost.
/// </summary>
public sealed class SystemMetricsCollector : ISystemMetricsCollector
{
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuSample;

    private readonly double _cpuClockGhz;
    private readonly string _gpuName;

    private DateTime _lastDiskPoll = DateTime.MinValue;
    private IReadOnlyList<DiskMetric> _cachedDisks = Array.Empty<DiskMetric>();

    private DateTime _lastNetPoll = DateTime.MinValue;
    private NetworkStatus _cachedNetwork = new();

    private DateTime _lastGpuPoll = DateTime.MinValue;
    private double _cachedGpuPercent;
    private List<PerformanceCounter>? _gpuCounters;
    private bool _gpuCountersInitialized;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal;
        public nuint CommitLimit;
        public nuint CommitPeak;
        public nuint PhysicalTotal;
        public nuint PhysicalAvailable;
        public nuint SystemCache;
        public nuint KernelTotal;
        public nuint KernelPaged;
        public nuint KernelNonpaged;
        public nuint PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool GetPerformanceInfo(ref PERFORMANCE_INFORMATION pPerformanceInformation, uint cb);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(nint hProcess);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint idThread);

    [DllImport("imm32.dll")]
    private static extern nint ImmGetDefaultIMEWnd(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SendMessageTimeoutW(nint hWnd, int msg, nint wParam, nint lParam, uint flags, uint timeout, out nint result);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    private const byte VK_LWIN = 0x5B;
    private const byte VK_SPACE = 0x20;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    // Core Audio COM interfaces
    [ComImport]
    [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumerator { }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out nint ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, nint pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(nint pNotify);
        int UnregisterControlChangeNotify(nint pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    private static readonly Guid IID_IAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    public SystemMetricsCollector()
    {
        _cpuClockGhz = ReadCpuClockGhz();
        _gpuName = ReadPrimaryGpuName();
    }

    public SystemMetrics Collect(string activeTitle, string activeProcess, nint activeHwnd)
    {
        double cpu = SampleCpuPercent();
        var (usedGb, totalGb, memPct) = SampleMemory();
        var (procs, threads) = SampleProcessThreadCounts();
        double gpu = SampleGpuPercentCached();
        var disks = SampleDisksCached();
        var net = SampleNetworkCached();
        var (volPct, muted) = SampleVolume();
        var ime = SampleIme(activeHwnd);

        return new SystemMetrics
        {
            CpuPercent = Math.Round(cpu, 1),
            CpuClockGhz = _cpuClockGhz,
            GpuPercent = Math.Round(gpu, 1),
            GpuName = _gpuName,
            ProcessCount = procs,
            ThreadCount = threads,
            MemoryUsedGb = Math.Round(usedGb, 1),
            MemoryTotalGb = Math.Round(totalGb, 1),
            MemoryPercent = Math.Round(memPct, 1),
            Disks = disks,
            VolumePercent = volPct,
            IsMuted = muted,
            Ime = ime,
            Network = net,
            ActiveWindowTitle = activeTitle,
            ActiveProcessName = activeProcess,
            Timestamp = DateTime.Now
        };
    }

    public void InvalidateDiskCache()
    {
        _lastDiskPoll = DateTime.MinValue;
    }

    public int TrimProcessWorkingSets()
    {
        var result = MemoryCleaner.CleanNow();
        return (int)Math.Round(result.FreedMb);
    }

    public void SetVolume(int percent)
    {
        float scalar = Math.Clamp(percent, 0, 100) / 100f;
        WithAudioVolume(vol =>
        {
            Guid ctx = Guid.Empty;
            vol.SetMasterVolumeLevelScalar(scalar, ref ctx);
            if (scalar > 0.001f) vol.SetMute(false, ref ctx);
        });
    }

    public void ToggleMute()
    {
        WithAudioVolume(vol =>
        {
            vol.GetMute(out bool muted);
            Guid ctx = Guid.Empty;
            vol.SetMute(!muted, ref ctx);
        });
    }

    public void ToggleIme()
    {
        keybd_event(VK_LWIN, 0, 0, 0);
        keybd_event(VK_SPACE, 0, 0, 0);
        keybd_event(VK_SPACE, 0, KEYEVENTF_KEYUP, 0);
        keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, 0);
    }

    private double SampleCpuPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt)) return 0;
        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasCpuSample)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasCpuSample = true;
            return 0;
        }

        ulong idleDiff = idle - _prevIdle;
        ulong totalDiff = (kernel - _prevKernel) + (user - _prevUser);
        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        if (totalDiff == 0) return 0;
        double busy = (double)(totalDiff - idleDiff) / totalDiff * 100.0;
        return Math.Clamp(busy, 0, 100);
    }

    private static (double UsedGb, double TotalGb, double Percent) SampleMemory()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref ms) || ms.ullTotalPhys == 0) return (0, 0, 0);

        const double gb = 1024.0 * 1024.0 * 1024.0;
        double total = ms.ullTotalPhys / gb;
        double used = (ms.ullTotalPhys - ms.ullAvailPhys) / gb;
        return (used, total, ms.dwMemoryLoad);
    }

    private static (int Procs, int Threads) SampleProcessThreadCounts()
    {
        var pi = new PERFORMANCE_INFORMATION { cb = (uint)Marshal.SizeOf<PERFORMANCE_INFORMATION>() };
        return GetPerformanceInfo(ref pi, pi.cb) ? ((int)pi.ProcessCount, (int)pi.ThreadCount) : (0, 0);
    }

    private double SampleGpuPercentCached()
    {
        if ((DateTime.UtcNow - _lastGpuPoll).TotalSeconds < 4) return _cachedGpuPercent;
        _lastGpuPoll = DateTime.UtcNow;

        try
        {
            if (!_gpuCountersInitialized)
            {
                _gpuCountersInitialized = true;
                if (PerformanceCounterCategory.Exists("GPU Engine"))
                {
                    var cat = new PerformanceCounterCategory("GPU Engine");
                    var names = cat.GetInstanceNames()
                        .Where(n => n.EndsWith("engtype_3D", StringComparison.OrdinalIgnoreCase))
                        .Take(16)
                        .ToList();
                    _gpuCounters = new List<PerformanceCounter>(names.Count);
                    foreach (var n in names)
                    {
                        var c = new PerformanceCounter("GPU Engine", "Utilization Percentage", n, true);
                        _ = c.NextValue();
                        _gpuCounters.Add(c);
                    }
                }
            }

            if (_gpuCounters is { Count: > 0 })
            {
                double sum = 0;
                for (int i = _gpuCounters.Count - 1; i >= 0; i--)
                {
                    try { sum += _gpuCounters[i].NextValue(); }
                    catch
                    {
                        _gpuCounters[i].Dispose();
                        _gpuCounters.RemoveAt(i);
                    }
                }
                _cachedGpuPercent = Math.Clamp(sum, 0, 100);
            }
        }
        catch
        {
            _cachedGpuPercent = 0;
        }

        return _cachedGpuPercent;
    }

    private static double ReadCpuClockGhz()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 0)
                return Math.Round(mhz / 1000.0, 2);
        }
        catch { }
        return 3.2;
    }

    private static string ReadPrimaryGpuName()
    {
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            if (root is not null)
            {
                foreach (string sub in root.GetSubKeyNames())
                {
                    if (!sub.StartsWith("00")) continue;
                    using var k = root.OpenSubKey(sub);
                    string? desc = k?.GetValue("DriverDesc") as string;
                    if (!string.IsNullOrWhiteSpace(desc) &&
                        !desc.Contains("Virtual", StringComparison.OrdinalIgnoreCase) &&
                        !desc.Contains("Basic", StringComparison.OrdinalIgnoreCase))
                    {
                        return desc.Replace("AMD Radeon ", "RX ").Replace("NVIDIA GeForce ", "");
                    }
                }
            }
        }
        catch { }
        return "GPU";
    }

    private IReadOnlyList<DiskMetric> SampleDisksCached()
    {
        if ((DateTime.UtcNow - _lastDiskPoll).TotalSeconds < 15 && _cachedDisks.Count > 0)
            return _cachedDisks;

        var list = new List<DiskMetric>();
        try
        {
            const double gb = 1024.0 * 1024.0 * 1024.0;
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                double total = d.TotalSize / gb;
                double used = (d.TotalSize - d.TotalFreeSpace) / gb;
                double pct = total > 0 ? used / total * 100.0 : 0;
                list.Add(new DiskMetric
                {
                    Drive = d.Name.TrimEnd('\\'),
                    UsedGb = Math.Round(used, 1),
                    TotalGb = Math.Round(total, 1),
                    Percent = Math.Round(pct, 1)
                });
            }
        }
        catch { }

        _cachedDisks = list;
        _lastDiskPoll = DateTime.UtcNow;
        return _cachedDisks;
    }

    private NetworkStatus SampleNetworkCached()
    {
        if ((DateTime.UtcNow - _lastNetPoll).TotalSeconds < 5) return _cachedNetwork;

        try
        {
            var active = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                .OrderByDescending(n => n.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 2 :
                                        n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 1 : 0)
                .FirstOrDefault();

            _cachedNetwork = active is null
                ? new NetworkStatus { IsConnected = false, ConnectionType = "None", Name = "未连接" }
                : new NetworkStatus
                {
                    IsConnected = true,
                    ConnectionType = active.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "WiFi" : "Ethernet",
                    Name = active.Name
                };
        }
        catch { }

        _lastNetPoll = DateTime.UtcNow;
        return _cachedNetwork;
    }

    private static (int Percent, bool Muted) SampleVolume()
    {
        int pct = 50;
        bool muted = false;
        WithAudioVolume(vol =>
        {
            if (vol.GetMasterVolumeLevelScalar(out float level) == 0)
                pct = (int)Math.Round(level * 100f);
            vol.GetMute(out muted);
        });
        return (Math.Clamp(pct, 0, 100), muted);
    }

    private static void WithAudioVolume(Action<IAudioEndpointVolume> action)
    {
        object? enumObj = null;
        IMMDevice? device = null;
        object? volObj = null;
        try
        {
            enumObj = new MMDeviceEnumerator();
            var enumerator = (IMMDeviceEnumerator)enumObj;
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out device) != 0 || device is null) return;

            Guid iid = IID_IAudioEndpointVolume;
            if (device.Activate(ref iid, 23, 0, out volObj) != 0 || volObj is null) return;

            action((IAudioEndpointVolume)volObj);
        }
        catch { }
        finally
        {
            if (volObj is not null) Marshal.ReleaseComObject(volObj);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumObj is not null) Marshal.ReleaseComObject(enumObj);
        }
    }

    private static ImeStatus SampleIme(nint hwnd)
    {
        try
        {
            uint tid = hwnd != 0 ? GetWindowThreadProcessId(hwnd, out _) : 0;
            nint hkl = GetKeyboardLayout(tid);
            int langId = (int)(hkl.ToInt64() & 0xFFFF);
            var culture = CultureInfo.GetCultureInfo(langId);
            bool isZhLang = culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase);

            bool chineseNativeMode = isZhLang;
            if (isZhLang && hwnd != 0)
            {
                nint imeWnd = ImmGetDefaultIMEWnd(hwnd);
                if (imeWnd != 0)
                {
                    if (SendMessageTimeoutW(imeWnd, Win32Constants.WM_IME_CONTROL, Win32Constants.IMC_GETCONVERSIONMODE, 0, 0x0002, 60, out nint conv) != 0)
                    {
                        chineseNativeMode = (conv.ToInt64() & 0x0001) != 0;
                    }
                }
            }

            return new ImeStatus
            {
                LangCode = culture.Name,
                ShortLabel = chineseNativeMode ? "中" : "EN",
                FullName = culture.DisplayName,
                IsChinese = chineseNativeMode
            };
        }
        catch
        {
            return new ImeStatus();
        }
    }
}
