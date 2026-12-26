using ACMail.Core;
using Xunit;

namespace ACMail.Tests;

public class PreferencesTests
{
    [Fact]
    public void Choices_survive_being_saved()
    {
        var chosen = new Preferences { Theme = Theme.Dark, KeepRunning = false, UndoSeconds = 0, CheckSeconds = 300, ReadWhen = ReadWhen.WhenIChoose, ReminderMinutes = 0, CalendarOpensOn = CalendarLook.List, WeekStartsSunday = true, AlwaysWeekends = true, DayStartsAt = 9, ShowUnanswered = false };
        Assert.Equal(chosen, Preferences.Parse(chosen.ToJson()));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{\"Theme\":\"Purple\"}")]
    [InlineData("{\"CheckSeconds\":0,\"UndoSeconds\":-1,\"TriedUpdate\":null,\"ReminderMinutes\":-5,\"DayStartsAt\":99}")]
    public void A_damaged_file_gives_the_usual_settings(string json) => Assert.Equal(new Preferences(), Preferences.Parse(json));

    [Fact]
    public void An_older_file_keeps_its_choices_and_gets_the_usual_for_the_rest() =>
        Assert.Equal(new Preferences { CompactList = true }, Preferences.Parse("{\"CompactList\":true,\"Gone\":1}"));
}
