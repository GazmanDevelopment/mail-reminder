using static MailReminder.Core.Tests.TestData;

namespace MailReminder.Core.Tests;

public class ModelBackoffTests
{
    private static ModelBackoff Make(MutableClock? clock = null) => new(clock ?? new MutableClock(NowUtc));

    [Fact]
    public void Nothing_else_loaded_or_our_own_model_already_loaded_goes_ahead_and_clears_the_count()
    {
        var b = Make();
        b.Judge(ourModelLoaded: false, otherModelsLoaded: 1, maxCycles: 6).ShouldBe(BackoffVerdict.Hold);
        b.ConsecutiveHeldBack.ShouldBe(1);
        b.Judge(false, 0, 6).ShouldBe(BackoffVerdict.Go);
        b.ConsecutiveHeldBack.ShouldBe(0);

        b.Judge(false, 1, 6);
        b.Judge(ourModelLoaded: true, otherModelsLoaded: 3, maxCycles: 6).ShouldBe(BackoffVerdict.Go);   // ours is in memory: nothing gets pushed out
        b.ConsecutiveHeldBack.ShouldBe(0);
    }

    [Fact]
    public void It_holds_for_the_allowed_number_of_cycles_then_forces_once_and_starts_counting_again()
    {
        var b = Make();
        for (var i = 1; i <= 3; i++)
        {
            b.Judge(false, 1, maxCycles: 3).ShouldBe(BackoffVerdict.Hold);
            b.ConsecutiveHeldBack.ShouldBe(i);
        }
        b.Judge(false, 1, 3).ShouldBe(BackoffVerdict.Force);
        b.ConsecutiveHeldBack.ShouldBe(0);
        b.Judge(false, 1, 3).ShouldBe(BackoffVerdict.Hold);   // and the count starts over
    }

    [Fact]
    public void A_limit_of_zero_never_forces()
    {
        var b = Make();
        for (var i = 0; i < 500; i++) b.Judge(false, 1, maxCycles: 0).ShouldBe(BackoffVerdict.Hold);
        b.Since(DateTimeOffset.MinValue).Forced.ShouldBe(0);
    }

    [Fact]
    public void Held_back_cycles_and_forced_loads_are_counted_for_the_digest_and_old_ones_age_out()
    {
        var clock = new MutableClock(NowUtc);
        var b = Make(clock);
        b.Judge(false, 1, 1);                         // held
        b.Judge(false, 1, 1);                         // forced
        b.Since(NowUtc.AddHours(-24)).ShouldBe((1, 1));

        clock.Now = NowUtc.AddHours(30);
        b.Judge(false, 1, 1);                         // held, a day and a bit later
        b.Since(clock.GetUtcNow().AddHours(-24)).ShouldBe((1, 0));
        clock.Now = NowUtc.AddDays(5);
        b.Judge(false, 1, 1);                         // forced (the previous cycle was held): the entries from 5 days ago are dropped
        b.Since(DateTimeOffset.MinValue).ShouldBe((0, 1));
    }

    [Theory]
    [InlineData("gemma4:12b-it-q8_0", "gemma4:12b-it-q8_0", true)]
    [InlineData("Gemma4:12b-it-Q8_0", "gemma4:12b-it-q8_0", true)]
    [InlineData("llama3", "llama3:latest", true)]
    [InlineData("llama3:latest", "llama3", true)]
    [InlineData("llama3:8b", "llama3", false)]
    [InlineData("llama3", "mistral", false)]
    [InlineData("", "", false)]
    [InlineData(null, "llama3", false)]
    public void Model_names_are_compared_the_way_ollama_names_them(string? a, string? b, bool same) =>
        ModelBackoff.SameModel(a, b).ShouldBe(same);
}
