#pragma once
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <string>

namespace tao::lunar {

struct LunarDate {
    int year = 0;
    int month = 1;
    int day = 1;
    bool isLeapMonth = false;
    bool valid = false;
};

LunarDate SolarToLunar(int year, int month, int day) noexcept;
const wchar_t* GetWeekdayChinese(int dayOfWeek /* 0=Sun..6=Sat */) noexcept;
std::wstring GetFullLunarString(int year, int month, int day) noexcept;
std::wstring GetShortLunarDay(int year, int month, int day) noexcept;
int GetDaysInSolarMonth(int year, int month) noexcept;
int GetDayOfWeek(int year, int month, int day) noexcept; // 0=Sun..6=Sat

} // namespace tao::lunar
