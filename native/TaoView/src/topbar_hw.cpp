#include "topbar_hw.h"
#include <winsock2.h>
#include <ws2tcpip.h>
#include <iphlpapi.h>
#include <mmdeviceapi.h>
#include <endpointvolume.h>
#include <setupapi.h>
#include <physicalmonitorenumerationapi.h>
#include <highlevelmonitorconfigurationapi.h>
#include <wrl/client.h>
#include <cstdio>
#include <cstring>

using Microsoft::WRL::ComPtr;

namespace tao::hw {

namespace {

bool ContainsAsciiICase(const wchar_t* hay, const wchar_t* needle) noexcept {
    if (!hay || !needle || !*needle) return false;
    size_t hLen = std::wcslen(hay);
    size_t nLen = std::wcslen(needle);
    if (hLen < nLen) return false;
    for (size_t i = 0; i + nLen <= hLen; ++i) {
        if (_wcsnicmp(hay + i, needle, nLen) == 0) return true;
    }
    return false;
}

bool IsLikelyVpnName(const wchar_t* name, const wchar_t* desc) noexcept {
    static constexpr const wchar_t* kVpnKeys[] = {
        L"vpn", L"clash", L"mihomo", L"sing-box", L"wintun", L"wireguard",
        L"tailscale", L"zerotier", L"tap-", L"flowengine", L"wanflow"
    };
    for (const wchar_t* k : kVpnKeys) {
        if (ContainsAsciiICase(name, k) || ContainsAsciiICase(desc, k)) return true;
    }
    return false;
}

// Minimal WLANAPI structures for dynamic GetProcAddress loading (zero link dependency on wlanapi.dll)
struct WlanInterfaceInfoRaw {
    GUID interfaceGuid;
    wchar_t description[256];
    int state; // 1 == wlan_interface_state_connected
};
struct WlanInterfaceInfoListRaw {
    DWORD numberOfItems;
    DWORD index;
    WlanInterfaceInfoRaw info[1];
};
struct Dot11SsidRaw {
    ULONG ssidLength;
    UCHAR ssid[32];
};
struct WlanAssociationAttrRaw {
    Dot11SsidRaw dot11Ssid;
    int dot11BssType;
    UCHAR dot11Bssid[6];
    int dot11PhyType;
    ULONG uDot11PhyIndex;
    ULONG wlanSignalQuality;
    ULONG ulRxRate;
    ULONG ulTxRate;
};
struct WlanConnectionAttrRaw {
    int isState;
    int wlanConnectionMode;
    wchar_t strProfileName[256];
    WlanAssociationAttrRaw wlanAssociationAttributes;
};

struct WifiInfo {
    std::wstring desc;
    std::wstring ssid;
    int signal = 0;
};

std::vector<WifiInfo> QueryWlanConnected() noexcept {
    std::vector<WifiInfo> result;
    HMODULE hWlan = LoadLibraryW(L"wlanapi.dll");
    if (!hWlan) return result;

    using FnOpen = DWORD(WINAPI*)(DWORD, PVOID, PDWORD, PHANDLE);
    using FnClose = DWORD(WINAPI*)(HANDLE, PVOID);
    using FnEnum = DWORD(WINAPI*)(HANDLE, PVOID, PVOID*);
    using FnQuery = DWORD(WINAPI*)(HANDLE, const GUID*, int, PVOID, PDWORD, PVOID*, int*);
    using FnFree = void(WINAPI*)(PVOID);

    auto pOpen = reinterpret_cast<FnOpen>(GetProcAddress(hWlan, "WlanOpenHandle"));
    auto pClose = reinterpret_cast<FnClose>(GetProcAddress(hWlan, "WlanCloseHandle"));
    auto pEnum = reinterpret_cast<FnEnum>(GetProcAddress(hWlan, "WlanEnumInterfaces"));
    auto pQuery = reinterpret_cast<FnQuery>(GetProcAddress(hWlan, "WlanQueryInterface"));
    auto pFree = reinterpret_cast<FnFree>(GetProcAddress(hWlan, "WlanFreeMemory"));

    if (pOpen && pClose && pEnum && pQuery && pFree) {
        DWORD negVer = 0;
        HANDLE hClient = nullptr;
        if (pOpen(2, nullptr, &negVer, &hClient) == ERROR_SUCCESS && hClient) {
            PVOID rawList = nullptr;
            if (pEnum(hClient, nullptr, &rawList) == ERROR_SUCCESS && rawList) {
                auto* list = static_cast<WlanInterfaceInfoListRaw*>(rawList);
                for (DWORD i = 0; i < list->numberOfItems; ++i) {
                    const auto& iface = list->info[i];
                    if (iface.state != 1) continue; // not connected
                    DWORD sz = 0;
                    PVOID rawConn = nullptr;
                    int opType = 0;
                    // wlan_intf_opcode_current_connection == 7
                    if (pQuery(hClient, &iface.interfaceGuid, 7, nullptr, &sz, &rawConn, &opType) == ERROR_SUCCESS &&
                        rawConn && sz >= sizeof(WlanConnectionAttrRaw)) {
                        const auto* conn = static_cast<const WlanConnectionAttrRaw*>(rawConn);
                        WifiInfo wi{};
                        wi.desc = iface.description;
                        wi.signal = static_cast<int>(conn->wlanAssociationAttributes.wlanSignalQuality);
                        if (wi.signal > 100) wi.signal = 100;
                        ULONG sLen = conn->wlanAssociationAttributes.dot11Ssid.ssidLength;
                        if (sLen > 0 && sLen <= 32) {
                            wchar_t wbuf[64]{};
                            int wlen = MultiByteToWideChar(
                                CP_UTF8, 0,
                                reinterpret_cast<const char*>(conn->wlanAssociationAttributes.dot11Ssid.ssid),
                                static_cast<int>(sLen), wbuf, _countof(wbuf) - 1);
                            if (wlen > 0) wi.ssid.assign(wbuf, static_cast<size_t>(wlen));
                        }
                        if (wi.ssid.empty()) wi.ssid = conn->strProfileName;
                        result.push_back(std::move(wi));
                        pFree(rawConn);
                    }
                }
                pFree(rawList);
            }
            pClose(hClient, nullptr);
        }
    }
    FreeLibrary(hWlan);
    return result;
}

// Bluetooth dynamic API structs matching bthprops.cpl
struct BtFindRadioParamsRaw { DWORD dwSize; };
struct BtDeviceSearchParamsRaw {
    DWORD dwSize;
    BOOL fReturnAuthenticated;
    BOOL fReturnRemembered;
    BOOL fReturnUnknown;
    BOOL fReturnConnected;
    BOOL fIssueInquiry;
    UCHAR cTimeoutMultiplier;
    HANDLE hRadio;
};
struct BtDeviceInfoRaw {
    DWORD dwSize;
    ULONGLONG address;
    ULONG ulClassofDevice;
    BOOL fConnected;
    BOOL fRemembered;
    BOOL fAuthenticated;
    SYSTEMTIME stLastSeen;
    SYSTEMTIME stLastUsed;
    wchar_t szName[248];
};

std::wstring CategorizeBluetoothClass(ULONG cod) noexcept {
    ULONG major = (cod >> 8) & 0x1Fu;
    switch (major) {
    case 1: return L"电脑";
    case 2: return L"手机";
    case 4: return L"音频";
    case 5: return L"输入";
    default: return L"设备";
    }
}

void SendWinKeyChord(WORD vkSecond) noexcept {
    INPUT in[4]{};
    in[0].type = INPUT_KEYBOARD; in[0].ki.wVk = VK_LWIN;
    in[1].type = INPUT_KEYBOARD; in[1].ki.wVk = vkSecond;
    in[2].type = INPUT_KEYBOARD; in[2].ki.wVk = vkSecond; in[2].ki.dwFlags = KEYEVENTF_KEYUP;
    in[3].type = INPUT_KEYBOARD; in[3].ki.wVk = VK_LWIN; in[3].ki.dwFlags = KEYEVENTF_KEYUP;
    SendInput(4, in, sizeof(INPUT));
}

} // namespace

bool IsVirtualOrTunnelAdapterName(const wchar_t* name, const wchar_t* desc) noexcept {
    static constexpr const wchar_t* kVirtualKeys[] = {
        L"hyper-v", L"wsl", L"virtual", L"vmware", L"virtualbox", L"vethernet",
        L"tap-", L"wintun", L"tailscale", L"flowengine", L"wanflow", L"zerotier",
        L"wireguard", L"clash", L"mihomo", L"sing-box", L"vpn", L"loopback",
        L"bluetooth", L"teredo", L"isatap", L"6to4", L"km-test"
    };
    for (const wchar_t* k : kVirtualKeys) {
        if (ContainsAsciiICase(name, k) || ContainsAsciiICase(desc, k)) return true;
    }
    return false;
}

NetworkSnapshot CollectNetwork() noexcept {
    NetworkSnapshot snap{};
    auto wifis = QueryWlanConnected();

    ULONG bufLen = 32768;
    std::vector<uint8_t> buf(bufLen);
    ULONG rc = GetAdaptersAddresses(AF_INET, GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER,
                                    nullptr, reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data()), &bufLen);
    if (rc == ERROR_BUFFER_OVERFLOW && bufLen <= 512 * 1024) {
        buf.resize(bufLen);
        rc = GetAdaptersAddresses(AF_INET, GAA_FLAG_SKIP_ANYCAST | GAA_FLAG_SKIP_MULTICAST | GAA_FLAG_SKIP_DNS_SERVER,
                                  nullptr, reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data()), &bufLen);
    }
    if (rc != NO_ERROR) return snap;

    for (auto* a = reinterpret_cast<IP_ADAPTER_ADDRESSES*>(buf.data()); a != nullptr; a = a->Next) {
        if (a->OperStatus != IfOperStatusUp) continue;
        if (a->IfType == IF_TYPE_SOFTWARE_LOOPBACK) continue;

        const wchar_t* fname = a->FriendlyName ? a->FriendlyName : L"";
        const wchar_t* desc = a->Description ? a->Description : L"";

        if (a->IfType == IF_TYPE_TUNNEL || IsVirtualOrTunnelAdapterName(fname, desc)) {
            if (snap.activeVpnName.empty() && IsLikelyVpnName(fname, desc)) {
                snap.activeVpnName = *fname ? fname : desc;
            }
            continue;
        }

        bool isWifi = (a->IfType == IF_TYPE_IEEE80211);
        bool isEth = (a->IfType == IF_TYPE_ETHERNET_CSMACD || a->IfType == IF_TYPE_GIGABITETHERNET);
        if (!isWifi && !isEth) continue;

        NetworkAdapterInfo info{};
        info.name = fname;
        info.description = desc;
        info.isWifi = isWifi;
        info.isConnected = true;
        info.linkSpeedMbps = a->TransmitLinkSpeed / 1000000ULL;

        for (auto* ua = a->FirstUnicastAddress; ua != nullptr; ua = ua->Next) {
            if (ua->Address.lpSockaddr && ua->Address.lpSockaddr->sa_family == AF_INET) {
                auto* sin = reinterpret_cast<sockaddr_in*>(ua->Address.lpSockaddr);
                wchar_t ipBuf[48]{};
                if (InetNtopW(AF_INET, &sin->sin_addr, ipBuf, _countof(ipBuf))) {
                    info.ipv4 = ipBuf;
                    break;
                }
            }
        }

        if (isWifi) {
            for (const auto& w : wifis) {
                if (_wcsicmp(w.desc.c_str(), desc) == 0 || wifis.size() == 1) {
                    info.ssid = w.ssid;
                    info.signalQuality = w.signal;
                    break;
                }
            }
        }
        snap.adapters.push_back(std::move(info));
    }

    if (!snap.adapters.empty()) {
        snap.isOnline = true;
        const NetworkAdapterInfo* primary = &snap.adapters[0];
        for (const auto& ad : snap.adapters) {
            if (!ad.isWifi) { primary = &ad; break; } // prefer wired if both active
        }
        snap.isWifiPrimary = primary->isWifi;
        snap.signalQuality = primary->signalQuality;
        snap.primaryLabel = (primary->isWifi && !primary->ssid.empty()) ? primary->ssid : primary->name;
    }

    return snap;
}

BluetoothSnapshot CollectBluetooth() noexcept {
    BluetoothSnapshot snap{};

    // Detect Bluetooth adapter hardware even when radio is turned off
    static const GUID kGuidDevClassBluetooth =
        { 0xe0cbf06c, 0xcd8b, 0x4647, { 0xbb, 0x8a, 0x26, 0x3b, 0x43, 0xf0, 0xf9, 0x74 } };
    HDEVINFO hDev = SetupDiGetClassDevsW(&kGuidDevClassBluetooth, nullptr, nullptr, DIGCF_PRESENT);
    if (hDev != INVALID_HANDLE_VALUE) {
        SP_DEVINFO_DATA dd{};
        dd.cbSize = sizeof(dd);
        if (SetupDiEnumDeviceInfo(hDev, 0, &dd)) {
            snap.hardwarePresent = true;
        }
        SetupDiDestroyDeviceInfoList(hDev);
    }

    HMODULE hBt = LoadLibraryW(L"bthprops.cpl");
    if (!hBt) return snap;

    using FnFindFirstRadio = HANDLE(WINAPI*)(const BtFindRadioParamsRaw*, HANDLE*);
    using FnFindRadioClose = BOOL(WINAPI*)(HANDLE);
    using FnFindFirstDev = HANDLE(WINAPI*)(const BtDeviceSearchParamsRaw*, BtDeviceInfoRaw*);
    using FnFindNextDev = BOOL(WINAPI*)(HANDLE, BtDeviceInfoRaw*);
    using FnFindDevClose = BOOL(WINAPI*)(HANDLE);

    auto pFirstRadio = reinterpret_cast<FnFindFirstRadio>(GetProcAddress(hBt, "BluetoothFindFirstRadio"));
    auto pCloseRadio = reinterpret_cast<FnFindRadioClose>(GetProcAddress(hBt, "BluetoothFindRadioClose"));
    auto pFirstDev = reinterpret_cast<FnFindFirstDev>(GetProcAddress(hBt, "BluetoothFindFirstDevice"));
    auto pNextDev = reinterpret_cast<FnFindNextDev>(GetProcAddress(hBt, "BluetoothFindNextDevice"));
    auto pCloseDev = reinterpret_cast<FnFindDevClose>(GetProcAddress(hBt, "BluetoothFindDeviceClose"));

    if (pFirstRadio && pCloseRadio && pFirstDev && pNextDev && pCloseDev) {
        BtFindRadioParamsRaw rp{ sizeof(rp) };
        HANDLE hRadio = nullptr;
        HANDLE hFindRadio = pFirstRadio(&rp, &hRadio);
        if (hFindRadio && hRadio) {
            snap.hardwarePresent = true;
            snap.radioOn = true;

            BtDeviceSearchParamsRaw sp{};
            sp.dwSize = sizeof(sp);
            sp.fReturnAuthenticated = TRUE;
            sp.fReturnRemembered = TRUE;
            sp.fReturnConnected = TRUE;
            sp.fReturnUnknown = FALSE;
            sp.fIssueInquiry = FALSE;
            sp.hRadio = hRadio;

            BtDeviceInfoRaw di{};
            di.dwSize = sizeof(di);
            HANDLE hFindDev = pFirstDev(&sp, &di);
            if (hFindDev) {
                do {
                    BluetoothDeviceItem item{};
                    item.name = di.szName[0] ? di.szName : L"Bluetooth 设备";
                    item.category = CategorizeBluetoothClass(di.ulClassofDevice);
                    item.connected = di.fConnected != FALSE;
                    item.paired = di.fAuthenticated != FALSE || di.fRemembered != FALSE;
                    if (item.connected) ++snap.connectedCount;
                    snap.devices.push_back(std::move(item));
                    if (snap.devices.size() >= 16) break;
                    di.dwSize = sizeof(di);
                } while (pNextDev(hFindDev, &di));
                pCloseDev(hFindDev);
            }
            CloseHandle(hRadio);
            pCloseRadio(hFindRadio);
        }
    }
    FreeLibrary(hBt);
    return snap;
}

namespace {

bool GetDefaultEndpointVolume(ComPtr<IAudioEndpointVolume>* outVol) noexcept {
    ComPtr<IMMDeviceEnumerator> enumerator;
    if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&enumerator)))) {
        return false;
    }
    ComPtr<IMMDevice> device;
    if (FAILED(enumerator->GetDefaultAudioEndpoint(eRender, eConsole, &device)) || !device) {
        return false;
    }
    return SUCCEEDED(device->Activate(__uuidof(IAudioEndpointVolume), CLSCTX_ALL, nullptr,
                                      reinterpret_cast<void**>(outVol->GetAddressOf())));
}

} // namespace

AudioSnapshot CollectAudio() noexcept {
    AudioSnapshot snap{};
    ComPtr<IAudioEndpointVolume> vol;
    if (!GetDefaultEndpointVolume(&vol)) return snap;
    float scalar = 0.0f;
    BOOL muted = FALSE;
    if (SUCCEEDED(vol->GetMasterVolumeLevelScalar(&scalar)) && SUCCEEDED(vol->GetMute(&muted))) {
        snap.available = true;
        int pct = static_cast<int>(scalar * 100.0f + 0.5f);
        if (pct < 0) pct = 0;
        if (pct > 100) pct = 100;
        snap.volumePercent = pct;
        snap.muted = muted != FALSE;
    }
    return snap;
}

bool SetMasterVolume(int percent) noexcept {
    if (percent < 0) percent = 0;
    if (percent > 100) percent = 100;
    ComPtr<IAudioEndpointVolume> vol;
    if (!GetDefaultEndpointVolume(&vol)) return false;
    return SUCCEEDED(vol->SetMasterVolumeLevelScalar(static_cast<float>(percent) / 100.0f, nullptr));
}

bool SetMasterMute(bool muted) noexcept {
    ComPtr<IAudioEndpointVolume> vol;
    if (!GetDefaultEndpointVolume(&vol)) return false;
    return SUCCEEDED(vol->SetMute(muted ? TRUE : FALSE, nullptr));
}

BrightnessSnapshot CollectBrightness() noexcept {
    BrightnessSnapshot snap{};
    HMODULE hDxva = LoadLibraryW(L"dxva2.dll");
    if (!hDxva) return snap;

    using FnGetCount = BOOL(WINAPI*)(HMONITOR, LPDWORD);
    using FnGetMons = BOOL(WINAPI*)(HMONITOR, DWORD, LPPHYSICAL_MONITOR);
    using FnGetBright = BOOL(WINAPI*)(HANDLE, LPDWORD, LPDWORD, LPDWORD);
    using FnDestroy = BOOL(WINAPI*)(DWORD, LPPHYSICAL_MONITOR);

    auto pCount = reinterpret_cast<FnGetCount>(GetProcAddress(hDxva, "GetNumberOfPhysicalMonitorsFromHMONITOR"));
    auto pMons = reinterpret_cast<FnGetMons>(GetProcAddress(hDxva, "GetPhysicalMonitorsFromHMONITOR"));
    auto pGet = reinterpret_cast<FnGetBright>(GetProcAddress(hDxva, "GetMonitorBrightness"));
    auto pDestroy = reinterpret_cast<FnDestroy>(GetProcAddress(hDxva, "DestroyPhysicalMonitors"));

    if (pCount && pMons && pGet && pDestroy) {
        HMONITOR hMon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
        DWORD count = 0;
        if (pCount(hMon, &count) && count > 0 && count <= 8) {
            std::vector<PHYSICAL_MONITOR> arr(count);
            if (pMons(hMon, count, arr.data())) {
                DWORD mn = 0, cur = 0, mx = 0;
                if (pGet(arr[0].hPhysicalMonitor, &mn, &cur, &mx) && mx > mn) {
                    snap.supported = true;
                    snap.percent = static_cast<int>(((cur - mn) * 100ULL) / (mx - mn));
                }
                pDestroy(count, arr.data());
            }
        }
    }
    FreeLibrary(hDxva);
    return snap;
}

bool SetMonitorBrightnessPercent(int percent) noexcept {
    if (percent < 0) percent = 0;
    if (percent > 100) percent = 100;
    HMODULE hDxva = LoadLibraryW(L"dxva2.dll");
    if (!hDxva) return false;

    using FnGetCount = BOOL(WINAPI*)(HMONITOR, LPDWORD);
    using FnGetMons = BOOL(WINAPI*)(HMONITOR, DWORD, LPPHYSICAL_MONITOR);
    using FnGetBright = BOOL(WINAPI*)(HANDLE, LPDWORD, LPDWORD, LPDWORD);
    using FnSetBright = BOOL(WINAPI*)(HANDLE, DWORD);
    using FnDestroy = BOOL(WINAPI*)(DWORD, LPPHYSICAL_MONITOR);

    auto pCount = reinterpret_cast<FnGetCount>(GetProcAddress(hDxva, "GetNumberOfPhysicalMonitorsFromHMONITOR"));
    auto pMons = reinterpret_cast<FnGetMons>(GetProcAddress(hDxva, "GetPhysicalMonitorsFromHMONITOR"));
    auto pGet = reinterpret_cast<FnGetBright>(GetProcAddress(hDxva, "GetMonitorBrightness"));
    auto pSet = reinterpret_cast<FnSetBright>(GetProcAddress(hDxva, "SetMonitorBrightness"));
    auto pDestroy = reinterpret_cast<FnDestroy>(GetProcAddress(hDxva, "DestroyPhysicalMonitors"));

    bool ok = false;
    if (pCount && pMons && pGet && pSet && pDestroy) {
        HMONITOR hMon = MonitorFromPoint(POINT{ 0, 0 }, MONITOR_DEFAULTTOPRIMARY);
        DWORD count = 0;
        if (pCount(hMon, &count) && count > 0 && count <= 8) {
            std::vector<PHYSICAL_MONITOR> arr(count);
            if (pMons(hMon, count, arr.data())) {
                DWORD mn = 0, cur = 0, mx = 0;
                if (pGet(arr[0].hPhysicalMonitor, &mn, &cur, &mx) && mx > mn) {
                    DWORD target = mn + static_cast<DWORD>((static_cast<uint64_t>(percent) * (mx - mn)) / 100ULL);
                    ok = pSet(arr[0].hPhysicalMonitor, target) != FALSE;
                }
                pDestroy(count, arr.data());
            }
        }
    }
    FreeLibrary(hDxva);
    return ok;
}

NotificationSnapshot CollectNotifications() noexcept {
    NotificationSnapshot snap{};
    HKEY hKey = nullptr;
    if (RegOpenKeyExW(HKEY_CURRENT_USER,
                      L"Software\\Microsoft\\Windows\\CurrentVersion\\Notifications\\Settings",
                      0, KEY_READ, &hKey) == ERROR_SUCCESS) {
        DWORD toastEnabled = 1;
        DWORD sz = sizeof(toastEnabled);
        if (RegQueryValueExW(hKey, L"NOC_GLOBAL_SETTING_TOASTS_ENABLED", nullptr, nullptr,
                             reinterpret_cast<LPBYTE>(&toastEnabled), &sz) == ERROR_SUCCESS) {
            snap.doNotDisturb = (toastEnabled == 0);
        }
        RegCloseKey(hKey);
    }
    return snap;
}

bool SetDoNotDisturb(bool enable) noexcept {
    HKEY hKey = nullptr;
    if (RegCreateKeyExW(HKEY_CURRENT_USER,
                        L"Software\\Microsoft\\Windows\\CurrentVersion\\Notifications\\Settings",
                        0, nullptr, 0, KEY_WRITE, nullptr, &hKey, nullptr) != ERROR_SUCCESS) {
        return false;
    }
    DWORD toastEnabled = enable ? 0u : 1u;
    LONG rc = RegSetValueExW(hKey, L"NOC_GLOBAL_SETTING_TOASTS_ENABLED", 0, REG_DWORD,
                             reinterpret_cast<const BYTE*>(&toastEnabled), sizeof(toastEnabled));
    RegCloseKey(hKey);
    return rc == ERROR_SUCCESS;
}

void OpenWindowsNotificationCenter() noexcept {
    SendWinKeyChord('N');
}

void OpenWindowsQuickSettings() noexcept {
    SendWinKeyChord('A');
}

void TriggerLockWorkstation() noexcept {
    LockWorkStation();
}

} // namespace tao::hw
