using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class DedupeKeyTests
{
    [Fact]
    public void Key_is_lowercase_sha256_hex()
    {
        var k = DedupeKey.Compute(ValidBill());
        k.Length.ShouldBe(64);
        k.ShouldBe(k.ToLowerInvariant());
        k.ShouldAllBe(c => Uri.IsHexDigit(c));
    }

    [Fact] public void Same_input_gives_same_key() => DedupeKey.Compute(ValidBill()).ShouldBe(DedupeKey.Compute(ValidBill()));

    [Fact]
    public void Bill_with_reference_uses_counterparty_reference_and_due_date()
    {
        DedupeKey.Parts(ValidBill(reference: "INV-1")).ShouldBe(["bill", "energy co", "inv1", "2027-01-15"]);
    }

    [Fact]
    public void Bill_without_reference_uses_amount_to_two_places()
    {
        DedupeKey.Parts(ValidBill(reference: null, amount: 100m)).ShouldBe(["bill", "energy co", "100.00", "2027-01-15"]);
        DedupeKey.Parts(ValidBill(reference: "  ", amount: 99.5m))[2].ShouldBe("99.50");
    }

    [Fact]
    public void Appointment_uses_counterparty_and_local_start_to_the_minute()
    {
        var a = ValidAppt(new DateTime(2027, 1, 15, 10, 30, 45));
        DedupeKey.Parts(a).ShouldBe(["appt", "bright dental", "2027-01-15 10:30"]);
    }

    [Fact]
    public void Counterparty_is_lowercased_trimmed_and_whitespace_collapsed()
    {
        DedupeKey.Compute(ValidBill(counterparty: "  ENERGY   Co ")).ShouldBe(DedupeKey.Compute(ValidBill(counterparty: "energy co")));
    }

    [Theory]
    [InlineData("inv 2027/0042", "INV-2027-0042")]
    [InlineData("INV.2027.0042", "inv20270042")]
    public void Reference_punctuation_and_case_are_ignored(string a, string b) =>
        DedupeKey.Compute(ValidBill(reference: a)).ShouldBe(DedupeKey.Compute(ValidBill(reference: b)));

    [Fact]
    public void A_new_due_date_gives_a_new_key() =>
        DedupeKey.Compute(ValidBill(due: new DateOnly(2027, 1, 15))).ShouldNotBe(DedupeKey.Compute(ValidBill(due: new DateOnly(2027, 2, 15))));

    [Fact]
    public void Different_kinds_never_collide()
    {
        var bill = DedupeKey.Compute(ValidBill());
        var appt = DedupeKey.Compute(ValidAppt());
        bill.ShouldNotBe(appt);
    }

    [Fact]
    public void Reference_makes_amount_irrelevant() =>
        DedupeKey.Compute(ValidBill(reference: "R1", amount: 10m)).ShouldBe(DedupeKey.Compute(ValidBill(reference: "R1", amount: 20m)));
}
