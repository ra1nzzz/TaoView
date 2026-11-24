using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using Microsoft.Win32;
using TaoView.Models;

namespace TaoView.Native;

/// <summary>
/// Pure Win32/COM hardware &amp; shell helper for TopBar Network, Bluetooth, Brightness (DDC/CI),
/// and native Win11 Notification Center / Quick Settings flyout invocation.
/// Zero cmd.exe / powershell.exe / netsh subprocesses.
/// </summary>
internal static class TopBarHardwareHelper
{
    private const uint LWA_ALPHA = 0x00000002;
    private const byte VK_LWIN = 0x5B;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
    private const uint DIGCF_PRESENT = 0x00000002;

    private static readonly Guid GuidDevClassBluetooth = new("e0cbf06c-cd8b-4647-bb8a-263b43f0f974");

    private static readonly Regex UnreadCountRegex = new(
        @"(\d+)\s*(?:条新通知|条通知|new\s+notification)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] VirtualAdapterKeywords =
    {
        "hyper-v", "wsl", "virtual", "vmware", "virtualbox", "vethernet",
        "tap-", "wintun", "tailscale", "flowengine", "wanflow", "zerotier",
        "wireguard", "clash", "mihomo", "sing-box", "vpn", "loopback",
        "bluetooth", "teredo", "isatap", "6to4", "km-test"
    };

    // ==================== WLAN API (wlanapi.dll) ====================

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint dwClientVersion, nint pReserved, out uint pdwNegotiatedVersion, out nint phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(nint hClientHandle, nint pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(nint hClientHandle, nint pReserved, out nint ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(
        nint hClientHandle,
        ref Guid pInterfaceGuid,
        int opCode,
        nint pReserved,
        out uint pdwDataSize,
        out nint ppData,
        out int pWlanOpcodeValueType);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(nint pMemory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WLAN_INTERFACE_INFO
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string strInterfaceDescription;
        public int isState;
    }

    // ==================== Bluetooth API (bthprops.cpl) ====================

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern nint BluetoothFindFirstRadio(ref BLUETOOTH_FIND_RADIO_PARAMS pbtfrp, out nint phRadio);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindRadioClose(nint hFind);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern uint BluetoothGetRadioInfo(nint hRadio, ref BLUETOOTH_RADIO_INFO pRadioInfo);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern nint BluetoothFindFirstDevice(ref BLUETOOTH_DEVICE_SEARCH_PARAMS pbtsp, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindNextDevice(nint hFind, ref BLUETOOTH_DEVICE_INFO pbtdi);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindDeviceClose(nint hFind);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_FIND_RADIO_PARAMS
    {
        public uint dwSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_RADIO_INFO
    {
        public uint dwSize;
        public ulong address;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
        public uint ulClassofDevice;
        public ushort lmpSubversion;
        public ushort manufacturer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLUETOOTH_DEVICE_SEARCH_PARAMS
    {
        public uint dwSize;
        public bool fReturnAuthenticated;
        public bool fReturnRemembered;
        public bool fReturnUnknown;
        public bool fReturnConnected;
        public bool fIssueInquiry;
        public byte cTimeoutMultiplier;
        public nint hRadio;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BLUETOOTH_DEVICE_INFO
    {
        public uint dwSize;
        public ulong Address;
        public uint ulClassofDevice;
        public bool fConnected;
        public bool fRemembered;
        public bool fAuthenticated;
        public SYSTEMTIME stLastSeen;
        public SYSTEMTIME stLastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)]
        public string szName;
    }

    // ==================== SetupAPI (detect Bluetooth adapter when Radio is OFF) ====================

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint SetupDiGetClassDevsW(ref Guid classGuid, string? enumerator, nint hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(nint deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(nint deviceInfoSet);

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public nint Reserved;
    }

    // ==================== DDC/CI Brightness (dxva2.dll) ====================

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(nint hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(nint hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(nint hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public nint hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    // ==================== Shell / Lock / Taskbar UIA ====================

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool LockWorkStation();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hWndParent, nint hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetWindowLongPtrW(nint hWnd, int nIndex, nint dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(nint hwnd, uint crKey, byte bAlpha, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    // ==================== 1. NETWORK ====================

    public static TopBarNetworkSnapshot CollectNetwork()
    {
        try
        {
            var wlanByDesc = QueryConnectedWifiInterfaces();
            var physicals = new List<TopBarNetworkAdapterInfo>();
            string? vpnName = null;

            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                string name = nic.Name ?? string.Empty;
                string desc = nic.Description ?? string.Empty;

                if (IsVirtualOrTunnelAdapter(nic.NetworkInterfaceType, name, desc))
                {
                    if (vpnName is null && IsLikelyVpnTunnel(nic.NetworkInterfaceType, name, desc))
                        vpnName = string.IsNullOrWhiteSpace(name) ? desc : name;
                    continue;
                }

                bool isWifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
                bool isEth = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                    or NetworkInterfaceType.GigabitEthernet
                    or NetworkInterfaceType.FastEthernetT
                    or NetworkInterfaceType.FastEthernetFx
                    or NetworkInterfaceType.Ethernet3Megabit;
                if (!isWifi && !isEth) continue;

                IPInterfaceProperties? ipProps = null;
                try { ipProps = nic.GetIPProperties(); } catch { }

                string? ipv4 = ipProps?.UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork &&
                                         !System.Net.IPAddress.IsLoopback(a.Address) &&
                                         !a.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    ?.Address.ToString();

                bool hasGateway = ipProps?.GatewayAddresses
                    .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork &&
                              !g.Address.Equals(System.Net.IPAddress.Any)) ?? false;

                string? ssid = null;
                int signal = -1;
                if (isWifi)
                {
                    if (wlanByDesc.TryGetValue(desc, out var wifiInfo) ||
                        (wlanByDesc.Count > 0 && TryMatchFirstWifi(wlanByDesc, out wifiInfo)))
                    {
                        ssid = wifiInfo.Ssid;
                        signal = wifiInfo.SignalPercent;
                    }
                }

                long speedMbps = nic.Speed > 0 ? Math.Max(1, nic.Speed / 1_000_000L) : 0;
                physicals.Add(new TopBarNetworkAdapterInfo
                {
                    Name = name,
                    Description = desc,
                    Kind = isWifi ? TopBarNetworkKind.Wifi : TopBarNetworkKind.Ethernet,
                    Ssid = ssid,
                    SignalPercent = signal,
                    Ipv4Address = ipv4,
                    SpeedMbps = speedMbps,
                    HasInternetGateway = hasGateway
                });
            }

            if (physicals.Count == 0)
            {
                return new TopBarNetworkSnapshot
                {
                    IsConnected = false,
                    PrimaryKind = TopBarNetworkKind.Disconnected,
                    PrimaryName = "未连接",
                    HasVpnTunnel = vpnName is not null,
                    VpnName = vpnName,
                    SummaryText = "未连接网络",
                    UpdatedAt = DateTime.Now
                };
            }

            // Rank: has gateway + IPv4 first, then Wi-Fi with SSID or Ethernet, then higher link speed
            var ordered = physicals
                .OrderByDescending(a => a.HasInternetGateway && !string.IsNullOrEmpty(a.Ipv4Address))
                .ThenByDescending(a => !string.IsNullOrEmpty(a.Ipv4Address))
                .ThenByDescending(a => a.Kind == TopBarNetworkKind.Ethernet ? 2 : (string.IsNullOrEmpty(a.Ssid) ? 0 : 1))
                .ThenByDescending(a => a.SpeedMbps)
                .ToList();

            var primary = ordered[0];
            string displayName = primary.Kind == TopBarNetworkKind.Wifi && !string.IsNullOrWhiteSpace(primary.Ssid)
                ? primary.Ssid!
                : (!string.IsNullOrWhiteSpace(primary.Name) ? primary.Name : (primary.Kind == TopBarNetworkKind.Wifi ? "WLAN" : "以太网"));

            string summary = primary.Kind == TopBarNetworkKind.Wifi
                ? (primary.SignalPercent >= 0 ? $"{displayName} · {primary.SignalPercent}%" : displayName)
                : (primary.Ipv4Address is not null ? $"{displayName} · {primary.Ipv4Address}" : displayName);

            return new TopBarNetworkSnapshot
            {
                IsConnected = true,
                PrimaryKind = primary.Kind,
                PrimaryName = displayName,
                AdapterDescription = primary.Description,
                Ipv4Address = primary.Ipv4Address,
                WifiSignalPercent = primary.SignalPercent,
                SpeedMbps = primary.SpeedMbps,
                HasVpnTunnel = vpnName is not null,
                VpnName = vpnName,
                ActiveAdapters = ordered,
                SummaryText = summary,
                UpdatedAt = DateTime.Now
            };
        }
        catch
        {
            return new TopBarNetworkSnapshot { UpdatedAt = DateTime.Now };
        }
    }

    internal static bool IsVirtualOrTunnelAdapter(NetworkInterfaceType type, string name, string description)
    {
        if (type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) return true;
        string combined = $"{name} {description}".ToLowerInvariant();
        foreach (string kw in VirtualAdapterKeywords)
        {
            if (combined.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsLikelyVpnTunnel(NetworkInterfaceType type, string name, string description)
    {
        string combined = $"{name} {description}".ToLowerInvariant();
        if (combined.Contains("hyper-v", StringComparison.Ordinal) ||
            combined.Contains("wsl", StringComparison.Ordinal) ||
            combined.Contains("vethernet", StringComparison.Ordinal) ||
            combined.Contains("bluetooth", StringComparison.Ordinal) ||
            combined.Contains("loopback", StringComparison.Ordinal))
            return false;
        return type == NetworkInterfaceType.Tunnel ||
               combined.Contains("tailscale", StringComparison.Ordinal) ||
               combined.Contains("flowengine", StringComparison.Ordinal) ||
               combined.Contains("wanflow", StringComparison.Ordinal) ||
               combined.Contains("wireguard", StringComparison.Ordinal) ||
               combined.Contains("wintun", StringComparison.Ordinal) ||
               combined.Contains("clash", StringComparison.Ordinal) ||
               combined.Contains("vpn", StringComparison.Ordinal);
    }

    private static bool TryMatchFirstWifi(
        Dictionary<string, (string Ssid, int SignalPercent)> map,
        out (string Ssid, int SignalPercent) info)
    {
        foreach (var kv in map)
        {
            info = kv.Value;
            return true;
        }
        info = default;
        return false;
    }

    private static Dictionary<string, (string Ssid, int SignalPercent)> QueryConnectedWifiInterfaces()
    {
        var result = new Dictionary<string, (string, int)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (WlanOpenHandle(2, nint.Zero, out _, out nint hClient) != 0 || hClient == nint.Zero)
                return result;

            try
            {
                if (WlanEnumInterfaces(hClient, nint.Zero, out nint pList) != 0 || pList == nint.Zero)
                    return result;

                try
                {
                    int count = Marshal.ReadInt32(pList, 0);
                    int itemSize = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
                    for (int i = 0; i < count && i < 16; i++)
                    {
                        nint itemPtr = pList + 8 + i * itemSize;
                        var info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(itemPtr);
                        if (info.isState != 1 /* wlan_interface_state_connected */) continue;

                        Guid guid = info.InterfaceGuid;
                        if (WlanQueryInterface(hClient, ref guid, 7 /* wlan_intf_opcode_current_connection */, nint.Zero, out uint size, out nint pConn, out _) == 0 && pConn != nint.Zero)
                        {
                            try
                            {
                                if (size >= 580)
                                {
                                    uint ssidLen = (uint)Marshal.ReadInt32(pConn, 520);
                                    int safeLen = (int)Math.Min(32u, ssidLen);
                                    string ssid = string.Empty;
                                    if (safeLen > 0)
                                    {
                                        byte[] ssidBytes = new byte[safeLen];
                                        Marshal.Copy(pConn + 524, ssidBytes, 0, safeLen);
                                        ssid = Encoding.UTF8.GetString(ssidBytes).Trim('\0');
                                    }
                                    int signal = Math.Clamp(Marshal.ReadInt32(pConn, 576), 0, 100);
                                    if (!string.IsNullOrWhiteSpace(ssid))
                                    {
                                        result[info.strInterfaceDescription ?? string.Empty] = (ssid, signal);
                                    }
                                }
                            }
                            finally
                            {
                                WlanFreeMemory(pConn);
                            }
                        }
                    }
                }
                finally
                {
                    WlanFreeMemory(pList);
                }
            }
            finally
            {
                WlanCloseHandle(hClient, nint.Zero);
            }
        }
        catch { }
        return result;
    }

    // ==================== 2. BLUETOOTH ====================

    public static TopBarBluetoothSnapshot CollectBluetooth()
    {
        try
        {
            var radioParams = new BLUETOOTH_FIND_RADIO_PARAMS
            {
                dwSize = (uint)Marshal.SizeOf<BLUETOOTH_FIND_RADIO_PARAMS>()
            };

            nint hFind = BluetoothFindFirstRadio(ref radioParams, out nint hRadio);
            if (hFind != nint.Zero && hRadio != nint.Zero)
            {
                try
                {
                    var radioInfo = new BLUETOOTH_RADIO_INFO
                    {
                        dwSize = (uint)Marshal.SizeOf<BLUETOOTH_RADIO_INFO>()
                    };
                    string radioName = BluetoothGetRadioInfo(hRadio, ref radioInfo) == 0 && !string.IsNullOrWhiteSpace(radioInfo.szName)
                        ? radioInfo.szName.Trim()
                        : "蓝牙";

                    var devices = EnumeratePairedDevices(hRadio);
                    int connectedCount = devices.Count(d => d.IsConnected);
                    string summary = connectedCount > 0
                        ? $"已连接 {connectedCount} 台设备"
                        : (devices.Count > 0 ? $"已开启 · {devices.Count} 台已配对" : "蓝牙已开启");

                    return new TopBarBluetoothSnapshot
                    {
                        HasAdapter = true,
                        IsEnabled = true,
                        CanToggleRadio = false,
                        RadioName = radioName,
                        ConnectedCount = connectedCount,
                        Devices = devices,
                        SummaryText = summary,
                        UpdatedAt = DateTime.Now
                    };
                }
                finally
                {
                    CloseHandle(hRadio);
                    BluetoothFindRadioClose(hFind);
                }
            }

            // Radio not active -> check whether physical Bluetooth hardware exists (turned OFF vs absent)
            bool hasHardware = HasBluetoothHardwarePresent();
            if (hasHardware)
            {
                var offlinePaired = ReadRememberedDevicesFromRegistry();
                return new TopBarBluetoothSnapshot
                {
                    HasAdapter = true,
                    IsEnabled = false,
                    CanToggleRadio = false,
                    RadioName = "蓝牙",
                    ConnectedCount = 0,
                    Devices = offlinePaired,
                    SummaryText = "蓝牙已关闭",
                    UpdatedAt = DateTime.Now
                };
            }

            return new TopBarBluetoothSnapshot
            {
                HasAdapter = false,
                IsEnabled = false,
                CanToggleRadio = false,
                RadioName = string.Empty,
                ConnectedCount = 0,
                Devices = Array.Empty<BluetoothDeviceEntry>(),
                SummaryText = "未检测到蓝牙设备",
                UpdatedAt = DateTime.Now
            };
        }
        catch
        {
            return new TopBarBluetoothSnapshot
            {
                HasAdapter = false,
                IsEnabled = false,
                SummaryText = "未检测到蓝牙设备",
                UpdatedAt = DateTime.Now
            };
        }
    }

    private static List<BluetoothDeviceEntry> EnumeratePairedDevices(nint hRadio)
    {
        var list = new List<BluetoothDeviceEntry>();
        var search = new BLUETOOTH_DEVICE_SEARCH_PARAMS
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_SEARCH_PARAMS>(),
            fReturnAuthenticated = true,
            fReturnRemembered = true,
            fReturnConnected = true,
            fReturnUnknown = false,
            fIssueInquiry = false,
            cTimeoutMultiplier = 0,
            hRadio = hRadio
        };

        var info = new BLUETOOTH_DEVICE_INFO
        {
            dwSize = (uint)Marshal.SizeOf<BLUETOOTH_DEVICE_INFO>()
        };

        nint hDev = BluetoothFindFirstDevice(ref search, ref info);
        if (hDev == nint.Zero) return list;

        try
        {
            int guard = 0;
            do
            {
                string name = string.IsNullOrWhiteSpace(info.szName)
                    ? FormatBluetoothAddress(info.Address)
                    : info.szName.Trim();
                list.Add(new BluetoothDeviceEntry
                {
                    Address = FormatBluetoothAddress(info.Address),
                    Name = name,
                    IsConnected = info.fConnected,
                    IsAuthenticated = info.fAuthenticated,
                    Kind = ClassifyBluetoothDevice(info.ulClassofDevice)
                });
            }
            while (++guard < 32 && BluetoothFindNextDevice(hDev, ref info));
        }
        finally
        {
            BluetoothFindDeviceClose(hDev);
        }

        return list
            .OrderByDescending(d => d.IsConnected)
            .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool HasBluetoothHardwarePresent()
    {
        try
        {
            Guid cls = GuidDevClassBluetooth;
            nint devInfo = SetupDiGetClassDevsW(ref cls, null, nint.Zero, DIGCF_PRESENT);
            if (devInfo != nint.Zero && devInfo != new nint(-1))
            {
                try
                {
                    var data = new SP_DEVINFO_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVINFO_DATA>() };
                    if (SetupDiEnumDeviceInfo(devInfo, 0, ref data))
                        return true;
                }
                finally
                {
                    SetupDiDestroyDeviceInfoList(devInfo);
                }
            }
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices");
            if (key is not null && key.SubKeyCount > 0) return true;
        }
        catch { }

        return false;
    }

    private static List<BluetoothDeviceEntry> ReadRememberedDevicesFromRegistry()
    {
        var list = new List<BluetoothDeviceEntry>();
        try
        {
            using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\BTHPORT\Parameters\Devices");
            if (root is null) return list;

            foreach (string sub in root.GetSubKeyNames().Take(16))
            {
                try
                {
                    using var devKey = root.OpenSubKey(sub);
                    if (devKey is null) continue;
                    string? name = null;
                    if (devKey.GetValue("Name") is byte[] nameBytes && nameBytes.Length > 0)
                    {
                        name = Encoding.UTF8.GetString(nameBytes).Trim('\0', ' ');
                    }
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    uint cod = 0;
                    if (devKey.GetValue("COD") is int codInt) cod = unchecked((uint)codInt);

                    list.Add(new BluetoothDeviceEntry
                    {
                        Address = sub.ToUpperInvariant(),
                        Name = name,
                        IsConnected = false,
                        IsAuthenticated = true,
                        Kind = ClassifyBluetoothDevice(cod)
                    });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    internal static BluetoothDeviceKind ClassifyBluetoothDevice(uint classOfDevice)
    {
        uint major = (classOfDevice >> 8) & 0x1F;
        return major switch
        {
            0x01 => BluetoothDeviceKind.Computer,
            0x02 => BluetoothDeviceKind.Phone,
            0x04 => BluetoothDeviceKind.Audio,
            0x05 => ((classOfDevice >> 6) & 0x03) switch
            {
                1 => BluetoothDeviceKind.Keyboard,
                2 => BluetoothDeviceKind.Mouse,
                _ => BluetoothDeviceKind.Gamepad
            },
            _ => BluetoothDeviceKind.Unknown
        };
    }

    private static string FormatBluetoothAddress(ulong addr)
    {
        if (addr == 0) return string.Empty;
        return string.Join(":", Enumerable.Range(0, 6).Reverse().Select(i => ((addr >> (i * 8)) & 0xFF).ToString("X2")));
    }

    // ==================== 3. BRIGHTNESS (DDC/CI) ====================

    public static TopBarBrightnessSnapshot ProbePrimaryBrightness()
    {
        try
        {
            nint hMon = MonitorFromPoint(new POINT { X = 100, Y = 100 }, MONITOR_DEFAULTTOPRIMARY);
            if (hMon == nint.Zero) return new TopBarBrightnessSnapshot { IsSupported = false };

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
                return new TopBarBrightnessSnapshot { IsSupported = false };

            var monitors = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, monitors))
                return new TopBarBrightnessSnapshot { IsSupported = false };

            try
            {
                if (GetMonitorBrightness(monitors[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
                {
                    int pct = Math.Clamp((int)Math.Round((cur - min) * 100.0 / (max - min)), 0, 100);
                    return new TopBarBrightnessSnapshot
                    {
                        IsSupported = true,
                        Percent = pct,
                        DisplayName = monitors[0].szPhysicalMonitorDescription?.Trim() ?? "主显示器"
                    };
                }
            }
            finally
            {
                DestroyPhysicalMonitors(count, monitors);
            }
        }
        catch { }

        return new TopBarBrightnessSnapshot { IsSupported = false };
    }

    public static bool TrySetPrimaryBrightness(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        try
        {
            nint hMon = MonitorFromPoint(new POINT { X = 100, Y = 100 }, MONITOR_DEFAULTTOPRIMARY);
            if (hMon == nint.Zero) return false;

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
                return false;

            var monitors = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, monitors))
                return false;

            try
            {
                if (!GetMonitorBrightness(monitors[0].hPhysicalMonitor, out uint min, out _, out uint max) || max <= min)
                    return false;

                uint target = min + (uint)Math.Round((max - min) * (clamped / 100.0));
                return SetMonitorBrightness(monitors[0].hPhysicalMonitor, target);
            }
            finally
            {
                DestroyPhysicalMonitors(count, monitors);
            }
        }
        catch
        {
            return false;
        }
    }

    // ==================== 4. NOTIFICATIONS & WIN11 NATIVE FLYOUTS ====================

    public static TopBarNotificationSnapshot ReadNotificationBadge()
    {
        try
        {
            nint tray = FindWindowW("Shell_TrayWnd", null);
            if (tray == nint.Zero) return new TopBarNotificationSnapshot();
            nint bridge = FindWindowExW(tray, nint.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
            if (bridge == nint.Zero) return new TopBarNotificationSnapshot();

            var root = AutomationElement.FromHandle(bridge);
            var notifBtn = FindLastMatching(root, e =>
            {
                if (!string.Equals(e.Current.AutomationId, "SystemTrayIcon", StringComparison.Ordinal)) return false;
                string cls = e.Current.ClassName ?? string.Empty;
                string name = e.Current.Name ?? string.Empty;
                return cls.Equals("SystemTray.OmniButtonRight", StringComparison.Ordinal) &&
                       (name.Contains("通知", StringComparison.Ordinal) || name.Contains("Notification", StringComparison.OrdinalIgnoreCase));
            }, maxDepth: 6);

            if (notifBtn is not null)
            {
                return ParseNotificationUiaName(notifBtn.Current.Name);
            }
        }
        catch { }

        return new TopBarNotificationSnapshot();
    }

    internal static TopBarNotificationSnapshot ParseNotificationUiaName(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
            return new TopBarNotificationSnapshot();

        string s = rawName.Trim();
        bool dnd = s.Contains("请勿打扰", StringComparison.Ordinal) ||
                   s.Contains("勿扰", StringComparison.Ordinal) ||
                   s.Contains("专注", StringComparison.Ordinal) ||
                   s.Contains("Do not disturb", StringComparison.OrdinalIgnoreCase) ||
                   s.Contains("Focus", StringComparison.OrdinalIgnoreCase);

        int count = 0;
        var m = UnreadCountRegex.Match(s);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int parsed) && parsed > 0)
        {
            count = parsed;
        }

        string summary = count > 0
            ? (dnd ? $"{count} 条新通知 · 勿扰" : $"{count} 条新通知")
            : (dnd ? "无新通知 · 勿扰" : "通知中心");

        return new TopBarNotificationSnapshot
        {
            UnreadCount = count,
            IsDoNotDisturb = dnd,
            SummaryText = summary
        };
    }

    /// <summary>
    /// Opens Win11 Native Notification Center (Win+N) or Quick Settings (Win+A) cleanly even while
    /// TaoView hides Shell_TrayWnd (SW_HIDE): holds Shell_TrayWnd at alpha=0 (100% invisible) briefly
    /// while invoking the native SystemTrayIcon UIA button, with Win+N / Win+A fallback on older builds.
    /// </summary>
    public static void InvokeNativeSystemFlyout(ITaskbarHelper taskbar, bool isQuickSettings)
    {
        Task.Run(() =>
        {
            nint tray = FindWindowW("Shell_TrayWnd", null);
            bool wasHidden = tray != nint.Zero && !IsWindowVisible(tray);
            long origEx = 0;
            bool heldInvisible = false;

            try
            {
                if (wasHidden)
                {
                    origEx = GetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE).ToInt64();
                    taskbar.SetSilentSamplingGuard(true);
                    SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE,
                        new nint(origEx | Win32Constants.WS_EX_LAYERED | Win32Constants.WS_EX_TRANSPARENT));
                    SetLayeredWindowAttributes(tray, 0, 0, LWA_ALPHA);
                    ShowWindow(tray, Win32Constants.SW_SHOWNOACTIVATE);
                    heldInvisible = true;
                    Thread.Sleep(35);
                }

                bool invokedViaUia = false;
                if (tray != nint.Zero)
                {
                    nint bridge = FindWindowExW(tray, nint.Zero, "Windows.UI.Composition.DesktopWindowContentBridge", null);
                    if (bridge != nint.Zero)
                    {
                        var root = AutomationElement.FromHandle(bridge);
                        AutomationElement? target = isQuickSettings
                            ? FindLastMatching(root, e =>
                                string.Equals(e.Current.AutomationId, "SystemTrayIcon", StringComparison.Ordinal) &&
                                string.Equals(e.Current.ClassName, "SystemTray.AccentButton", StringComparison.Ordinal), 6)
                            : FindLastMatching(root, e =>
                            {
                                if (!string.Equals(e.Current.AutomationId, "SystemTrayIcon", StringComparison.Ordinal)) return false;
                                string cls = e.Current.ClassName ?? string.Empty;
                                string nm = e.Current.Name ?? string.Empty;
                                return cls.Equals("SystemTray.OmniButtonRight", StringComparison.Ordinal) &&
                                       (nm.Contains("通知", StringComparison.Ordinal) || nm.Contains("Notification", StringComparison.OrdinalIgnoreCase));
                            }, 6)
                              ?? FindLastMatching(root, e =>
                                string.Equals(e.Current.AutomationId, "SystemTrayIcon", StringComparison.Ordinal) &&
                                string.Equals(e.Current.ClassName, "SystemTray.OmniButtonLeft", StringComparison.Ordinal), 6);

                        invokedViaUia = TryInvokeElement(target);
                    }
                }

                if (!invokedViaUia)
                {
                    byte vk = isQuickSettings ? (byte)'A' : (byte)'N';
                    keybd_event(VK_LWIN, 0, 0, 0);
                    keybd_event(vk, 0, 0, 0);
                    keybd_event(vk, 0, KEYEVENTF_KEYUP, 0);
                    keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, 0);
                }

                // Allow Explorer's XAML flyout host to materialize before hiding Shell_TrayWnd back to SW_HIDE
                Thread.Sleep(240);
            }
            catch { }
            finally
            {
                if (heldInvisible && tray != nint.Zero)
                {
                    ShowWindow(tray, Win32Constants.SW_HIDE);
                    SetLayeredWindowAttributes(tray, 0, 255, LWA_ALPHA);
                    SetWindowLongPtrW(tray, Win32Constants.GWL_EXSTYLE, new nint(origEx));
                    taskbar.SetSilentSamplingGuard(false);
                }
                else
                {
                    taskbar.EnsureHiddenIfEnabled();
                }
            }
        });
    }

    public static void LockCurrentWorkstation()
    {
        try { LockWorkStation(); } catch { }
    }

    private static AutomationElement? FindLastMatching(AutomationElement? root, Func<AutomationElement, bool> predicate, int maxDepth, int depth = 0)
    {
        if (root is null || depth > maxDepth) return null;
        AutomationElement? match = null;
        try
        {
            if (predicate(root)) match = root;
        }
        catch { }

        try
        {
            var child = TreeWalker.RawViewWalker.GetFirstChild(root);
            int guard = 0;
            while (child is not null && guard++ < 50)
            {
                var found = FindLastMatching(child, predicate, maxDepth, depth + 1);
                if (found is not null) match = found;
                child = TreeWalker.RawViewWalker.GetNextSibling(child);
            }
        }
        catch { }
        return match;
    }

    private static bool TryInvokeElement(AutomationElement? el)
    {
        if (el is null) return false;
        try
        {
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out object? invObj) && invObj is InvokePattern inv)
            {
                inv.Invoke();
                return true;
            }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out object? togObj) && togObj is TogglePattern tog)
            {
                tog.Toggle();
                return true;
            }
        }
        catch { }
        return false;
    }
}
