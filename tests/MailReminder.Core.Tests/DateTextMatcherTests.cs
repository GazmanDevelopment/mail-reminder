namespace MailReminder.Core.Tests;

public class DateTextMatcherTests
{
    [Theory]
    [InlineData("15/01/2027", 15, 1, 2027)]
    [InlineData("15/1/27", 15, 1, 2027)]
    [InlineData("15-01-2027", 15, 1, 2027)]
    [InlineData("15.01.2027", 15, 1, 2027)]
    [InlineData("15 January 2027", 15, 1, 2027)]
    [InlineData("15 Jan 2027", 15, 1, 2027)]
    [InlineData("15th of January, 2027", 15, 1, 2027)]
    [InlineData("January 15, 2027", 15, 1, 2027)]
    [InlineData("Jan 15th 2027", 15, 1, 2027)]
    [InlineData("Sept 3 2027", 3, 9, 2027)]
    [InlineData("2027-01-15", 15, 1, 2027)]
    [InlineData("Due: 15/01/2027 (Friday)", 15, 1, 2027)]
    public void Parses_dates_with_a_year(string text, int day, int month, int year)
    {
        var p = DateTextMatcher.Parse(text).ShouldNotBeNull();
        (p.Day, p.Month, p.Year).ShouldBe((day, month, (int?)year));
    }

    [Theory]
    [InlineData("Wednesday 15 January", 15, 1, DayOfWeek.Wednesday)]
    [InlineData("Wed 15th Jan", 15, 1, DayOfWeek.Wednesday)]
    [InlineData("Fri 2 Feb", 2, 2, DayOfWeek.Friday)]
    [InlineData("15 January", 15, 1, null)]
    [InlineData("March 3", 3, 3, null)]
    public void Parses_dates_without_a_year(string text, int day, int month, DayOfWeek? weekday)
    {
        var p = DateTextMatcher.Parse(text).ShouldNotBeNull();
        (p.Day, p.Month, p.Year, p.Weekday).ShouldBe((day, (int?)month, (int?)null, weekday));
    }

    [Theory]
    [InlineData("03/04/2027", 3, 4)]     // dd/mm: 3 April
    [InlineData("01/02/2027", 1, 2)]
    [InlineData("12/12/2027", 12, 12)]
    [InlineData("04/13/2027", 13, 4)]    // only mm/dd is possible
    public void Ambiguous_numeric_dates_use_dd_mm(string text, int day, int month)
    {
        var p = DateTextMatcher.Parse(text).ShouldNotBeNull();
        (p.Day, p.Month).ShouldBe((day, month));
    }

    [Theory]
    [InlineData("18 to 20 January 2027", 18, 1, 2027)]
    [InlineData("18-20 January 2027", 18, 1, 2027)]
    [InlineData("18\u201320 Jan 2027", 18, 1, 2027)]
    [InlineData("18th to 20th of January, 2027", 18, 1, 2027)]
    [InlineData("Camp is 5 until 7 March", 5, 3, null)]
    [InlineData("Monday 18 January 2027 to Wednesday 20 January 2027", 18, 1, 2027)]   // full dates on both sides: the first wins
    public void A_compact_range_takes_its_first_day_as_the_date(string text, int day, int month, int? year)
    {
        var p = DateTextMatcher.Parse(text).ShouldNotBeNull();
        (p.Day, p.Month, p.Year).ShouldBe((day, (int?)month, year));
    }

    [Fact] public void Numeric_dates_are_not_mistaken_for_ranges() => DateTextMatcher.Parse("15-01-2027")!.Day.ShouldBe(15);

    [Theory]
    [InlineData("Wednesday 16th", 16, DayOfWeek.Wednesday)]
    [InlineData("Wed 16th 5pm", 16, DayOfWeek.Wednesday)]
    [InlineData("Wednesday, the 16th", 16, DayOfWeek.Wednesday)]
    [InlineData("see you Friday 2nd at 9", 2, DayOfWeek.Friday)]
    [InlineData("the 16th", 16, null)]
    [InlineData("due 3rd", 3, null)]
    [InlineData("22nd", 22, null)]
    public void Parses_an_ordinal_day_with_no_month(string text, int day, DayOfWeek? weekday)
    {
        var p = DateTextMatcher.Parse(text).ShouldNotBeNull();
        (p.Day, p.Month, p.Year, p.Weekday).ShouldBe((day, (int?)null, (int?)null, weekday));
    }

    [Theory]
    [InlineData("Wednesday 16")]      // no ordinal suffix: could be a time or a count
    [InlineData("16")]
    [InlineData("Wednesday 40th")]
    [InlineData("140th")]
    [InlineData("2nd floor")]
    [InlineData("1st instalment")]
    [InlineData("3rd reminder")]
    public void A_bare_number_or_impossible_day_with_no_month_is_not_a_date(string text) => DateTextMatcher.Parse(text).ShouldBeNull();

    [Fact]
    public void A_full_date_still_wins_over_the_ordinal_only_form() =>
        DateTextMatcher.Parse("Wednesday 16th December 2026")!.Month.ShouldBe(12);

    [Theory]
    [InlineData("Wednesday 16th", "2026-12-10", "2026-12-16")]    // current month, not yet past
    [InlineData("the 10th", "2026-12-10", "2026-12-10")]          // today is not in the past
    [InlineData("the 9th", "2026-12-10", "2027-01-09")]           // already past: next month (and year)
    
    [InlineData("the 31st", "2026-12-10", "2026-12-31")]
    [InlineData("the 30th", "2027-01-31", "2027-03-30")]          // February has no 30th
    [InlineData("Friday 15th", "2026-12-10", "2027-01-15")]       // 15 Dec is a Tuesday: move on to the month where it is a Friday
    [InlineData("Friday 16th", "2026-12-10", "2027-04-16")]
    [InlineData("Tuesday 15th", "2026-12-10", "2026-12-15")]      // the current month fits, so it stays
    public void A_day_with_no_month_takes_the_current_month_unless_it_has_passed(string text, string reference, string expected) =>
        DateTextMatcher.Resolve(DateTextMatcher.Parse(text)!, DateOnly.Parse(reference)).ShouldBe(DateOnly.Parse(expected));

    [Theory]
    [InlineData("Friday 15 January 10:30am", 10, 30)]
    [InlineData("Friday 15 January at 10:30 AM", 10, 30)]
    [InlineData("15 Jan 2pm", 14, 0)]
    [InlineData("15 Jan 12am", 0, 0)]
    [InlineData("15 Jan 12:15pm", 12, 15)]
    [InlineData("15/01/2027 14:45", 14, 45)]
    public void Parses_times_alongside_dates(string text, int hour, int minute) =>
        DateTextMatcher.Parse(text)!.Time.ShouldBe(new TimeOnly(hour, minute));

    [Fact] public void Weekday_name_with_time_is_understood() =>
        DateTextMatcher.Parse("Wednesday 15 January 10:30am").ShouldNotBeNull().Weekday.ShouldBe(DayOfWeek.Wednesday);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("the end of next week")]
    [InlineData("31/02/2027")]
    [InlineData("32/01/2027")]
    [InlineData("15 Smarch 2027")]
    [InlineData("Friday at 10:30am")]
    [InlineData("Jan 2027")]
    public void Returns_null_when_no_valid_date(string? text) => DateTextMatcher.Parse(text).ShouldBeNull();

    [Theory]
    [InlineData("15 Jan", "2026-12-10", "2027-01-15")]
    [InlineData("15 Dec", "2026-12-10", "2026-12-15")]
    [InlineData("5 Dec", "2026-12-10", "2027-12-05")]
    [InlineData("10 Dec", "2026-12-10", "2026-12-10")]
    [InlineData("Friday 15 January", "2026-12-10", "2027-01-15")]
    [InlineData("Wednesday 15 January", "2026-12-10", "2031-01-15")]
    [InlineData("15/01/2027", "2030-01-01", "2027-01-15")]
    [InlineData("29 Feb", "2026-12-10", "2028-02-29")]
    public void Resolve_picks_the_next_matching_date(string text, string reference, string expected) =>
        DateTextMatcher.Resolve(DateTextMatcher.Parse(text)!, DateOnly.Parse(reference)).ShouldBe(DateOnly.Parse(expected));
}
