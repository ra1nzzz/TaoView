#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <cstdint>

namespace tao {

struct SystemMetricsSnapshot {
    double cpuPercent = 0.0;
    double ramPercent = 0.0;
    double ramUsedGb = 0.0;
    double ramTotalGb = 0.0;
    double ssdPercent = 0.0;
    double ssdUsedGb = 0.0;
    double ssdTotalGb = 0.0;
};

class SystemMetricsCollector {
public:
    SystemMetricsSnapshot Sample() noexcept;

private:
    uint64_t m_prevIdle = 0;
    uint64_t m_prevKernel = 0;
    uint64_t m_prevUser = 0;
    bool m_hasPrevCpu = false;
};

bool OptimizeMemoryWorkingSets(int* outTrimmedCount = nullptr, double* outFreedMb = nullptr) noexcept;
bool CleanTempAndRecycleBin(bool includeRecycleBin, int* outDeletedFiles = nullptr, double* outFreedMb = nullptr) noexcept;

} // namespace tao
