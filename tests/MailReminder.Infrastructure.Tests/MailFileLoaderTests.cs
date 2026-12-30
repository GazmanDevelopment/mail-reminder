using MimeKit;
using MailReminder.Infrastructure.Content;
using MailReminder.Infrastructure.Tests;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace MailReminder.Infrastructure.Tests;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mailreminder-tests-" + Guid.NewGuid().ToString("N"));
    public TempDir() => Directory.CreateDirectory(Path);
    public string File(string name) => System.IO.Path.Combine(Path, name);
    public void Dispose() { try { Directory.Delete(Path, true); } catch (IOException) { } }
}

public class EmlLoaderTests
{
    private static readonly DateTimeOffset Sent = new(2026, 12, 9, 13, 0, 0, TimeSpan.FromHours(11));

    private static MimeMessage Message(Action<BodyBuilder> body, string subject = "Booking confirmation")
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress("Bright Dental", "reception@brightdental.example"));
        m.To.Add(new MailboxAddress("Alex", "me@example.com"));
        m.Subject = subject;
        m.Date = Sent;
        var b = new BodyBuilder();
        body(b);
        m.Body = b.ToMessageBody();
        return m;
    }

    private static MailItem Load(MimeMessage m, TempDir dir, string name = "x.eml")
    {
        m.WriteTo(dir.File(name));
        return MailFileLoader.Load(dir.File(name));
    }

    [Fact]
    public void Reads_headers_and_plain_text_body()
    {
        using var dir = new TempDir();
        var mail = Load(Message(b => b.TextBody = "See you Friday 15 January 2027 at 10:30am."), dir);
        mail.FromAddress.ShouldBe("reception@brightdental.example");
        mail.FromName.ShouldBe("Bright Dental");
        mail.Subject.ShouldBe("Booking confirmation");
        mail.BodyText.ShouldStartWith("See you Friday 15 January 2027 at 10:30am.");
        mail.ReceivedAt.ShouldBe(Sent);
        mail.MessageId.ShouldBe("x.eml");
        (mail.AccountId, mail.SourceKind, mail.HasCalendarPart).ShouldBe(("corpus", "eml", false));
    }

    [Fact]
    public void Html_only_mail_is_converted_to_text()
    {
        using var dir = new TempDir();
        var mail = Load(Message(b => b.HtmlBody = "<table><tr><td>When</td><td>Tuesday 2nd February 2027</td></tr></table><script>x()</script>"), dir);
        mail.BodyText.ShouldContain("When | Tuesday 2nd February 2027");
        mail.BodyText.ShouldNotContain("<");
        mail.BodyText.ShouldNotContain("x()");
    }

    [Fact]
    public void Plain_text_is_preferred_when_both_parts_exist()
    {
        using var dir = new TempDir();
        var mail = Load(Message(b => { b.TextBody = "plain version"; b.HtmlBody = "<p>html version</p>"; }), dir);
        mail.BodyText.ShouldStartWith("plain version");
    }

    [Fact]
    public void Pdf_attachments_contribute_text()
    {
        using var dir = new TempDir();
        var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        pdf.AddPage(595, 842).AddText("Amount due 99.00", 12, new PdfPoint(40, 780), font);
        var mail = Load(Message(b => { b.TextBody = "Invoice attached."; b.Attachments.Add("invoice.pdf", pdf.Build(), ContentType.Parse("application/pdf")); }), dir);
        mail.Attachments.Count.ShouldBe(1);
        mail.Attachments[0].Name.ShouldBe("invoice.pdf");
        mail.Attachments[0].Text.ShouldContain("Amount due 99.00");
    }

    [Fact]
    public void A_pdf_without_text_adds_no_attachment()
    {
        using var dir = new TempDir();
        var mail = Load(Message(b => { b.TextBody = "Scan attached."; b.Attachments.Add("scan.pdf", "%PDF-garbage"u8.ToArray(), ContentType.Parse("application/pdf")); }), dir);
        mail.Attachments.ShouldBeEmpty();
    }

    [Fact]
    public void Other_attachments_are_ignored()
    {
        using var dir = new TempDir();
        var mail = Load(Message(b => { b.TextBody = "Photo attached."; b.Attachments.Add("photo.jpg", [1, 2, 3], ContentType.Parse("image/jpeg")); }), dir);
        mail.Attachments.ShouldBeEmpty();
    }

    [Fact]
    public void A_text_calendar_part_marks_the_mail_as_a_native_invite()
    {
        using var dir = new TempDir();
        var mail = Load(Message(b =>
        {
            b.TextBody = "Invitation";
            b.Attachments.Add("invite.dat", System.Text.Encoding.UTF8.GetBytes("BEGIN:VCALENDAR\r\nEND:VCALENDAR"), ContentType.Parse("text/calendar; method=REQUEST"));
        }), dir);
        mail.HasCalendarPart.ShouldBeTrue();
    }

    [Fact]
    public void An_ics_attachment_marks_the_mail_as_a_native_invite()
    {
        using var dir = new TempDir();
        var mail = Load(Message(b => { b.TextBody = "Invitation"; b.Attachments.Add("event.ics", [1], ContentType.Parse("application/octet-stream")); }), dir);
        mail.HasCalendarPart.ShouldBeTrue();
    }

    [Fact]
    public void Missing_date_header_falls_back_to_the_file_time()
    {
        using var dir = new TempDir();
        var m = Message(b => b.TextBody = "hi");
        m.Headers.Remove(HeaderId.Date);
        var mail = Load(m, dir);
        mail.ReceivedAt.ShouldNotBe(default);
        mail.ReceivedAt.Year.ShouldBeGreaterThanOrEqualTo(2024);
    }

    [Fact]
    public void Unsupported_extensions_are_rejected()
    {
        using var dir = new TempDir();
        File.WriteAllText(dir.File("x.txt"), "hi");
        Should.Throw<NotSupportedException>(() => MailFileLoader.Load(dir.File("x.txt")));
    }

    [Theory]
    [InlineData("a.eml", true)]
    [InlineData("a.MSG", true)]
    [InlineData("a.txt", false)]
    [InlineData("expected.yaml", false)]
    public void Recognises_mail_files(string name, bool expected) => MailFileLoader.IsMailFile(name).ShouldBe(expected);
}

public class MsgLoaderTests
{
    [Fact]
    public void Legacy_code_pages_are_available_once_the_loader_is_used()
    {
        // Real .msg files use Windows-1252. Without this registration every one of them fails to open.
        System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(typeof(MailFileLoader).TypeHandle);
        System.Text.Encoding.GetEncoding(1252).WebName.ShouldBe("windows-1252");
    }

    [Theory]
    [InlineData("AppointmentRequest", true)]
    [InlineData("Appointment", true)]
    [InlineData("MeetingRequest", true)]
    [InlineData("Email", false)]
    [InlineData("EmailNonDeliveryReport", false)]
    public void Meeting_message_types_are_native_invites(string type, bool expected) =>
        MailFileLoader.IsMeetingType(type).ShouldBe(expected);

    [Fact]
    public void Reads_an_outlook_msg_file()
    {
        using var dir = new TempDir();
        var path = dir.File("Dentist appointment.msg");
        var email = new MsgKit.Email(new MsgKit.Sender("reception@brightdental.example", "Bright Dental"), "Appointment confirmation")
        {
            BodyText = "Your appointment is Friday 15 January 2027 at 10:30am.",
            SentOn = new DateTime(2026, 12, 9, 2, 0, 0, DateTimeKind.Utc),
            ReceivedOn = new DateTime(2026, 12, 9, 2, 0, 0, DateTimeKind.Utc),
        };
        email.Recipients.AddTo("me@example.com", "Alex");
        using (var fs = File.Create(path)) email.Save(fs);

        var mail = MailFileLoader.Load(path);
        mail.FromAddress.ShouldBe("reception@brightdental.example");
        mail.FromName.ShouldBe("Bright Dental");
        mail.Subject.ShouldBe("Appointment confirmation");
        mail.BodyText.ShouldContain("Friday 15 January 2027 at 10:30am");
        mail.SourceKind.ShouldBe("msg");
        mail.MessageId.ShouldBe("Dentist appointment.msg");
        mail.HasCalendarPart.ShouldBeFalse();
        mail.ReceivedAt.UtcDateTime.ShouldBe(new DateTime(2026, 12, 9, 2, 0, 0));
    }

    [Fact]
    public void An_html_only_msg_is_converted_to_text()
    {
        using var dir = new TempDir();
        var path = dir.File("html.msg");
        var email = new MsgKit.Email(new MsgKit.Sender("a@b.example", "A"), "Html")
        {
            BodyHtml = "<p>Tuesday <b>2nd February 2027</b> at 4:45 PM</p>",
            SentOn = DateTime.UtcNow,
        };
        email.Recipients.AddTo("me@example.com", "Alex");
        using (var fs = File.Create(path)) email.Save(fs);
        MailFileLoader.Load(path).BodyText.ShouldContain("Tuesday 2nd February 2027 at 4:45 PM");
    }
}
