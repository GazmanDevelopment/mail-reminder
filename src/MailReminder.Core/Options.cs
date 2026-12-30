using System.ComponentModel.DataAnnotations;
using System.Net.Mail;

namespace MailReminder.Core;

internal static class OptionRules
{
    public static ValidationResult Error(string member, string message) => new(message, [member]);

    public static bool IsValidTimeZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        try { TimeZoneInfo.FindSystemTimeZoneById(id); return true; }
        catch (TimeZoneNotFoundException) { return false; }
        catch (InvalidTimeZoneException) { return false; }
    }

    public static bool IsValidEmail(string? s) =>
        !string.IsNullOrWhiteSpace(s) && MailAddress.TryCreate(s, out var a) && a.Address == s.Trim();
}

public sealed class WorkerOptions : IValidatableObject
{
    public const string SectionName = "Worker";
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(10);
    public bool DryRun { get; set; } = true;
    public string TimeZone { get; set; } = "Australia/Sydney";
    public int BackfillDays { get; set; } = 14;
    public int MaxMessagesPerCycle { get; set; } = 200;
    public string HeartbeatPath { get; set; } = "/data/heartbeat";

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (PollInterval <= TimeSpan.Zero) yield return OptionRules.Error(nameof(PollInterval), "PollInterval must be positive.");
        if (!OptionRules.IsValidTimeZone(TimeZone)) yield return OptionRules.Error(nameof(TimeZone), $"Unknown time zone '{TimeZone}'.");
        if (BackfillDays < 1) yield return OptionRules.Error(nameof(BackfillDays), "BackfillDays must be at least 1.");
        if (MaxMessagesPerCycle < 1) yield return OptionRules.Error(nameof(MaxMessagesPerCycle), "MaxMessagesPerCycle must be at least 1.");
        if (string.IsNullOrWhiteSpace(HeartbeatPath)) yield return OptionRules.Error(nameof(HeartbeatPath), "HeartbeatPath is required.");
    }
}

public sealed class OllamaOptions : IValidatableObject
{
    public const string SectionName = "Ollama";
    public string BaseUrl { get; set; } = "";
    public string Model { get; set; } = "";
    public string KeepAlive { get; set; } = "30m";
    public TimeSpan LoadTimeout { get; set; } = TimeSpan.FromMinutes(5);
    public bool Think { get; set; }
    public int NumCtx { get; set; } = 8192;
    public double Temperature { get; set; }
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(2);
    public int MaxInputChars { get; set; } = 24000;
    /// <summary>
    /// Off by default. When on, a cycle that has mail for the model first asks Ollama what is loaded (<c>/api/ps</c>). If another model is
    /// loaded and ours is not, the cycle waits (mail stays pending) so it does not push that model out. Meant for an Ollama server that
    /// other apps share. If your GPU can hold both models, leave it off.
    /// </summary>
    public bool YieldToOtherModels { get; set; }

    /// <summary>
    /// With <see cref="YieldToOtherModels"/> on: how many cycles in a row to wait before loading our model anyway, so a model that is
    /// always loaded cannot hold mail back forever. 0 means never load while another model is loaded.
    /// </summary>
    public int YieldMaxCycles { get; set; } = 6;

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            yield return OptionRules.Error(nameof(BaseUrl), "BaseUrl must be an absolute http(s) URL.");
        if (string.IsNullOrWhiteSpace(Model)) yield return OptionRules.Error(nameof(Model), "Model is required.");
        if (Think) yield return OptionRules.Error(nameof(Think), "Think must be false: the extractor sends think=false and rejects any thinking content.");
        if (string.IsNullOrWhiteSpace(KeepAlive)) yield return OptionRules.Error(nameof(KeepAlive), "KeepAlive is required.");
        if (LoadTimeout <= TimeSpan.Zero) yield return OptionRules.Error(nameof(LoadTimeout), "LoadTimeout must be positive.");
        if (Timeout <= TimeSpan.Zero) yield return OptionRules.Error(nameof(Timeout), "Timeout must be positive.");
        if (NumCtx < 1024) yield return OptionRules.Error(nameof(NumCtx), "NumCtx must be at least 1024.");
        if (MaxInputChars < 1) yield return OptionRules.Error(nameof(MaxInputChars), "MaxInputChars must be positive.");
        if (YieldMaxCycles is < 0 or > 1000) yield return OptionRules.Error(nameof(YieldMaxCycles), "YieldMaxCycles must be 0 (never load anyway) to 1000.");
        // Ollama silently drops the start of an over-long prompt, which would lose the instructions.
        if (NumCtx >= 1024 && MaxInputChars > NumCtx * 3L)
            yield return OptionRules.Error(nameof(MaxInputChars), $"MaxInputChars ({MaxInputChars}) may not fit in NumCtx ({NumCtx}): keep it at or below NumCtx x 3.");
    }
}

public sealed class MicrosoftAccountOptions
{
    public string Id { get; set; } = "";
    public string ClientId { get; set; } = "";
    /// <summary>
    /// Blank: a personal Microsoft account (outlook.com, hotmail.com, live.com). Set it to your Entra tenant id
    /// (a GUID) to sign in with a work or school style account from that tenant, such as a Microsoft 365 mailbox.
    /// </summary>
    public string TenantId { get; set; } = "";
    /// <summary>Well-known names (Inbox, Archive, ...), Graph folder ids, or a path of display names such as "Inbox\Receipts".</summary>
    public List<string> Folders { get; set; } = [];

    /// <summary>
    /// Optional. If set, the topmost Authentication-Results header only counts when it names this authentication server first
    /// (for example "hotmail.com" on an outlook.com mailbox). Leave it blank for Microsoft 365, whose header has no server name.
    /// </summary>
    public string TrustedAuthservId { get; set; } = "";

    public const string ConsumersAuthority = "https://login.microsoftonline.com/consumers";

    public string Authority => string.IsNullOrWhiteSpace(TenantId) ? ConsumersAuthority : $"https://login.microsoftonline.com/{Guid.Parse(TenantId.Trim()):D}";
}

public sealed class GmailAccountOptions
{
    public string Id { get; set; } = "";
    public string Address { get; set; } = "";
    public string Mode { get; set; } = "Api";   // Api | Imap
    public List<string> Labels { get; set; } = [];
    public List<string> Folders { get; set; } = [];
}

public sealed class AccountsOptions : IValidatableObject
{
    public const string SectionName = "Accounts";
    public List<MicrosoftAccountOptions> Microsoft { get; set; } = [];
    public List<GmailAccountOptions> Gmail { get; set; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        var ids = Microsoft.Select(a => a.Id).Concat(Gmail.Select(a => a.Id)).ToList();
        if (ids.Any(string.IsNullOrWhiteSpace)) yield return OptionRules.Error(nameof(AccountsOptions), "Every account needs an Id.");
        if (ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count) yield return OptionRules.Error(nameof(AccountsOptions), "Account Ids must be unique.");
        foreach (var id in ids.Where(i => !string.IsNullOrWhiteSpace(i)))
            if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"^[A-Za-z0-9._-]{1,64}\z") || id.StartsWith('.'))
                yield return OptionRules.Error(nameof(AccountsOptions), $"Account Id '{id}' may only use letters, digits, '.', '_' and '-' (it becomes part of a file name).");
        foreach (var m in Microsoft)
        {
            if (!Guid.TryParse(m.ClientId, out _))
                yield return OptionRules.Error(nameof(Microsoft), $"Microsoft account '{m.Id}' needs a ClientId (the Entra application GUID).");
            if (!string.IsNullOrWhiteSpace(m.TenantId) && !Guid.TryParse(m.TenantId, out _))
                yield return OptionRules.Error(nameof(Microsoft), $"Microsoft account '{m.Id}' has a TenantId that is not a GUID. Leave it blank for a personal Microsoft account.");
        }
        foreach (var g in Gmail)
        {
            if (!g.Mode.Equals("Api", StringComparison.OrdinalIgnoreCase) && !g.Mode.Equals("Imap", StringComparison.OrdinalIgnoreCase))
                yield return OptionRules.Error(nameof(Gmail), $"Gmail account '{g.Id}' has unknown Mode '{g.Mode}'.");
            if (!OptionRules.IsValidEmail(g.Address))
                yield return OptionRules.Error(nameof(Gmail), $"Gmail account '{g.Id}' needs its full Address (for example you@gmail.com).");
            if (g.Labels.Concat(g.Folders).Any(string.IsNullOrWhiteSpace))
                yield return OptionRules.Error(nameof(Gmail), $"Gmail account '{g.Id}' has a blank label or folder name.");
        }
    }

}

public sealed class CalendarOptions : IValidatableObject
{
    public const string SectionName = "Calendar";
    public string AccountId { get; set; } = "";
    public string Category { get; set; } = "Auto-Reminder";
    public string ReviewCategory { get; set; } = "Auto-Reminder: Review";
    public int BillReminderDaysBefore { get; set; } = 2;
    public string BillReminderTime { get; set; } = "09:00";
    /// <summary>How long before an appointment starts its reminder fires. Default 10080 = 1 week. Bills use BillReminderDaysBefore instead.</summary>
    public int AppointmentReminderMinutes { get; set; } = 10080;
    /// <summary>Microsoft documents no upper limit, so this is our own sanity cap (4 weeks): a typo fails at start-up, not at the first calendar write.</summary>
    public const int MaxAppointmentReminderMinutes = 40320;
    /// <summary>
    /// Shorter reminders to fall back on when an appointment is closer than <see cref="AppointmentReminderMinutes"/>: the first one
    /// that still lies in the future is used. Not set means 1440 (1 day) then 60 (1 hour). Entries not shorter than the main reminder are ignored.
    /// </summary>
    // Left null and defaulted in code, not in the shipped appsettings.json: lists from two settings files are merged entry by entry,
    // so a default written in the shipped file would be blended with the list in the owner's file instead of replaced by it.
    public List<int>? ShortNoticeReminderMinutes { get; set; }
    public static readonly int[] DefaultShortNoticeReminderMinutes = [1440, 60];

    /// <summary>Reminder lead times in the order they are tried: the main one, then the shorter ones, longest first.</summary>
    public IReadOnlyList<int> AppointmentLeadTimes() =>
        [AppointmentReminderMinutes, .. (ShortNoticeReminderMinutes ?? [.. DefaultShortNoticeReminderMinutes])
            .Where(m => m >= 0 && m < AppointmentReminderMinutes).Distinct().OrderByDescending(m => m)];
    /// <summary>How long an appointment lasts when the email gives a start time but no end time. All-day items are unaffected.</summary>
    public int DefaultAppointmentMinutes { get; set; } = 30;
    /// <summary>
    /// Two appointments for what looks like the same provider count as one when their start times are this many minutes apart or less
    /// (a booking and its confirmation). Kept small on purpose: back-to-back slots for two people must stay separate. 0 means only the very same
    /// minute. Names are compared loosely, times strictly.
    /// </summary>
    public int DuplicateWindowMinutes { get; set; } = 10;
    public const int MaxDuplicateWindowMinutes = 240;
    /// <summary>
    /// Before writing an appointment, look in the owner's calendar for an event at about that time whose subject mentions the same name
    /// (one added by hand, or by another tool) and skip the write if there is one. Only when calendar writes are on.
    /// </summary>
    public bool CheckCalendarForDuplicates { get; set; } = true;
    public const int MaxDefaultAppointmentMinutes = 1440;

    // A method, not a property: DataAnnotations reads every property and this throws on bad config.
    public TimeOnly GetBillReminderTimeOfDay() => TimeOnly.ParseExact(BillReminderTime, "HH:mm");

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (string.IsNullOrWhiteSpace(AccountId)) yield return OptionRules.Error(nameof(AccountId), "AccountId is required.");
        if (string.IsNullOrWhiteSpace(Category)) yield return OptionRules.Error(nameof(Category), "Category is required.");
        if (string.IsNullOrWhiteSpace(ReviewCategory)) yield return OptionRules.Error(nameof(ReviewCategory), "ReviewCategory is required.");
        if (BillReminderDaysBefore < 1) yield return OptionRules.Error(nameof(BillReminderDaysBefore), "BillReminderDaysBefore must be at least 1 so the reminder precedes the due date.");
        if (!TimeOnly.TryParseExact(BillReminderTime, "HH:mm", out _)) yield return OptionRules.Error(nameof(BillReminderTime), "BillReminderTime must be HH:mm.");
        if (AppointmentReminderMinutes is < 0 or > MaxAppointmentReminderMinutes) yield return OptionRules.Error(nameof(AppointmentReminderMinutes), $"AppointmentReminderMinutes must be between 0 and {MaxAppointmentReminderMinutes} (4 weeks). 10080 is one week.");
        foreach (var m in ShortNoticeReminderMinutes ?? [])
            if (m is < 0 or > MaxAppointmentReminderMinutes) yield return OptionRules.Error(nameof(ShortNoticeReminderMinutes), $"Every ShortNoticeReminderMinutes entry must be between 0 and {MaxAppointmentReminderMinutes}.");
        if (DuplicateWindowMinutes is < 0 or > MaxDuplicateWindowMinutes) yield return OptionRules.Error(nameof(DuplicateWindowMinutes), $"DuplicateWindowMinutes must be between 0 and {MaxDuplicateWindowMinutes}.");
        if (DefaultAppointmentMinutes is < 1 or > MaxDefaultAppointmentMinutes) yield return OptionRules.Error(nameof(DefaultAppointmentMinutes), $"DefaultAppointmentMinutes must be between 1 and {MaxDefaultAppointmentMinutes}.");
    }
}

public sealed class FiltersOptions
{
    public const string SectionName = "Filters";
    public List<string> OwnAddresses { get; set; } = [];
    public List<string> IgnoreSenders { get; set; } = [];
    public List<string> BillSenders { get; set; } = [];
    public List<string> AppointmentSenders { get; set; } = [];
    public List<string> Keywords { get; set; } = [];
}

/// <summary>Bound to the "Validation" config section.</summary>
public sealed class ValidationRulesOptions : IValidatableObject
{
    public const string SectionName = "Validation";
    public double ReviewBelowConfidence { get; set; } = 0.7;
    public double RejectBelowConfidence { get; set; } = 0.4;
    public int MaxDaysInPast { get; set; } = 7;
    public int MaxMonthsAhead { get; set; } = 18;

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (RejectBelowConfidence < 0 || ReviewBelowConfidence > 1 || RejectBelowConfidence > ReviewBelowConfidence)
            yield return OptionRules.Error(nameof(RejectBelowConfidence), "Confidence thresholds must satisfy 0 <= RejectBelowConfidence <= ReviewBelowConfidence <= 1.");
        if (MaxDaysInPast < 0) yield return OptionRules.Error(nameof(MaxDaysInPast), "MaxDaysInPast cannot be negative.");
        if (MaxMonthsAhead < 1) yield return OptionRules.Error(nameof(MaxMonthsAhead), "MaxMonthsAhead must be at least 1.");
    }
}

public sealed class SpouseInviteeOptions
{
    /// <summary>Off by default. While off, invites are still worked out and recorded for review, but never added to an event.</summary>
    public bool Enabled { get; set; }
    public string Email { get; set; } = "";
    public List<string> Aliases { get; set; } = [];
    public List<string> AllowedKinds { get; set; } = [];
    public bool TrustedSendersOnly { get; set; } = true;
    public bool ResponseRequested { get; set; } = true;

    /// <summary>
    /// Senders ("@domain" or a full address) whose Accepted items always invite the spouse, whatever the email says.
    /// For bills you both need to see, such as a joint card or the car registration. Still limited to AllowedKinds.
    /// </summary>
    public List<string> AlwaysInviteSenders { get; set; } = [];
}

public sealed class WorkingHoursOptions
{
    public List<string> Days { get; set; } = [];
    public string Start { get; set; } = "08:00";
    public string End { get; set; } = "17:30";

    public TimeOnly StartTime => TimeOnly.ParseExact(Start, "HH:mm");
    public TimeOnly EndTime => TimeOnly.ParseExact(End, "HH:mm");

    public IReadOnlySet<DayOfWeek> DaySet => Days.Select(ParseDay).ToHashSet();

    internal static DayOfWeek? TryParseDay(string s) => s.Trim().ToLowerInvariant() switch
    {
        "mon" => DayOfWeek.Monday, "tue" => DayOfWeek.Tuesday, "wed" => DayOfWeek.Wednesday,
        "thu" => DayOfWeek.Thursday, "fri" => DayOfWeek.Friday, "sat" => DayOfWeek.Saturday,
        "sun" => DayOfWeek.Sunday, _ => null
    };

    private static DayOfWeek ParseDay(string s) => TryParseDay(s) ?? throw new FormatException($"Unknown day '{s}'.");
}

public sealed class WorkInviteeOptions
{
    /// <summary>Off by default. Turn this on first, then spouse invites a week later.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// When true (the default) the sender must be in <c>Invitees.TrustedSenders</c> for the work account to be invited. Without this,
    /// anyone who can email you could put an event, with a title they chose, on your employer's calendar.
    /// </summary>
    public bool TrustedSendersOnly { get; set; } = true;
    public string Email { get; set; } = "";
    public List<string> AllowedKinds { get; set; } = [];
    public WorkingHoursOptions WorkingHours { get; set; } = new();
    public bool ResponseRequested { get; set; }
}

public sealed class InviteesOptions : IValidatableObject
{
    public const string SectionName = "Invitees";
    /// <summary>
    /// When true (the default) an invite needs the sender's DMARC result to be a pass. Mail whose result is unknown gets, at most, a
    /// "Suggested: invite ..." note. A failed result never earns anything. Turning this off only lets unknown results through.
    /// </summary>
    public bool RequireAuthenticatedSender { get; set; } = true;
    public SpouseInviteeOptions Spouse { get; set; } = new();
    public WorkInviteeOptions Work { get; set; } = new();
    public List<string> TrustedSenders { get; set; } = [];

    /// <summary>
    /// Exact sender addresses (never a domain) whose authentication result may be UNKNOWN and still count as verified, for mail you send
    /// to yourself, which usually carries no DMARC result. It never lets through a result that FAILED, and an address here must also be
    /// trusted (in <see cref="TrustedSenders"/> or Spouse.AlwaysInviteSenders), because it removes only the authentication check.
    /// The risk to weigh: an unknown result is also what a forged email from a domain with no DMARC record gets.
    /// </summary>
    public List<string> AuthExemptSenders { get; set; } = [];

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (!string.IsNullOrEmpty(Spouse.Email) && !OptionRules.IsValidEmail(Spouse.Email))
            yield return OptionRules.Error("Spouse.Email", "Spouse.Email is not a valid address.");
        if (!string.IsNullOrEmpty(Work.Email) && !OptionRules.IsValidEmail(Work.Email))
            yield return OptionRules.Error("Work.Email", "Work.Email is not a valid address.");
        if (Spouse.Enabled && !OptionRules.IsValidEmail(Spouse.Email))
            yield return OptionRules.Error("Spouse.Enabled", "Spouse.Enabled needs a valid Spouse.Email.");
        if (Work.Enabled && !OptionRules.IsValidEmail(Work.Email))
            yield return OptionRules.Error("Work.Enabled", "Work.Enabled needs a valid Work.Email.");
        if (Work.Enabled && Work.TrustedSendersOnly && TrustedSenders.Count == 0)
            yield return OptionRules.Error("Work.Enabled", "Work.Enabled with Work.TrustedSendersOnly needs at least one entry in Invitees.TrustedSenders, or no work invite can ever happen. Add the senders (for example your dentist's domain) or set Work.TrustedSendersOnly to false.");
        if (!Spouse.TrustedSendersOnly)
            yield return OptionRules.Error("Spouse.TrustedSendersOnly", "Spouse.TrustedSendersOnly must be true: the text route always requires a trusted sender. (AlwaysInviteSenders is a separate, explicit list.)");
        foreach (var k in Spouse.AllowedKinds.Concat(Work.AllowedKinds))
            if (!Enum.TryParse<ItemKind>(k, true, out _))
                yield return OptionRules.Error("AllowedKinds", $"Unknown kind '{k}'.");

        if (!string.IsNullOrEmpty(Spouse.Email) && string.Equals(Spouse.Email, Work.Email, StringComparison.OrdinalIgnoreCase))
            yield return OptionRules.Error("Email", "Spouse.Email and Work.Email must differ.");
        foreach (var t in TrustedSenders)
            if (!IsValidTrustedEntry(t))
                yield return OptionRules.Error(nameof(TrustedSenders), $"TrustedSenders entry '{t}' must be '@domain' or a full address.");
        foreach (var t in Spouse.AlwaysInviteSenders)
            if (!IsValidTrustedEntry(t))
                yield return OptionRules.Error("Spouse.AlwaysInviteSenders", $"AlwaysInviteSenders entry '{t}' must be '@domain' or a full address.");
        foreach (var entry in AuthExemptSenders)
        {
            var t = entry ?? "";
            if (!OptionRules.IsValidEmail(t.Trim()))
                yield return OptionRules.Error(nameof(AuthExemptSenders), $"AuthExemptSenders entry '{t}' must be a full email address. A domain is not allowed here: it would let a forged email from anyone on that domain skip the authentication check.");
            else if (!SenderTrust.IsTrusted(t, TrustedSenders) && !SenderTrust.IsTrusted(t, Spouse.AlwaysInviteSenders))
                yield return OptionRules.Error(nameof(AuthExemptSenders), $"AuthExemptSenders entry '{t}' is not trusted. Add it (or its domain) to TrustedSenders, or to Spouse.AlwaysInviteSenders: this list only removes the authentication check.");
        }

        // Working hours only matter once a work address is configured.
        if (string.IsNullOrEmpty(Work.Email)) yield break;
        var wh = Work.WorkingHours;
        if (wh.Days.Count == 0 || wh.Days.Any(d => WorkingHoursOptions.TryParseDay(d) is null))
            yield return OptionRules.Error("Work.WorkingHours.Days", "WorkingHours.Days must list days as Mon..Sun.");
        var startOk = TimeOnly.TryParseExact(wh.Start, "HH:mm", out var s);
        var endOk = TimeOnly.TryParseExact(wh.End, "HH:mm", out var e);
        if (!startOk || !endOk) yield return OptionRules.Error("Work.WorkingHours", "WorkingHours Start and End must be HH:mm.");
        else if (e <= s) yield return OptionRules.Error("Work.WorkingHours", "WorkingHours End must be after Start.");
    }

    private static bool IsValidTrustedEntry(string t)
    {
        t = t.Trim();
        if (t.StartsWith('@')) return t.Length > 3 && t.IndexOf('@', 1) < 0 && t.Contains('.') && !t.Any(char.IsWhiteSpace);
        return OptionRules.IsValidEmail(t);
    }
}

public sealed class AlertsOptions : IValidatableObject
{
    public const string SectionName = "Alerts";
    public string NtfyUrl { get; set; } = "";
    public string Topic { get; set; } = "";

    /// <summary>One summary a day: counts by outcome, review items waiting, accounts that have not polled lately.</summary>
    public bool DigestEnabled { get; set; } = true;
    /// <summary>Local time (Worker.TimeZone, HH:mm) from which the day's digest is sent. It is sent once a day, on the first cycle after this time.</summary>
    public string DigestTime { get; set; } = "07:30";
    /// <summary>An account whose last successful poll is older than this is flagged in the digest.</summary>
    public int StaleAfterMinutes { get; set; } = 60;
    /// <summary>Review items newer than this many days count as waiting for a look.</summary>
    public int ReviewWindowDays { get; set; } = 14;

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (!TimeOnly.TryParseExact(DigestTime, "HH:mm", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _))
            yield return OptionRules.Error(nameof(DigestTime), "DigestTime must be a 24-hour time such as 07:30.");
        if (StaleAfterMinutes < 1) yield return OptionRules.Error(nameof(StaleAfterMinutes), "StaleAfterMinutes must be at least 1.");
        if (ReviewWindowDays < 1) yield return OptionRules.Error(nameof(ReviewWindowDays), "ReviewWindowDays must be at least 1.");
        if (string.IsNullOrWhiteSpace(NtfyUrl)) yield break;   // alerts then go to the log only
        if (!Uri.TryCreate(NtfyUrl, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            yield return OptionRules.Error(nameof(NtfyUrl), "NtfyUrl must be an absolute http(s) URL.");
        if (string.IsNullOrWhiteSpace(Topic)) yield return OptionRules.Error(nameof(Topic), "Topic is required when NtfyUrl is set.");
    }
}

/// <summary>Text from scanned (image-only) PDF attachments, read with the Tesseract command line tool.</summary>
public sealed class OcrOptions : IValidatableObject
{
    public const string SectionName = "Ocr";
    public bool Enabled { get; set; } = true;
    /// <summary>Command names or full paths. Both are installed in the container image. If either is missing the file is treated as having no text.</summary>
    public string TesseractPath { get; set; } = "tesseract";
    public string PdfToPpmPath { get; set; } = "pdftoppm";
    /// <summary>Tesseract language pack, for example "eng".</summary>
    public string Language { get; set; } = "eng";
    /// <summary>The whole job for one file (page images and recognition together).</summary>
    public int TimeoutSeconds { get; set; } = 30;
    public int MaxPages { get; set; } = 5;
    /// <summary>Scanned PDFs read per message. Further ones in the same message are skipped, so one message can hold the poll for at most this many timeouts.</summary>
    public int MaxFilesPerMessage { get; set; } = 3;

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (MaxFilesPerMessage is < 1 or > 20) yield return OptionRules.Error(nameof(MaxFilesPerMessage), "MaxFilesPerMessage must be between 1 and 20.");
        if (string.IsNullOrWhiteSpace(TesseractPath)) yield return OptionRules.Error(nameof(TesseractPath), "TesseractPath is required.");
        if (string.IsNullOrWhiteSpace(PdfToPpmPath)) yield return OptionRules.Error(nameof(PdfToPpmPath), "PdfToPpmPath is required.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(Language ?? "", "^[a-z]{3}(_[A-Za-z]+)?(\\+[a-z]{3}(_[A-Za-z]+)?)*\\z"))
            yield return OptionRules.Error(nameof(Language), "Language must be Tesseract language codes such as eng or eng+fra.");
        if (TimeoutSeconds is < 1 or > 300) yield return OptionRules.Error(nameof(TimeoutSeconds), "TimeoutSeconds must be between 1 and 300.");
        if (MaxPages is < 1 or > 20) yield return OptionRules.Error(nameof(MaxPages), "MaxPages must be between 1 and 20.");
    }
}

/// <summary>
/// A read-only web page listing processed messages and their outcomes, for use on the home network. Off by default.
/// The passphrase is a file in the secrets folder (<see cref="PassphraseSecret"/>), never part of this configuration.
/// </summary>
public sealed class WebOptions : IValidatableObject
{
    public const string SectionName = "Web";
    public const int MinPassphraseLength = 12;

    public bool Enabled { get; set; }
    /// <summary>Address to listen on. In the container leave it as 0.0.0.0 and publish the port from compose.</summary>
    public string ListenAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 8088;
    /// <summary>Name of the file in the secrets folder that holds the passphrase (at least 12 characters).</summary>
    public string PassphraseSecret { get; set; } = "web-passphrase";
    public int PageSize { get; set; } = 50;
    /// <summary>The page opens on the last this-many days.</summary>
    public int DefaultDays { get; set; } = 7;
    public int SessionHours { get; set; } = 12;
    /// <summary>Wrong passphrases in a row before the login is locked.</summary>
    public int MaxFailures { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 5;

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (!Enabled) yield break;
        if (!System.Net.IPAddress.TryParse(ListenAddress, out _)) yield return OptionRules.Error(nameof(ListenAddress), "ListenAddress must be an IP address such as 0.0.0.0.");
        if (Port is < 1 or > 65535) yield return OptionRules.Error(nameof(Port), "Port must be between 1 and 65535.");
        if (!System.Text.RegularExpressions.Regex.IsMatch(PassphraseSecret ?? "", @"^[A-Za-z0-9._-]{1,64}\z") || PassphraseSecret!.StartsWith('.'))
            yield return OptionRules.Error(nameof(PassphraseSecret), "PassphraseSecret must be a plain file name (letters, digits, '.', '_' and '-').");
        if (PageSize is < 10 or > 200) yield return OptionRules.Error(nameof(PageSize), "PageSize must be between 10 and 200.");
        if (DefaultDays is < 1 or > 90) yield return OptionRules.Error(nameof(DefaultDays), "DefaultDays must be between 1 and 90.");
        if (SessionHours is < 1 or > 168) yield return OptionRules.Error(nameof(SessionHours), "SessionHours must be between 1 and 168.");
        if (MaxFailures is < 3 or > 20) yield return OptionRules.Error(nameof(MaxFailures), "MaxFailures must be between 3 and 20.");
        if (LockoutMinutes is < 1 or > 1440) yield return OptionRules.Error(nameof(LockoutMinutes), "LockoutMinutes must be between 1 and 1440.");
    }
}

public sealed class RetentionOptions : IValidatableObject
{
    public const string SectionName = "Retention";
    public int ExtractionDays { get; set; } = 90;
    public int MessageLogDays { get; set; } = 365;
    /// <summary>
    /// How long the subject and sender of a processed message are kept, counted from when it was processed. After that they are blanked
    /// (the row stays as the "already processed" marker until MessageLogDays), and the web page only lists this many days.
    /// </summary>
    public int MessageDetailDays { get; set; } = 30;

    /// <summary>The details live on the message row, so they can never outlast it: <see cref="MessageDetailDays"/> capped at <see cref="MessageLogDays"/>.</summary>
    public int GetEffectiveMessageDetailDays() => Math.Min(MessageDetailDays, MessageLogDays);

    public IEnumerable<ValidationResult> Validate(ValidationContext context)
    {
        if (ExtractionDays < 1) yield return OptionRules.Error(nameof(ExtractionDays), "ExtractionDays must be at least 1.");
        if (MessageLogDays < 1) yield return OptionRules.Error(nameof(MessageLogDays), "MessageLogDays must be at least 1.");
        if (MessageDetailDays is < 1 or > 365) yield return OptionRules.Error(nameof(MessageDetailDays), "MessageDetailDays must be between 1 and 365.");
    }
}
