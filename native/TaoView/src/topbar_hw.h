#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>
#include <vector>

namespace tao::hw {

struct NetworkAdapterInfo {
    std::wstring name;
    std::wstring description;
    std::wstring ssid;
    std::wstring ipv4;
    bool isWifi = false;
    bool isConnected = false;
    int signalQuality = 0; // 0..100 for Wi-Fi
    uint64_t linkSpeedMbps = 0;
};

struct NetworkSnapshot {
    bool isOnline = false;
    bool isWifiPrimary = false;
    std::wstring primaryLabel; // SSID or Ethernet adapter name
    int signalQuality = 0;
    std::wstring activeVpnName;
    std::vector<NetworkAdapterInfo> adapters;
};

struct BluetoothDeviceItem {
    std::wstring name;
    std::wstring category; // L"音频" | L"输入" | L"手机" | L"电脑" | L"设备"
    bool connected = false;
    bool paired = false;
};

struct BluetoothSnapshot {
    bool hardwarePresent = false;
    bool radioOn = false;
    int connectedCount = 0;
    std::vector<BluetoothDeviceItem> devices;
};

struct AudioSnapshot {
    bool available = false;
    int volumePercent = 50; // 0..100
    bool muted = false;
};

struct BrightnessSnapshot {
    bool supported = false;
    int percent = 100; // 0..100
};

struct NotificationSnapshot {
    bool doNotDisturb = false;
    int unreadCount = 0;
};

NetworkSnapshot CollectNetwork() noexcept;
BluetoothSnapshot CollectBluetooth() noexcept;
AudioSnapshot CollectAudio() noexcept;
bool SetMasterVolume(int percent) noexcept;
bool SetMasterMute(bool muted) noexcept;
BrightnessSnapshot CollectBrightness() noexcept;
bool SetMonitorBrightnessPercent(int percent) noexcept;
NotificationSnapshot CollectNotifications() noexcept;
bool SetDoNotDisturb(bool enable) noexcept;
void OpenWindowsNotificationCenter() noexcept;
void OpenWindowsQuickSettings() noexcept;
void TriggerLockWorkstation() noexcept;

// Exposed for unit testing virtual/tunnel adapter filtering
bool IsVirtualOrTunnelAdapterName(const wchar_t* name, const wchar_t* desc) noexcept;

} // namespace tao::hw
