using System;
using System.Globalization;
using System.Text.Json;

namespace MailMind;

internal static class DateTool
{
    internal static object Context(DateTime now) => new
    {
        today = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        weekday = now.DayOfWeek.ToString(),
        timezone = TimeZoneInfo.Local.Id,
        this_week_start = now.Date.AddDays(-(((int)now.DayOfWeek + 6) % 7)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
    };

    internal static string Calculate(JsonElement args)
    {
        var now = DateTime.Now;
        var date = now.Date;
        if (args.TryGetProperty("date", out var input) &&
            (input.ValueKind != JsonValueKind.String || !DateTime.TryParseExact(input.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)))
            throw new InvalidOperationException("日期必须使用 YYYY-MM-DD 格式。 ");
        int Offset(string name)
        {
            if (!args.TryGetProperty(name, out var value)) return 0;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out int offset)) throw new InvalidOperationException(name + " 必须是整数。");
            return offset;
        }
        try
        {
            date = date.AddYears(Offset("years")).AddMonths(Offset("months")).AddDays(Offset("days"));
            return JsonSerializer.Serialize(new { success = true, current = Context(now), date = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), weekday = date.DayOfWeek.ToString() }, MailAgent.ReadableJson);
        }
        catch (ArgumentOutOfRangeException) { throw new InvalidOperationException("日期计算超出支持范围。"); }
    }
}
