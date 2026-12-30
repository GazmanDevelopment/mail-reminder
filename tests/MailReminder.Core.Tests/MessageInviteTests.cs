namespace MailReminder.Core.Tests;

public class MessageInviteTests
{
    private static MessageLogItem Item(ReminderStatus? status, InviteRole[]? resolved = null, InviteRole[]? invited = null) =>
        new("bill", "Water Co", null, null, ValidationStatus.Accepted, Invites: status is null ? null : new ItemInvites(resolved ?? [], invited, status.Value));

    private static MessageLogRow Row(params MessageLogItem[] items) =>
        new("ms", "m1", DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, MessageOutcome.Shadow, 0, null, items);

    [Theory]
    // shadow mode: nothing is written, so it is about what would happen
    [InlineData(ReminderStatus.Shadow, "Work", null, InviteState.WouldInvite)]
    [InlineData(ReminderStatus.Shadow, "", null, InviteState.NotInvited)]
    [InlineData(ReminderStatus.Shadow, "Spouse", null, InviteState.NotInvited)]   // asked about work, only the spouse is chosen
    // live: the real event says who was invited
    [InlineData(ReminderStatus.Created, "Work", "Work", InviteState.Invited)]
    [InlineData(ReminderStatus.Created, "Work,Spouse", "Work", InviteState.Invited)]
    [InlineData(ReminderStatus.Created, "Work", "", InviteState.SwitchedOff)]          // chosen, but the option is off
    [InlineData(ReminderStatus.Created, "", "", InviteState.NotInvited)]
    // live, but who was invited was not recorded (the event already existed, or an old row)
    [InlineData(ReminderStatus.Created, "Work", null, InviteState.Unknown)]
    [InlineData(ReminderStatus.Created, "", null, InviteState.Unknown)]
    // held for review or failed: there is no event to speak of
    [InlineData(ReminderStatus.Review, "", null, InviteState.None)]
    [InlineData(ReminderStatus.Failed, "Work", null, InviteState.None)]
    public void Work_is_told_apart_in_every_case(ReminderStatus status, string resolved, string? invited, InviteState expected) =>
        MessageInvites.For(Item(status, Parse(resolved), invited is null ? null : Parse(invited)), InviteRole.Work).ShouldBe(expected);

    [Theory]
    [InlineData(true, InviteState.WouldInvite)]
    [InlineData(false, InviteState.SwitchedOff)]   // shadow mode, but the setting is off: going live would send no invite
    public void In_shadow_mode_would_invite_depends_on_the_setting(bool workOn, InviteState expected) =>
        MessageInvites.For(Item(ReminderStatus.Shadow, [InviteRole.Work]), InviteRole.Work, new InviteSwitches(workOn, true)).ShouldBe(expected);

    [Fact]
    public void A_person_the_policy_did_not_choose_is_No_whatever_the_setting_and_a_real_event_ignores_the_settings()
    {
        MessageInvites.For(Item(ReminderStatus.Shadow, []), InviteRole.Work, new InviteSwitches(true, true)).ShouldBe(InviteState.NotInvited);
        // a real event records who was actually invited; the settings now do not change history
        MessageInvites.For(Item(ReminderStatus.Created, [InviteRole.Work], [InviteRole.Work]), InviteRole.Work, new InviteSwitches(false, false)).ShouldBe(InviteState.Invited);
    }

    [Fact]
    public void The_spouse_is_judged_separately_from_work()
    {
        var item = Item(ReminderStatus.Created, [InviteRole.Work, InviteRole.Spouse], [InviteRole.Spouse]);
        MessageInvites.For(item, InviteRole.Spouse).ShouldBe(InviteState.Invited);
        MessageInvites.For(item, InviteRole.Work).ShouldBe(InviteState.SwitchedOff);
    }

    [Theory]
    [InlineData(ReminderStatus.Shadow)]
    [InlineData(ReminderStatus.Created)]
    public void A_suggested_spouse_is_told_apart_from_one_that_was_simply_not_chosen(ReminderStatus status)
    {
        var item = new MessageLogItem("appointment", "Self", null, null, ValidationStatus.Accepted,
            Invites: new ItemInvites([], status == ReminderStatus.Created ? [] : null, status, SuggestReason.SenderNotVerified));
        MessageInvites.For(item, InviteRole.Spouse).ShouldBe(InviteState.Suggested);
        MessageInvites.For(item, InviteRole.Work).ShouldBe(InviteState.NotInvited);   // only the spouse is ever suggested
    }

    [Fact]
    public void A_spouse_who_is_really_invited_or_would_be_wins_over_a_suggestion_and_the_cell_gives_the_reason()
    {
        var chosen = new MessageLogItem("a", "x", null, null, ValidationStatus.Accepted, Invites: new ItemInvites([InviteRole.Spouse], null, ReminderStatus.Shadow, SuggestReason.SenderNotTrusted));
        MessageInvites.For(chosen, InviteRole.Spouse).ShouldBe(InviteState.WouldInvite);

        var suggested = new MessageLogItem("a", "x", null, null, ValidationStatus.Accepted, Invites: new ItemInvites([], null, ReminderStatus.Shadow, SuggestReason.SenderNotVerified));
        var row = Row(Item(ReminderStatus.Shadow), suggested);
        var (state, why) = MessageInvites.Detail(row, InviteRole.Spouse);
        (state, why).ShouldBe((InviteState.Suggested, SuggestReason.SenderNotVerified));
        MessageInvites.Label(state, why).ShouldBe("Suggested: sender not verified");
        MessageInvites.Label(InviteState.Suggested, SuggestReason.None).ShouldBe("Suggested");
        MessageInvites.Label(InviteState.Invited, SuggestReason.SenderNotVerified).ShouldBe("Invited");
    }

    [Fact]
    public void An_item_without_a_reminder_shows_a_dash()
    {
        MessageInvites.For(Item(null), InviteRole.Work).ShouldBe(InviteState.None);
        MessageInvites.Label(InviteState.None).ShouldBe("-");
    }

    [Fact]
    public void A_message_shows_the_strongest_answer_among_its_items_and_a_dash_when_it_has_none()
    {
        var quiet = Item(ReminderStatus.Shadow);
        var invites = Item(ReminderStatus.Shadow, [InviteRole.Work]);
        MessageInvites.For(Row(quiet, invites), InviteRole.Work).ShouldBe(InviteState.WouldInvite);
        MessageInvites.For(Row(quiet, Item(ReminderStatus.Created, [InviteRole.Work], [InviteRole.Work])), InviteRole.Work).ShouldBe(InviteState.Invited);
        MessageInvites.For(Row(quiet), InviteRole.Work).ShouldBe(InviteState.NotInvited);
        MessageInvites.For(Row(), InviteRole.Work).ShouldBe(InviteState.None);
    }

    [Fact]
    public void Every_state_has_its_own_plain_label()
    {
        var labels = Enum.GetValues<InviteState>().Select(MessageInvites.Label).ToList();
        labels.Distinct().Count().ShouldBe(labels.Count);
        MessageInvites.Label(InviteState.Invited).ShouldBe("Invited");
        MessageInvites.Label(InviteState.WouldInvite).ShouldBe("Would invite");
    }

    private static InviteRole[] Parse(string list) =>
        list.Length == 0 ? [] : [.. list.Split(',').Select(Enum.Parse<InviteRole>)];
}
