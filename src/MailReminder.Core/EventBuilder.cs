using System.Globalization;
using Microsoft.Extensions.Options;

namespace MailReminder.Core;

public sealed class EventBuilder(
    IOptions<CalendarOptions> calendar,
    IOptions<WorkerOptions> worker,
    IOptions<InviteesOptions> invitees,
    TimeProvider clock)
{
    public const string WorkBody = "Personal appointment, created automatically";

    private readonly CalendarOptions _c = calendar.Value;
    private readonly string _tzId = worker.Value.TimeZone;
    private readonly TimeZoneInfo _tz = TimeZoneInfo.FindSystemTimeZoneById(worker.Value.TimeZone);
    private readonly InviteesOptions _i = invitees.Value;

    public ReminderEvent Build(ValidatedItem item, MailItem source, InviteDecision invites)
    {
        // Review items go on the owner's calendar only.
        var accepted = item.Status == ValidationStatus.Accepted;
        var attendees = accepted ? invites.Attendees : [];
        var suggest = accepted && invites.SuggestSpouse;
        var categories = new[] { accepted ? _c.Category : _c.ReviewCategory };
        var key = DedupeKey.Compute(item);

        DateTime start, end;
        int reminder;
        var reminderOn = true;
        EventShowAs showAs;
        if (item.Kind == ItemKind.Bill)
        {
            start = item.DueDate!.Value.ToDateTime(TimeOnly.MinValue);
            end = start.AddDays(1);
            reminder = BillReminderMinutes(item.DueDate.Value);
            showAs = EventShowAs.Free;
        }
        else
        {
            start = item.Start!.Value;
            end = item.End ?? (item.AllDay ? start.AddDays(1) : start.AddMinutes(_c.DefaultAppointmentMinutes));
            (reminder, reminderOn) = AppointmentReminder(start);
            showAs = EventShowAs.Busy;
        }

        var body = attendees.Any(a => a.Role == InviteRole.Work)
            ? WorkBody   // the work attendee can read the whole event: the body is only the fixed line (title, time and location are carried by design)
            : BuildBody(item, source, suggest);

        return new ReminderEvent(key, item.Kind, item.Title, start, end,
            item.Kind == ItemKind.Bill || item.AllDay, _tzId, showAs, reminder,
            categories, body, item.Location, attendees, reminderOn);
    }

    /// <summary>
    /// The first reminder lead time (one week, then one day, then one hour, by default) that still lies in the future. If even the shortest
    /// has passed but the appointment has not started, the reminder is at the start. After the start there is no reminder at all.
    /// The clock is read once, when the event is built, so an event written later is not touched.
    /// </summary>
    private (int Minutes, bool On) AppointmentReminder(DateTime start)
    {
        var now = TimeZoneInfo.ConvertTime(clock.GetUtcNow(), _tz).DateTime;   // start is local wall-clock time
        foreach (var minutes in _c.AppointmentLeadTimes())
            if (start.AddMinutes(-minutes) > now) return (minutes, true);
        return start > now ? (0, true) : (0, false);
    }

    /// <summary>
    /// Minutes before local midnight on the due date at which the reminder fires: BillReminderTime,
    /// BillReminderDaysBefore days earlier. Computed on real elapsed time so daylight saving changes are exact.
    /// </summary>
    public int BillReminderMinutes(DateOnly due)
    {
        var startLocal = due.ToDateTime(TimeOnly.MinValue);
        var reminderLocal = due.AddDays(-_c.BillReminderDaysBefore).ToDateTime(_c.GetBillReminderTimeOfDay());
        return (int)(ToUtc(startLocal) - ToUtc(reminderLocal)).TotalMinutes;
    }

    private DateTime ToUtc(DateTime local)
    {
        if (_tz.IsInvalidTime(local)) local = local.AddHours(1);   // skipped by a spring-forward gap
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), _tz);
    }

    private string BuildBody(ValidatedItem item, MailItem source, bool suggestSpouse)
    {
        var lines = new List<string> { $"Counterparty: {item.Counterparty}" };
        if (item.Kind == ItemKind.Bill)
        {
            if (item.Amount is { } a) lines.Add($"Amount: ${a.ToString("N2", CultureInfo.InvariantCulture)}");
            if (item.Reference is { } r) lines.Add($"Reference: {r}");
        }
        else if (item.Location is { } l) lines.Add($"Location: {l}");

        lines.Add($"Sender domain: {SenderDomain(source.FromAddress)}");
        var received = TimeZoneInfo.ConvertTime(source.ReceivedAt, _tz);
        lines.Add($"Received: {received.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture)}");
        if (suggestSpouse) lines.Add($"Suggested: invite {_i.Spouse.Aliases.FirstOrDefault() ?? "partner"}");
        return string.Join('\n', lines);
    }

    private static string SenderDomain(string address)
    {
        var at = address.LastIndexOf('@');
        var domain = at >= 0 ? new string(address[(at + 1)..].ToLowerInvariant().Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-').ToArray()) : "";
        return domain.Length > 0 ? domain : "unknown";
    }
}
