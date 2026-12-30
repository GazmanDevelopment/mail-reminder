using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MailReminder.Core.Tests;

public sealed class FakeClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}

public static class TestData
{
    /// <summary>2026-12-10 11:00 in Sydney (AEDT, UTC+11).</summary>
    public static readonly DateTimeOffset NowUtc = new(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Synthetic config only: example.com addresses, no real hosts.</summary>
    public const string SampleConfigJson = """
    {
      "Worker": { "PollInterval": "00:10:00", "DryRun": true, "TimeZone": "Australia/Sydney", "BackfillDays": 14, "MaxMessagesPerCycle": 200, "HeartbeatPath": "/data/heartbeat" },
      "Ollama": { "BaseUrl": "http://ollama.example:11434", "Model": "test-model:latest", "KeepAlive": "30m", "LoadTimeout": "00:05:00", "Think": false, "NumCtx": 8192, "Temperature": 0, "Timeout": "00:02:00", "MaxInputChars": 24000, "MaxConcurrency": 1 },
      "Accounts": {
        "Microsoft": [ { "Id": "ms-personal", "ClientId": "00000000-0000-0000-0000-000000000000", "Folders": ["Inbox"] } ],
        "Gmail": [ { "Id": "gmail-1", "Address": "me@example.com", "Mode": "Api", "Labels": ["INBOX"] }, { "Id": "gmail-2", "Address": "other@example.com", "Mode": "Imap", "Folders": ["INBOX"] } ]
      },
      "Calendar": { "AccountId": "ms-personal", "Category": "Auto-Reminder", "ReviewCategory": "Auto-Reminder: Review", "BillReminderDaysBefore": 2, "BillReminderTime": "09:00", "AppointmentReminderMinutes": 10080, "DefaultAppointmentMinutes": 30 },
      "Filters": { "OwnAddresses": ["me@example.com"], "IgnoreSenders": ["@newsletter.example"], "BillSenders": ["@energy.example"], "AppointmentSenders": ["@dentist.example"], "Keywords": ["due date", "invoice", "appointment"] },
      "Validation": { "ReviewBelowConfidence": 0.7, "RejectBelowConfidence": 0.4, "MaxDaysInPast": 7, "MaxMonthsAhead": 18 },
      "Invitees": {
        "Spouse": { "Enabled": true, "Email": "partner@example.com", "Aliases": ["Sam", "partner", "spouse"], "AllowedKinds": ["appointment", "bill"], "TrustedSendersOnly": true, "ResponseRequested": true },
        "Work": { "Enabled": true, "Email": "me@work.example", "AllowedKinds": ["appointment"], "WorkingHours": { "Days": ["Mon", "Tue", "Wed", "Thu", "Fri"], "Start": "08:00", "End": "17:30" }, "ResponseRequested": false },
        "TrustedSenders": ["@dentist.example", "@gpclinic.example"]
      },
      "Alerts": { "NtfyUrl": "https://ntfy.example", "Topic": "mail-reminder" },
      "Retention": { "ExtractionDays": 90, "MessageLogDays": 365, "MessageDetailDays": 30 }
    }
    """;

    public static IConfiguration Config(params (string Key, string? Value)[] overrides)
    {
        var builder = new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(SampleConfigJson)))
            .AddInMemoryCollection(overrides.Select(o => new KeyValuePair<string, string?>(o.Key, o.Value)));
        return builder.Build();
    }

    public static ServiceProvider Provider(params (string Key, string? Value)[] overrides) =>
        new ServiceCollection()
            .AddSingleton<TimeProvider>(new FakeClock(NowUtc))
            .AddMailReminderCore(Config(overrides))
            .BuildServiceProvider();

    public static T Options<T>(params (string Key, string? Value)[] overrides) where T : class =>
        Provider(overrides).GetRequiredService<IOptions<T>>().Value;

    public static ItemValidator Validator(params (string Key, string? Value)[] overrides)
    {
        var p = Provider(overrides);
        return (ItemValidator)p.GetRequiredService<IItemValidator>();
    }

    public static InvitePolicy Policy(params (string Key, string? Value)[] overrides) =>
        (InvitePolicy)Provider(overrides).GetRequiredService<IInvitePolicy>();

    public static EventBuilder Builder(params (string Key, string? Value)[] overrides) =>
        Provider(overrides).GetRequiredService<EventBuilder>();

    /// <summary>An event builder whose clock reads <paramref name="nowUtc"/>.</summary>
    public static EventBuilder BuilderAt(DateTimeOffset nowUtc, params (string Key, string? Value)[] overrides) =>
        new ServiceCollection().AddSingleton<TimeProvider>(new FakeClock(nowUtc)).AddMailReminderCore(Config(overrides))
            .BuildServiceProvider().GetRequiredService<EventBuilder>();

    public const string BillBody = "Your electricity bill. Amount due: $1,234.50. Invoice INV-2027 0042. Please pay by 15/01/2027.";

    public static MailItem Mail(
        string body = BillBody, string subject = "Your bill", string from = "billing@energy.example",
        string? fromName = "Energy Co", DateTimeOffset? received = null, params AttachmentText[] attachments) =>
        new("acct", "test", "msg-1", received ?? new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero),
            from, fromName, subject, body, attachments, false, SenderAuthenticated: true);   // a verified sender unless a test says otherwise

    public static ExtractedItem Bill(
        string title = "Energy Co bill due", string counterparty = "Energy Co", string? due = "2027-01-15",
        decimal? amount = 1234.50m, string? reference = "INV-2027 0042", string dateText = "15/01/2027",
        double confidence = 0.95, bool inviteSpouse = false, string? evidence = null) =>
        new(ItemKind.Bill, title, counterparty, due, null, null, false, null, amount, reference,
            dateText, inviteSpouse, evidence, confidence);

    public static ExtractedItem Appointment(
        string title = "Dentist: check-up", string counterparty = "Bright Dental", string? start = "2027-01-15T10:30",
        string? end = null, string? location = "12 Example St", string dateText = "Friday 15 January at 10:30am",
        double confidence = 0.95, bool inviteSpouse = false, string? evidence = null, bool allDay = false) =>
        new(ItemKind.Appointment, title, counterparty, null, start, end, allDay, location, null, null,
            dateText, inviteSpouse, evidence, confidence);

    public const string ApptBody = "Your appointment is booked for Friday 15 January at 10:30am. Please bring your partner Sam.";

    public static ValidatedItem ValidBill(string? reference = "INV-1", decimal? amount = 100m, DateOnly? due = null,
        string counterparty = "Energy Co", ValidationStatus status = ValidationStatus.Accepted) =>
        new(ItemKind.Bill, "Energy bill", counterparty, due ?? new DateOnly(2027, 1, 15), null, null, false, null,
            amount, reference, false, null, status, []);

    public static ValidatedItem ValidAppt(DateTime? start = null, DateTime? end = null, bool inviteSpouse = false,
        string? evidence = null, ValidationStatus status = ValidationStatus.Accepted, bool allDay = false) =>
        new(ItemKind.Appointment, "Dentist: check-up", "Bright Dental", null, start ?? new DateTime(2027, 1, 15, 10, 30, 0),
            end, allDay, "12 Example St", null, null, inviteSpouse, evidence, status, []);
}
