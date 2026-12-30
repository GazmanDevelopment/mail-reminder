using System.Globalization;
using System.Text.RegularExpressions;

namespace MailReminder.Core;

/// <summary><see cref="Month"/> is null for "16th" or "Wednesday 16th" style text; the month then comes from <see cref="DateTextMatcher.Resolve"/>.</summary>
public sealed record ParsedDateText(int Day, int? Month, int? Year, DayOfWeek? Weekday, TimeOnly? Time);

/// <summary>Parses Australian-convention date words copied from an email (dd/mm wins when ambiguous).</summary>
public static class DateTextMatcher
{
    private const string MonthNames =
        @"(?<mon>jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|june?|july?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?)";

    private const RegexOptions Opts = RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly Regex Iso = new(@"(?<!\d)(?<y>\d{4})-(?<m>\d{2})-(?<d>\d{2})(?!\d)", Opts);
    private static readonly Regex Numeric = new(@"(?<![\d/.\-])(?<a>\d{1,2})[/\-.](?<b>\d{1,2})[/\-.](?<y>\d{4}|\d{2})(?!\d)", Opts);
    private static readonly Regex DayMonth = new(@"(?<![\d/])(?<d>\d{1,2})(?:st|nd|rd|th)?\s*(?:of\s+)?" + MonthNames + @"\b\.?(?:,?\s*(?<y>\d{4})(?!\d))?", Opts);
    // "18 to 20 January 2027", "18-20 Jan", "18th and 19th of March": the range's first day is the date.
    private static readonly Regex DayRange = new(@"(?<![\d/])(?<d>\d{1,2})(?:st|nd|rd|th)?\s*(?:to|until|through|and|[-\u2013\u2014])\s*\d{1,2}(?:st|nd|rd|th)?\s*(?:of\s+)?" + MonthNames + @"\b\.?(?:,?\s*(?<y>\d{4})(?!\d))?", Opts);
    private static readonly Regex MonthDay = new(@"\b" + MonthNames + @"\b\.?\s+(?<d>\d{1,2})(?:st|nd|rd|th)?\b(?:,?\s+(?<y>\d{4})(?!\d))?", Opts);
    // A day with an ordinal suffix and no month: "16th", "the 16th", "Wednesday 16th".
    private static readonly Regex OrdinalDay = new(@"(?<![\d/])(?:the\s+)?(?<d>\d{1,2})(?:st|nd|rd|th)\b(?!\s+(?:floor|instal|install|notice|reminder|payment|attempt|time|place|prize))", Opts);
    private static readonly Regex Weekday = new(@"\b(?<w>mon(?:day)?|tue(?:s(?:day)?)?|wed(?:nesday)?|thu(?:r(?:s(?:day)?)?)?|fri(?:day)?|sat(?:urday)?|sun(?:day)?)\b", Opts);
    private static readonly Regex TimeAmPm = new(@"\b(?<h>\d{1,2})(?::(?<m>\d{2}))?\s*(?<ap>am|pm)\b", Opts);
    private static readonly Regex Time24 = new(@"(?<![\d:])(?<h>[01]?\d|2[0-3]):(?<m>[0-5]\d)(?![\d:])", Opts);

    /// <summary>Returns null when no valid date can be read from the text.</summary>
    public static ParsedDateText? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        (int d, int m, int? y)? date = TryIso(text) ?? TryNumeric(text) ?? TryDayRange(text) ?? TryDayMonth(text) ?? TryMonthDay(text);
        if (date is not null)
            return new ParsedDateText(date.Value.d, date.Value.m, date.Value.y, ParseWeekday(text), ParseTime(text));

        // No month anywhere: an ordinal day ("16th") is accepted; Resolve() picks the month.
        var wo = OrdinalDay.Match(text);
        if (wo.Success && int.Parse(wo.Groups["d"].Value, CultureInfo.InvariantCulture) is >= 1 and <= 31 and var day)
            return new ParsedDateText(day, null, null, ParseWeekday(text), ParseTime(text));
        return null;
    }

    /// <summary>Resolves a parsed date to a calendar date. A missing month takes the current month (or the next, if already past). A missing year takes the next date on or after <paramref name="reference"/> (matching the weekday if one was given).</summary>
    public static DateOnly? Resolve(ParsedDateText p, DateOnly reference)
    {
        if (p.Month is null)
        {
            // No month given: the current month if the date is not in the past, otherwise the next month that has that day.
            // If a weekday was given too, keep going until the day falls on that weekday ("Friday 15th" on 10 Dec is 15 Jan).
            var first = new DateOnly(reference.Year, reference.Month, 1);
            for (var i = 0; i < 24; i++)
            {
                var m = first.AddMonths(i);
                if (!IsValid(m.Year, m.Month, p.Day)) continue;
                var d = new DateOnly(m.Year, m.Month, p.Day);
                if (d >= reference && (p.Weekday is not { } wd || d.DayOfWeek == wd)) return d;
            }
            return null;
        }

        var month = p.Month.Value;
        if (p.Year is { } year)
            return IsValid(year, month, p.Day) ? new DateOnly(year, month, p.Day) : null;

        for (var y = reference.Year; y <= reference.Year + 8; y++)
        {
            if (!IsValid(y, month, p.Day)) continue;
            var d = new DateOnly(y, month, p.Day);
            if (d < reference) continue;
            if (p.Weekday is { } w && d.DayOfWeek != w) continue;
            return d;
        }
        return null;
    }

    private static (int, int, int?)? TryIso(string t)
    {
        var m = Iso.Match(t);
        if (!m.Success) return null;
        var y = int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture);
        var mo = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
        var d = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
        return IsValid(y, mo, d) ? (d, mo, y) : null;
    }

    private static (int, int, int?)? TryNumeric(string t)
    {
        foreach (Match m in Numeric.Matches(t))
        {
            var a = int.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
            var b = int.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture);
            var ys = m.Groups["y"].Value;
            var y = int.Parse(ys, CultureInfo.InvariantCulture);
            if (ys.Length == 2) y += 2000;
            var (day, month) = b > 12 && a <= 12 ? (b, a) : (a, b);   // dd/mm unless only mm/dd is possible
            if (IsValid(y, month, day)) return (day, month, y);
        }
        return null;
    }

    private static (int, int, int?)? TryDayRange(string t)
    {
        foreach (Match m in DayRange.Matches(t))
        {
            var r = FromNamed(m);
            if (r is not null) return r;
        }
        return null;
    }

    private static (int, int, int?)? TryDayMonth(string t)
    {
        foreach (Match m in DayMonth.Matches(t))
        {
            var r = FromNamed(m);
            if (r is not null) return r;
        }
        return null;
    }

    private static (int, int, int?)? TryMonthDay(string t)
    {
        foreach (Match m in MonthDay.Matches(t))
        {
            var r = FromNamed(m);
            if (r is not null) return r;
        }
        return null;
    }

    private static (int, int, int?)? FromNamed(Match m)
    {
        var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
        var month = MonthNumber(m.Groups["mon"].Value);
        int? year = m.Groups["y"].Success ? int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture) : null;
        if (month is null || day < 1 || day > 31) return null;
        if (year is { } y ? !IsValid(y, month.Value, day) : day > DateTime.DaysInMonth(2024, month.Value)) return null;
        return (day, month.Value, year);
    }

    private static int? MonthNumber(string s) => s.ToLowerInvariant()[..3] switch
    {
        "jan" => 1, "feb" => 2, "mar" => 3, "apr" => 4, "may" => 5, "jun" => 6,
        "jul" => 7, "aug" => 8, "sep" => 9, "oct" => 10, "nov" => 11, "dec" => 12, _ => null
    };

    private static DayOfWeek? ParseWeekday(string t)
    {
        var m = Weekday.Match(t);
        if (!m.Success) return null;
        return m.Groups["w"].Value.ToLowerInvariant()[..3] switch
        {
            "mon" => DayOfWeek.Monday, "tue" => DayOfWeek.Tuesday, "wed" => DayOfWeek.Wednesday,
            "thu" => DayOfWeek.Thursday, "fri" => DayOfWeek.Friday, "sat" => DayOfWeek.Saturday,
            "sun" => DayOfWeek.Sunday, _ => null
        };
    }

    private static TimeOnly? ParseTime(string t)
    {
        var m = TimeAmPm.Match(t);
        if (m.Success)
        {
            var h = int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture);
            var min = m.Groups["m"].Success ? int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture) : 0;
            if (h is < 1 or > 12 || min > 59) return null;
            var pm = m.Groups["ap"].Value.Equals("pm", StringComparison.OrdinalIgnoreCase);
            return new TimeOnly(h % 12 + (pm ? 12 : 0), min);
        }
        m = Time24.Match(t);
        return m.Success
            ? new TimeOnly(int.Parse(m.Groups["h"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture))
            : null;
    }

    private static bool IsValid(int year, int month, int day) =>
        year is >= 1 and <= 9999 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month);
}
