using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace MailReminder.Core;

public sealed class ItemValidator(
    IOptions<ValidationRulesOptions> rules,
    IOptions<OllamaOptions> ollama,
    IOptions<WorkerOptions> worker,
    TimeProvider clock) : IItemValidator
{
    public const int TitleMax = 120, LocationMax = 200, CounterpartyMax = 80, ReferenceMax = 60;

    private const string DateFormat = "yyyy-MM-dd";
    private const string DateTimeFormat = "yyyy-MM-dd'T'HH:mm";

    private readonly ValidationRulesOptions _r = rules.Value;
    private readonly OllamaOptions _o = ollama.Value;
    private readonly TimeZoneInfo _tz = TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone);

    public ValidationOutcome Validate(ExtractedItem item, MailItem source)
    {
        var reasons = new List<string>();
        var rejected = false;
        var review = false;
        void Reject(string code) { reasons.Add(code); rejected = true; }
        void Review(string code) { reasons.Add(code); review = true; }

        // SHAPE
        var title = TextSanitiser.Clean(item.Title, TitleMax);
        var counterparty = TextSanitiser.Clean(item.Counterparty, CounterpartyMax);
        var shapeOk = title.Length > 0 && counterparty.Length > 0
            && Enum.IsDefined(item.Kind)
            && item.Confidence is >= 0 and <= 1   // NaN fails both comparisons
            && (item.Amount is null || item.Amount > 0);
        DateOnly? due = null;
        DateTime? start = null, end = null;
        if (item.Kind == ItemKind.Bill)
        {
            due = ParseDate(item.DueDate);
            shapeOk &= due is not null && string.IsNullOrWhiteSpace(item.Start);
        }
        else
        {
            start = ParseDateTime(item.Start);
            shapeOk &= start is not null && string.IsNullOrWhiteSpace(item.DueDate);
            if (!string.IsNullOrWhiteSpace(item.End))
            {
                end = ParseDateTime(item.End);
                shapeOk &= end is not null && start is not null && end > start;
            }
            // All-day events must sit on midnight boundaries or Graph rejects them.
            if (item.AllDay) shapeOk &= start?.TimeOfDay == TimeSpan.Zero && (end is null || end.Value.TimeOfDay == TimeSpan.Zero);
        }
        if (!shapeOk)
            return new ValidationOutcome(ValidationStatus.Rejected, [ReasonCodes.Shape], null);

        var date = due ?? DateOnly.FromDateTime(start!.Value);
        var (text, truncated) = SourceText.Build(source, _o.MaxInputChars);

        // DATE_TEXT_MISSING / DATE_TEXT_MISMATCH
        if (!TextNormaliser.ContainsNormalised(text, item.SourceDateText))
            Reject(ReasonCodes.DateTextMissing);
        else
        {
            var parsed = DateTextMatcher.Parse(item.SourceDateText);
            if (parsed is null || parsed.Day != date.Day
                || (parsed.Month is { } m && m != date.Month)
                || (parsed.Year is { } y && y != date.Year)
                || (parsed.Weekday is { } w && w != date.DayOfWeek)
                || (parsed.Month is null && DateTextMatcher.Resolve(parsed, ReceivedDate(source)) != date))
                Review(ReasonCodes.DateTextMismatch);
        }

        // DATE_RANGE
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), _tz).DateTime);
        if (date > today.AddMonths(_r.MaxMonthsAhead)) Reject(ReasonCodes.DateRange);
        else if (date < today.AddDays(-_r.MaxDaysInPast)) Review(ReasonCodes.DateRange);

        // AMOUNT_MISSING / REF_MISSING
        if (item.Amount is { } amount && !AmountAppears(text, amount)) Review(ReasonCodes.AmountMissing);
        if (!string.IsNullOrWhiteSpace(item.Reference) && !ReferenceAppears(text, item.Reference)) Review(ReasonCodes.RefMissing);

        // SENDER_AUTH_FAILED: the receiving server says the sender is not who the From line claims. Keep the event off the main
        // category so a person looks at it, and the invite policy never invites for such a sender.
        if (source.SenderAuthenticated == false) Review(ReasonCodes.SenderAuthFailed);

        // ALL_DAY_RANGE: an all-day event spanning more than one day. Calendars store its end as the midnight after the last day,
        // and a model can easily be one day out, so a person checks it. A single day (no end, or an end of the next midnight) is fine.
        if (item.AllDay && item.Kind == ItemKind.Appointment && start is { } s && end is { } e && e.Date > s.Date.AddDays(1))
            Review(ReasonCodes.AllDayRange);

        // TRUNCATED
        if (truncated) Review(ReasonCodes.Truncated);

        // LOW_CONFIDENCE / MID_CONFIDENCE
        if (item.Confidence < _r.RejectBelowConfidence) Reject(ReasonCodes.LowConfidence);
        else if (item.Confidence < _r.ReviewBelowConfidence) Review(ReasonCodes.MidConfidence);

        if (rejected) return new ValidationOutcome(ValidationStatus.Rejected, reasons, null);

        // SANITISE (never fails)
        var status = review ? ValidationStatus.Review : ValidationStatus.Accepted;
        var location = TextSanitiser.Clean(item.Location, LocationMax);
        var reference = TextSanitiser.Clean(item.Reference, ReferenceMax);
        var validated = new ValidatedItem(
            item.Kind, title, counterparty,
            due, start, end, item.AllDay,
            location.Length > 0 ? location : null, item.Amount, reference.Length > 0 ? reference : null,
            item.InviteSpouse, item.InviteEvidence, status, reasons);
        return new ValidationOutcome(status, reasons, validated);
    }

    private DateOnly ReceivedDate(MailItem source) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(source.ReceivedAt, _tz).DateTime);

    private static DateOnly? ParseDate(string? s) =>
        DateOnly.TryParseExact(s, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static DateTime? ParseDateTime(string? s) =>
        DateTime.TryParseExact(s, DateTimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    internal static bool AmountAppears(string text, decimal amount)
    {
        var forms = new List<string> { amount.ToString("0.00", CultureInfo.InvariantCulture), amount.ToString("N2", CultureInfo.InvariantCulture) };
        if (amount == decimal.Truncate(amount))
        {
            forms.Add(amount.ToString("0", CultureInfo.InvariantCulture));
            forms.Add(amount.ToString("N0", CultureInfo.InvariantCulture));
        }
        return forms.Distinct().Any(f => Regex.IsMatch(text, @"(?<![\d.,])" + Regex.Escape(f) + @"(?!\d|[.,]\d)"));
    }

    internal static bool ReferenceAppears(string text, string reference)
    {
        static string Squash(string s) => Regex.Replace(s, @"\s+", "");
        var r = Squash(reference);
        return r.Length > 0 && Squash(text).Contains(r, StringComparison.OrdinalIgnoreCase);
    }
}
