using System.Globalization;

namespace TaoView.Controls;

/// <summary>
/// Zero-dependency Chinese Lunisolar calendar helper for TopBar calendar popup and Clock/Calendar widget.
/// </summary>
public static class LunarCalendarHelper
{
    private static readonly ChineseLunisolarCalendar Lunar = new();

    private static readonly string[] HeavenlyStems =
        { "甲", "乙", "丙", "丁", "戊", "己", "庚", "辛", "壬", "癸" };

    private static readonly string[] EarthlyBranches =
        { "子", "丑", "寅", "卯", "辰", "巳", "午", "未", "申", "酉", "戌", "亥" };

    private static readonly string[] ZodiacAnimals =
        { "鼠", "牛", "虎", "兔", "龙", "蛇", "马", "羊", "猴", "鸡", "狗", "猪" };

    private static readonly string[] LunarMonths =
        { "正", "二", "三", "四", "五", "六", "七", "八", "九", "十", "冬", "腊" };

    private static readonly string[] LunarDayPrefix =
        { "初", "十", "廿", "三" };

    private static readonly string[] LunarDayDigits =
        { "日", "一", "二", "三", "四", "五", "六", "七", "八", "九", "十" };

    private static readonly string[] WeekdaysCn =
        { "周日", "周一", "周二", "周三", "周四", "周五", "周六" };

    public static string GetWeekdayChinese(DateTime date) => WeekdaysCn[(int)date.DayOfWeek];

    public static string GetFullLunarString(DateTime date)
    {
        try
        {
            int year = Lunar.GetYear(date);
            int month = Lunar.GetMonth(date);
            int day = Lunar.GetDayOfMonth(date);
            int leapMonth = Lunar.GetLeapMonth(year);

            bool isLeap = false;
            if (leapMonth > 0)
            {
                if (month == leapMonth)
                {
                    isLeap = true;
                    month--;
                }
                else if (month > leapMonth)
                {
                    month--;
                }
            }

            int stemIdx = (year - 4) % 10;
            if (stemIdx < 0) stemIdx += 10;
            int branchIdx = (year - 4) % 12;
            if (branchIdx < 0) branchIdx += 12;

            string ganzhi = $"{HeavenlyStems[stemIdx]}{EarthlyBranches[branchIdx]}{ZodiacAnimals[branchIdx]}年";
            string monthStr = $"{(isLeap ? "闰" : "")}{LunarMonths[Math.Clamp(month - 1, 0, 11)]}月";
            string dayStr = FormatLunarDay(day);

            return $"{ganzhi} {monthStr}{dayStr}";
        }
        catch
        {
            return date.ToString("yyyy年M月d日");
        }
    }

    public static string GetShortLunarDay(DateTime date)
    {
        try
        {
            int year = Lunar.GetYear(date);
            int month = Lunar.GetMonth(date);
            int day = Lunar.GetDayOfMonth(date);
            int leapMonth = Lunar.GetLeapMonth(year);

            bool isLeap = false;
            if (leapMonth > 0)
            {
                if (month == leapMonth)
                {
                    isLeap = true;
                    month--;
                }
                else if (month > leapMonth)
                {
                    month--;
                }
            }

            if (day == 1)
            {
                return $"{(isLeap ? "闰" : "")}{LunarMonths[Math.Clamp(month - 1, 0, 11)]}月";
            }

            return FormatLunarDay(day);
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string FormatLunarDay(int day) => day switch
    {
        10 => "初十",
        20 => "二十",
        30 => "三十",
        _ => $"{LunarDayPrefix[Math.Clamp((day - 1) / 10, 0, 3)]}{LunarDayDigits[day % 10]}"
    };
}
