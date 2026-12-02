#include "lunar_calendar.h"
#include <cstdio>

namespace tao::lunar {

namespace {

// Standard 1900-2100 Chinese Lunisolar calendar bit-packed table (matches Windows ChineseLunisolarCalendar)
// Bits 0..3: leap month (0 = none, 1..12)
// Bits 4..15: month lengths from month 1 (bit 15) down to month 12 (bit 4); 1=30 days, 0=29 days
// Bit 16: leap month length (1=30 days, 0=29 days)
constexpr uint32_t kLunarInfo[201] = {
    0x04bd8,0x04ae0,0x0a570,0x054d5,0x0d260,0x0d950,0x16554,0x056a0,0x09ad0,0x055d2,
    0x04ae0,0x0a5b6,0x0a4d0,0x0d250,0x1d255,0x0b540,0x0d6a0,0x0ada2,0x095b0,0x14977,
    0x04970,0x0a4b0,0x0b4b5,0x06a50,0x06d40,0x1ab54,0x02b60,0x09570,0x052f2,0x04970,
    0x06566,0x0d4a0,0x0ea50,0x06e95,0x05ad0,0x02b60,0x186e3,0x092e0,0x1c8d7,0x0c950,
    0x0d4a0,0x1d8a6,0x0b550,0x056a0,0x1a5b4,0x025d0,0x092d0,0x0d2b2,0x0a950,0x0b557,
    0x06ca0,0x0b550,0x15355,0x04da0,0x0a5b0,0x14573,0x052b0,0x0a9a8,0x0e950,0x06aa0,
    0x0aea6,0x0ab50,0x04b60,0x0aae4,0x0a570,0x05260,0x0f263,0x0d950,0x05b57,0x056a0,
    0x096d0,0x04dd5,0x04ad0,0x0a4d0,0x0d4d4,0x0d250,0x0d558,0x0b540,0x0b6a0,0x195a6,
    0x095b0,0x049b0,0x0a974,0x0a4b0,0x0b27a,0x06a50,0x06d40,0x0af46,0x0ab60,0x09570,
    0x04af5,0x04970,0x064b0,0x074a3,0x0ea50,0x06b58,0x055c0,0x0ab60,0x096d5,0x092e0,
    0x0c960,0x0d954,0x0d4a0,0x0da50,0x07552,0x056a0,0x0abb7,0x025d0,0x092d0,0x0cab5,
    0x0a950,0x0b4a0,0x0baa4,0x0ad50,0x055d9,0x04ba0,0x0a5b0,0x15176,0x052b0,0x0a930,
    0x07954,0x06aa0,0x0ad50,0x05b52,0x04b60,0x0a6e6,0x0a4e0,0x0d260,0x0ea65,0x0d530,
    0x05aa0,0x076a3,0x096d0,0x04afb,0x04ad0,0x0a4d0,0x1d0b6,0x0d250,0x0d520,0x0dd45,
    0x0b5a0,0x056d0,0x055b2,0x049b0,0x0a577,0x0a4b0,0x0aa50,0x1b255,0x06d20,0x0ada0,
    0x14b63,0x09370,0x049f8,0x04970,0x064b0,0x168a6,0x0ea50,0x06b20,0x1a6c4,0x0aae0,
    0x0a2e0,0x0d2e3,0x0c960,0x0d557,0x0d4a0,0x0da50,0x05d55,0x056a0,0x0a6d0,0x055d4,
    0x052d0,0x0a9b8,0x0a950,0x0b4a0,0x0b6a6,0x0ad50,0x055a0,0x0aba4,0x0a5b0,0x052b0,
    0x0b273,0x06930,0x07337,0x06aa0,0x0ad50,0x14b55,0x04b60,0x0a570,0x054e4,0x0d160,
    0x0e968,0x0d520,0x0daa0,0x16aa6,0x056d0,0x04ae0,0x0a9d4,0x0a2d0,0x0d150,0x0f252,
    0x0d520
};

int LeapMonth(int y) noexcept {
    return static_cast<int>(kLunarInfo[y - 1900] & 0xF);
}

int LeapDays(int y) noexcept {
    if (LeapMonth(y) == 0) return 0;
    return (kLunarInfo[y - 1900] & 0x10000u) ? 30 : 29;
}

int MonthDays(int y, int m) noexcept {
    return (kLunarInfo[y - 1900] & (0x10000u >> m)) ? 30 : 29;
}

int LunarYearDays(int y) noexcept {
    int sum = 348;
    for (uint32_t mask = 0x8000u; mask > 0x8u; mask >>= 1) {
        if (kLunarInfo[y - 1900] & mask) sum += 1;
    }
    return sum + LeapDays(y);
}

int64_t DaysFromCivil(int y, int m, int d) noexcept {
    y -= (m <= 2) ? 1 : 0;
    int64_t era = (y >= 0 ? y : y - 399) / 400;
    unsigned yoe = static_cast<unsigned>(y - era * 400);
    unsigned doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + static_cast<unsigned>(d) - 1;
    unsigned doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    return era * 146097 + static_cast<int64_t>(doe) - 719468;
}

std::wstring FormatLunarDay(int day) noexcept {
    static constexpr const wchar_t* kPrefix[] = { L"初", L"十", L"廿", L"三" };
    static constexpr const wchar_t* kDigits[] = { L"日", L"一", L"二", L"三", L"四", L"五", L"六", L"七", L"八", L"九", L"十" };
    if (day == 10) return L"初十";
    if (day == 20) return L"二十";
    if (day == 30) return L"三十";
    int p = (day - 1) / 10;
    if (p < 0) p = 0;
    if (p > 3) p = 3;
    int d = day % 10;
    std::wstring out = kPrefix[p];
    out += kDigits[d];
    return out;
}

} // namespace

int GetDaysInSolarMonth(int year, int month) noexcept {
    static constexpr int kDays[12] = { 31, 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31 };
    if (month < 1 || month > 12) return 30;
    if (month == 2) {
        bool leap = ((year % 4 == 0) && (year % 100 != 0)) || (year % 400 == 0);
        return leap ? 29 : 28;
    }
    return kDays[month - 1];
}

int GetDayOfWeek(int year, int month, int day) noexcept {
    // 1970-01-01 was Thursday (4)
    int64_t z = DaysFromCivil(year, month, day);
    int dow = static_cast<int>((z + 4) % 7);
    if (dow < 0) dow += 7;
    return dow;
}

const wchar_t* GetWeekdayChinese(int dayOfWeek) noexcept {
    static constexpr const wchar_t* kDays[] = { L"周日", L"周一", L"周二", L"周三", L"周四", L"周五", L"周六" };
    int idx = dayOfWeek % 7;
    if (idx < 0) idx += 7;
    return kDays[idx];
}

LunarDate SolarToLunar(int year, int month, int day) noexcept {
    LunarDate res{};
    if (year < 1900 || year > 2100 || month < 1 || month > 12 || day < 1 || day > 31) {
        return res;
    }
    // Base date: 1900-01-31 is Lunar 1900-01-01
    int64_t offset = DaysFromCivil(year, month, day) - DaysFromCivil(1900, 1, 31);
    if (offset < 0) return res;

    int lYear = 1900;
    for (; lYear < 2100 && offset > 0; ++lYear) {
        int yDays = LunarYearDays(lYear);
        if (offset < yDays) break;
        offset -= yDays;
    }

    int leap = LeapMonth(lYear);
    bool isLeap = false;
    int lMonth = 1;
    for (; lMonth <= 12 && offset >= 0; ++lMonth) {
        int mDays = 0;
        if (leap > 0 && lMonth == (leap + 1) && !isLeap) {
            --lMonth;
            isLeap = true;
            mDays = LeapDays(lYear);
        } else {
            mDays = MonthDays(lYear, lMonth);
        }

        if (offset < mDays) break;
        offset -= mDays;
        if (isLeap && lMonth == leap) isLeap = false;
    }

    res.year = lYear;
    res.month = lMonth;
    res.day = static_cast<int>(offset) + 1;
    res.isLeapMonth = isLeap;
    res.valid = true;
    return res;
}

std::wstring GetFullLunarString(int year, int month, int day) noexcept {
    LunarDate ld = SolarToLunar(year, month, day);
    if (!ld.valid) {
        wchar_t fb[32];
        std::swprintf(fb, _countof(fb), L"%d年%d月%d日", year, month, day);
        return fb;
    }
    static constexpr const wchar_t* kStems[] = { L"甲", L"乙", L"丙", L"丁", L"戊", L"己", L"庚", L"辛", L"壬", L"癸" };
    static constexpr const wchar_t* kBranches[] = { L"子", L"丑", L"寅", L"卯", L"辰", L"巳", L"午", L"未", L"申", L"酉", L"戌", L"亥" };
    static constexpr const wchar_t* kZodiac[] = { L"鼠", L"牛", L"虎", L"兔", L"龙", L"蛇", L"马", L"羊", L"猴", L"鸡", L"狗", L"猪" };
    static constexpr const wchar_t* kMonths[] = { L"正", L"二", L"三", L"四", L"五", L"六", L"七", L"八", L"九", L"十", L"冬", L"腊" };

    int stemIdx = (ld.year - 4) % 10;
    if (stemIdx < 0) stemIdx += 10;
    int branchIdx = (ld.year - 4) % 12;
    if (branchIdx < 0) branchIdx += 12;
    int mIdx = ld.month - 1;
    if (mIdx < 0) mIdx = 0;
    if (mIdx > 11) mIdx = 11;

    std::wstring out;
    out += kStems[stemIdx];
    out += kBranches[branchIdx];
    out += kZodiac[branchIdx];
    out += L"年 ";
    if (ld.isLeapMonth) out += L"闰";
    out += kMonths[mIdx];
    out += L"月";
    out += FormatLunarDay(ld.day);
    return out;
}

std::wstring GetShortLunarDay(int year, int month, int day) noexcept {
    LunarDate ld = SolarToLunar(year, month, day);
    if (!ld.valid) return {};
    static constexpr const wchar_t* kMonths[] = { L"正", L"二", L"三", L"四", L"五", L"六", L"七", L"八", L"九", L"十", L"冬", L"腊" };
    if (ld.day == 1) {
        int mIdx = ld.month - 1;
        if (mIdx < 0) mIdx = 0;
        if (mIdx > 11) mIdx = 11;
        std::wstring out;
        if (ld.isLeapMonth) out += L"闰";
        out += kMonths[mIdx];
        out += L"月";
        return out;
    }
    return FormatLunarDay(ld.day);
}

} // namespace tao::lunar
