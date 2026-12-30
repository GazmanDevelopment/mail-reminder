using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Options;

namespace MailReminder.Web;

/// <summary>Where "Open email" goes. Built only from the account's configuration and the message id: fixed hosts, encoded ids.</summary>
public sealed class MailLinks(IOptions<AccountsOptions> accounts)
{
    public string? For(string accountId, string messageId)
    {
        var a = accounts.Value;
        var ms = a.Microsoft.FirstOrDefault(m => string.Equals(m.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (ms is not null)
        {
            var host = string.IsNullOrWhiteSpace(ms.TenantId) ? "outlook.live.com" : "outlook.office.com";
            return $"https://{host}/owa/?ItemID={Uri.EscapeDataString(messageId)}&exvsurl=1&viewmodel=ReadMessageItem";
        }
        var gm = a.Gmail.FirstOrDefault(g => string.Equals(g.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (gm is not null && gm.Mode.Equals("Api", StringComparison.OrdinalIgnoreCase))
            return $"https://mail.google.com/mail/u/{Uri.EscapeDataString(gm.Address)}/#all/{Uri.EscapeDataString(messageId)}";
        return null;   // IMAP ids are not addresses a browser can open
    }
}

public sealed record MessagesView(
    IReadOnlyList<MessageLogRow> Rows, int Total, DateOnly From, DateOnly To, int Page, int PageCount, int PageSize,
    TimeZoneInfo TimeZone, MailLinks Links, int DetailDays = 0, MessageFilter? Filter = null, IReadOnlyList<string>? Accounts = null, InviteSwitches? Switches = null);

/// <summary>
/// All HTML is built here and every value that did not come from a constant goes through <see cref="Enc"/>. Email-derived text (the
/// model's output, domains) is untrusted. There is no script on any page; the one style block carries the response's nonce.
/// </summary>
public static class Pages
{
    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");

    // Palette and type follow the look of a local pub's website: deep green and cream, with PT Sans where it is installed.
    // Nothing is fetched from outside (no web font, no image): the page's security policy allows only its own nonce-marked style block.
    private const string Css = """
        :root{--green:#0d5302;--green-dark:#093d01;--cream:#ffecb3;--paper:#fbf7ec;--line:#e4dcc4;--ink:#222b1f;--muted:#4f6b78}
        *{box-sizing:border-box}
        body{font:16px/1.45 "PT Sans",system-ui,-apple-system,"Segoe UI",sans-serif;margin:0;background:var(--paper);color:var(--ink)}
        .top{background:var(--green);color:var(--cream)}
        .top .in{max-width:1200px;margin:0 auto;padding:14px 16px;display:flex;justify-content:space-between;align-items:center;gap:12px}
        .top::after{content:"";display:block;height:6px;background:repeating-linear-gradient(90deg,var(--cream) 0 12px,var(--green-dark) 12px 20px)}
        .brand{font-size:20px;font-weight:700;letter-spacing:.12em;text-transform:uppercase}
        .brand small{display:block;font-size:12px;font-weight:400;letter-spacing:.08em;opacity:.85}
        main{max-width:1200px;margin:0 auto;padding:20px 16px 40px}
        h1{font-size:22px;margin:0 0 14px;letter-spacing:.08em;text-transform:uppercase;color:var(--green)}
        form.inline{display:inline;margin:0}
        .bar{background:#fff;border:1px solid var(--line);border-radius:8px;padding:12px 14px;margin-bottom:14px;box-shadow:0 1px 2px rgba(13,83,2,.06)}
        label{margin-right:8px;font-weight:700;font-size:14px}
        label.block{display:block;margin:0 0 10px}   /* room for the 5px focus ring between the label and the box */
        input,select{font:inherit;padding:6px 9px;border:1px solid #c9bf9f;border-radius:5px;background:#fff;color:var(--ink)}
        input:focus,select:focus,button:focus,a:focus{outline:3px solid var(--green);outline-offset:2px}
        .top button:focus{outline-color:var(--cream)}
        button{font:inherit;font-weight:700;letter-spacing:.06em;text-transform:uppercase;font-size:13px;padding:8px 16px;border:2px solid var(--green);border-radius:5px;background:var(--green);color:var(--cream);cursor:pointer}
        button:hover{background:var(--green-dark);border-color:var(--green-dark)}
        .top button{background:transparent;border-color:var(--cream);color:var(--cream)}
        .top button:hover{background:var(--cream);color:var(--green)}
        .wrap{overflow-x:auto;background:#fff;border:1px solid var(--line);border-radius:8px;box-shadow:0 1px 2px rgba(13,83,2,.06)}
        table{width:100%;border-collapse:separate;border-spacing:0}
        th,td{text-align:left;padding:9px 11px;border-bottom:1px solid #efe9d6;vertical-align:top}
        th{background:var(--cream);color:var(--green-dark);font-size:12px;letter-spacing:.08em;text-transform:uppercase}
        tbody tr:nth-child(even){background:#fdfaf1}
        tbody tr:hover{background:#fff6d9}
        tbody tr:last-child td{border-bottom:0}
        td:nth-child(1),td:nth-child(2),td:last-child{white-space:nowrap}
        td:nth-child(3),td:nth-child(4){word-break:break-word;min-width:9em}
        td:nth-child(6){min-width:12em}
        a{color:var(--green);font-weight:700;text-underline-offset:2px;white-space:nowrap}
        a:hover{color:var(--green-dark)}
        .badge{display:inline-block;padding:2px 10px;border-radius:999px;font-size:12px;font-weight:700;white-space:nowrap}
        .EventCreated{background:#dcefd3;color:#0d5302}.NothingToDo{background:#ece8da;color:#4a4a3c}
        .NeedsYou{background:var(--cream);color:#6b4a00}.Failed{background:#f8d9d3;color:#7f1d1d}.Shadow{background:#dce7ec;color:#2f4a57}
        .yes{color:var(--green);font-weight:700}.no{color:#7a4b00;font-weight:700}.check{color:var(--muted);font-weight:700}
        .filters{display:flex;flex-wrap:wrap;gap:10px 18px;align-items:flex-end}
        .filters .f{display:flex;flex-direction:column;gap:4px}
        .filters label{margin:0}
        .filters .f input[type=text]{width:15em;max-width:100%}
        .inv{white-space:nowrap;font-weight:700}
        .inv.Invited{color:var(--green)}.inv.WouldInvite{color:#2f4a57}.inv.SwitchedOff,.inv.Suggested{color:#7a4b00}
        .inv.NotInvited,.inv.None,.inv.Unknown{color:var(--muted);font-weight:400}
        .muted{color:var(--muted);font-size:14px}.err{color:#7f1d1d;font-weight:700;margin:8px 0}
        .login{max-width:360px;margin:10vh auto 0;padding:22px}
        .login h1{margin-bottom:10px}
        .login input{width:100%}
        @media(max-width:700px){th:nth-child(2),td:nth-child(2){display:none}}
        """;

    private static string Shell(string title, string nonce, string body, string nav = "") =>
        $"""
        <!doctype html>
        <html lang="en-AU"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="robots" content="noindex"><meta name="color-scheme" content="light"><link rel="icon" href="/favicon.ico" sizes="any"><title>{Enc(title)}</title><style nonce="{Enc(nonce)}">{Css}</style></head>
        <body><div class="top"><div class="in"><span class="brand">Mail reminder<small>Processed mail log</small></span>{nav}</div></div>
        <main>{body}</main></body></html>
        """;

    public static string Login(string nonce, string? error) =>
        Shell("Mail reminder", nonce,
            $"""
            <div class="bar login"><h1>Sign in</h1>
            <form method="post" action="/login">
            <p><label class="block" for="p">Passphrase</label><input id="p" name="passphrase" type="password" autocomplete="current-password" autofocus required maxlength="{PassphraseCheck.MaxInputLength}"></p>
            {(error is null ? "" : $"<p class=\"err\">{Enc(error)}</p>")}
            <button type="submit">Sign in</button></form></div>
            """);

    public static string Messages(MessagesView v, string nonce)
    {
        var sb = new StringBuilder();
        sb.Append("<h1>Processed mail</h1>");
        AppendFilterForm(sb, v);
        var filtered = v.Filter is { IsEmpty: false };
        sb.Append($"<p class=\"muted\">{v.Total.ToString(CultureInfo.InvariantCulture)} email{(v.Total == 1 ? "" : "s")} received {Fmt(v.From)} to {Fmt(v.To)}{(filtered ? ", matching your filters" : "")}. ")
          .Append("\"Safe to archive\": the app made an event from everything it found. \"Glance first\": it found nothing in the email, so archive it only if it is not a bill or appointment. \"Keep for now\": something is waiting on you, or no event exists yet. This is advice only: the page cannot change your mail.")
          .Append("</p><p class=\"muted\">Work and Spouse: \"Invited\" means the event was created with that person on it; \"Would invite\" means shadow mode, so nothing has been sent yet; \"Switched off\" means the app chose that person but their invite option is off in your settings; \"Suggested\" (spouse only) means the email asked for her but the sender was not trusted or not verified, so the event only carries a \"Suggested: invite ...\" note; \"Not recorded\" means an event exists but who was invited was not saved; \"-\" means there is no event.")
          .Append("</p>");
        if (v.DetailDays > 0)
            sb.Append($"<p class=\"muted\">The page lists the last {v.DetailDays.ToString(CultureInfo.InvariantCulture)} days: subjects and senders are removed after that.</p>");

        if (v.Rows.Count == 0) sb.Append(filtered ? "<p>Nothing matches these filters in this range.</p>" : "<p>Nothing in this range.</p>");
        else
        {
            sb.Append("<div class=\"wrap\"><table><thead><tr><th>Received</th><th>Account</th><th>From</th><th>Subject</th><th>Status</th><th>What it found</th><th>Work</th><th>Spouse</th><th>Archive?</th><th></th></tr></thead><tbody>");
            foreach (var row in v.Rows) AppendRow(sb, row, v);
            sb.Append("</tbody></table></div>");
            AppendPager(sb, v);
        }
        return Shell("Processed mail", nonce, sb.ToString(),
            "<form class=\"inline\" method=\"post\" action=\"/logout\"><button type=\"submit\">Sign out</button></form>");
    }

    private static void AppendRow(StringBuilder sb, MessageLogRow row, MessagesView v)
    {
        var received = TimeZoneInfo.ConvertTime(row.ReceivedAt, v.TimeZone).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
        var group = MessageStatus.Group(row.Outcome);
        var advice = MessageStatus.Advice(row);
        var link = v.Links.For(row.AccountId, row.MessageId);

        sb.Append("<tr><td>").Append(Enc(received)).Append("</td><td>").Append(Enc(row.AccountId)).Append("</td><td>")
          .Append(row.Sender is not null ? Enc(row.Sender) : row.SenderDomain is not null ? Enc(row.SenderDomain) : "<span class=\"muted\">not recorded</span>").Append("</td><td>")
          .Append(row.Subject is not null ? Enc(row.Subject) : "<span class=\"muted\">not recorded</span>").Append("</td><td>")
          .Append($"<span class=\"badge {group}\">{Enc(MessageStatus.Label(row.Outcome, row.Attempts))}</span></td><td>");
        if (row.Items.Count == 0) sb.Append("<span class=\"muted\">-</span>");
        foreach (var item in row.Items)
        {
            var parts = new[] { item.Counterparty, item.Kind, item.Amount, item.Date }.Where(p => !string.IsNullOrEmpty(p));
            sb.Append("<div>").Append(Enc(string.Join(" · ", parts)));
            if (item.Validation != ValidationStatus.Accepted) sb.Append(" <span class=\"muted\">(").Append(Enc(item.Validation.ToString().ToLowerInvariant())).Append(")</span>");
            if (item.IsRepeat) sb.Append(" <span class=\"muted\">(repeat: already handled)</span>");
            sb.Append("</div>");
        }
        sb.Append("</td><td>").Append(InviteCell(MessageInvites.Detail(row, InviteRole.Work, v.Switches)))
          .Append("</td><td>").Append(InviteCell(MessageInvites.Detail(row, InviteRole.Spouse, v.Switches)))
          .Append("</td><td>").Append(advice switch
          {
              ArchiveAdvice.Safe => "<span class=\"yes\">Safe to archive</span>",
              ArchiveAdvice.CheckFirst => "<span class=\"check\">Glance first: nothing found</span>",
              _ => "<span class=\"no\">Keep for now</span>",
          }).Append("</td><td>");
        if (link is not null) sb.Append("<a href=\"").Append(Enc(link)).Append("\" target=\"_blank\" rel=\"noopener noreferrer\">Open email</a>");
        sb.Append("</td></tr>");
    }

    private static string InviteCell((InviteState State, SuggestReason Why) d) =>
        $"<span class=\"inv {d.State}\">{Enc(MessageInvites.Label(d.State, d.Why))}</span>";

    private static void AppendPager(StringBuilder sb, MessagesView v)
    {
        if (v.PageCount <= 1) return;
        // The filter text came from the address, so it is URL-encoded for the link and the whole link is then HTML-escaped.
        string Href(int page) => Enc($"/?{Query(v)}&page={page.ToString(CultureInfo.InvariantCulture)}");
        sb.Append("<p>");
        if (v.Page > 1) sb.Append($"<a href=\"{Href(v.Page - 1)}\">Newer</a> ");
        sb.Append($"Page {v.Page.ToString(CultureInfo.InvariantCulture)} of {v.PageCount.ToString(CultureInfo.InvariantCulture)}");
        if (v.Page < v.PageCount) sb.Append($" <a href=\"{Href(v.Page + 1)}\">Older</a>");
        sb.Append("</p>");
    }

    private static void AppendFilterForm(StringBuilder sb, MessagesView v)
    {
        var f = v.Filter ?? new MessageFilter();
        sb.Append("<form class=\"bar filters\" method=\"get\" action=\"/\">");
        sb.Append($"<div class=\"f\"><label for=\"from\">From</label><input id=\"from\" name=\"from\" type=\"date\" value=\"{Iso(v.From)}\"></div>");
        sb.Append($"<div class=\"f\"><label for=\"to\">To</label><input id=\"to\" name=\"to\" type=\"date\" value=\"{Iso(v.To)}\"></div>");

        sb.Append("<div class=\"f\"><label for=\"status\">Status</label><select id=\"status\" name=\"status\"><option value=\"\">All</option>");
        foreach (var g in Enum.GetValues<StatusGroup>())
            sb.Append($"<option value=\"{g}\"{(f.Status == g ? " selected" : "")}>{Enc(MessageStatus.Label(g))}</option>");
        sb.Append("</select></div>");

        // Accounts are offered only when there is a choice. One that was asked for but has no rows stays selectable so the form shows what is applied.
        var accounts = (v.Accounts ?? []).ToList();
        if (f.Account is not null && !accounts.Contains(f.Account)) accounts.Add(f.Account);
        if (accounts.Count > 1 || f.Account is not null)
        {
            sb.Append("<div class=\"f\"><label for=\"account\">Account</label><select id=\"account\" name=\"account\"><option value=\"\">All</option>");
            foreach (var a in accounts) sb.Append($"<option value=\"{Enc(a)}\"{(a == f.Account ? " selected" : "")}>{Enc(a)}</option>");
            sb.Append("</select></div>");
        }

        sb.Append("<div class=\"f\"><label for=\"invite\">Others invited</label><select id=\"invite\" name=\"invite\"><option value=\"\">All</option>");
        foreach (var (value, text) in new[] { (InviteFilter.Anyone, "Anyone"), (InviteFilter.Work, "Work"), (InviteFilter.Spouse, "Spouse") })
            sb.Append($"<option value=\"{value}\"{(f.Invite == value ? " selected" : "")}>{text}</option>");
        sb.Append("</select></div>");

        sb.Append($"<div class=\"f\"><label for=\"sender\">Sender contains</label><input id=\"sender\" name=\"sender\" type=\"text\" maxlength=\"{MessageFilter.MaxText}\" value=\"{Enc(f.Sender)}\" autocomplete=\"off\"></div>");
        sb.Append($"<div class=\"f\"><label for=\"subject\">Subject contains</label><input id=\"subject\" name=\"subject\" type=\"text\" maxlength=\"{MessageFilter.MaxText}\" value=\"{Enc(f.Subject)}\" autocomplete=\"off\"></div>");
        sb.Append("<div class=\"f\"><span><button type=\"submit\">Show</button>");
        if (!f.IsEmpty) sb.Append($" <a href=\"{Enc($"/?from={Iso(v.From)}&to={Iso(v.To)}")}\">Clear filters</a>");
        sb.Append("</span></div></form>");
    }

    /// <summary>The address query for this view: the dates and any filters, each value URL-encoded.</summary>
    private static string Query(MessagesView v)
    {
        var q = new StringBuilder($"from={Iso(v.From)}&to={Iso(v.To)}");
        var f = v.Filter;
        if (f?.Status is { } g) q.Append("&status=").Append(g);
        if (f?.Account is not null) q.Append("&account=").Append(Uri.EscapeDataString(f.Account));
        if (f?.Invite is { } inv) q.Append("&invite=").Append(inv);
        if (f?.Sender is not null) q.Append("&sender=").Append(Uri.EscapeDataString(f.Sender));
        if (f?.Subject is not null) q.Append("&subject=").Append(Uri.EscapeDataString(f.Subject));
        return q.ToString();
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Fmt(DateOnly d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}
