using TaskApp.Ui.Settings;

namespace TaskApp.Ui.Tests;

public class ChipListTests
{
    private static ChipList Addresses() => new(a => a.Contains('@') ? null : $"Not a mail address: {a}");

    [Theory]
    [InlineData("a@example.test,")]
    [InlineData("a@example.test;")]
    [InlineData("a@example.test\n")]
    public void A_separator_turns_the_typed_text_into_a_chip(string typed)
    {
        var list = Addresses();
        list.Draft = typed;

        Assert.Equal(["a@example.test"], list.Chips.Select(c => c.Text));
        Assert.Equal("", list.Draft);
    }

    [Fact]
    public void Text_after_the_last_separator_stays_in_the_box_until_it_is_committed()
    {
        var list = Addresses();
        list.Draft = "a@example.test, b@example.test";

        Assert.Equal(["a@example.test"], list.Values);
        Assert.Equal("b@example.test", list.Draft);

        Assert.True(list.CommitDraft());
        Assert.Equal(["a@example.test", "b@example.test"], list.Values);
        Assert.False(list.CommitDraft()); // nothing typed
    }

    [Fact]
    public void The_same_entry_is_not_added_twice_whatever_its_case()
    {
        var list = Addresses();
        list.Draft = "a@example.test, A@Example.test,";

        Assert.Single(list.Chips);
    }

    [Fact]
    public void Each_chip_is_checked_alone_so_one_bad_one_does_not_hide_the_good_ones()
    {
        var list = Addresses();
        var changes = 0;
        list.ValuesChanged += () => changes++;

        list.Draft = "x, a@example.test, y,";

        Assert.Equal(["a@example.test"], list.Values);
        Assert.Equal("Not a mail address: x\nNot a mail address: y", list.Problem);
        Assert.True(list.HasProblem);
        Assert.All(list.Chips.Where(c => !c.IsValid), c => Assert.Equal(c.Problem, c.Name));
        Assert.True(changes > 0);
    }

    [Fact]
    public void Backspace_in_the_empty_box_takes_the_last_chip_back_to_change_it()
    {
        var list = Addresses();
        list.Draft = "a@example.test, b@example.test,";

        Assert.True(list.RemoveLast());
        Assert.Equal("b@example.test", list.Draft);
        Assert.Equal(["a@example.test"], list.Values);
        Assert.False(list.RemoveLast()); // the box has text now: Backspace edits it
    }

    [Fact]
    public void Editing_a_chip_keeps_what_was_already_typed_as_a_chip_of_its_own()
    {
        var list = Addresses();
        list.Draft = "a@example.test,";
        list.Draft = "b@example.test";

        list.Edit(list.Chips[0]);

        Assert.Equal("a@example.test", list.Draft);
        Assert.Equal(["b@example.test"], list.Values);
    }

    [Fact]
    public void A_chips_buttons_remove_it_and_edit_it()
    {
        var list = Addresses();
        list.Draft = "a@example.test, b@example.test,";

        list.Chips[0].RemoveCommand.Execute(null);
        Assert.Equal(["b@example.test"], list.Values);

        list.Chips[0].EditCommand.Execute(null);
        Assert.Equal("b@example.test", list.Draft);
        Assert.Empty(list.Chips);
    }

    [Fact]
    public void Values_from_settings_replace_the_good_chips_and_keep_the_bad_ones()
    {
        var list = Addresses();
        list.Draft = "a@example.test, oops,";
        var changes = 0;
        list.ValuesChanged += () => changes++;

        list.SetValues(["c@example.test"]);

        Assert.Equal(["c@example.test", "oops"], list.Chips.Select(c => c.Text));
        Assert.Equal(0, changes); // the window didn't change it
    }

    [Fact]
    public void Typing_after_the_fix_first_message_clears_it()
    {
        var list = Addresses();
        list.Draft = "oops,";
        Assert.True(list.HoldCloseForProblem("Fix or clear this address first."));
        Assert.Equal("oops", list.Draft);
        Assert.Equal("Fix or clear this address first.", list.Problem);

        list.Draft = "oops@example.test";

        Assert.Null(list.Problem);
        Assert.False(list.HasProblem);
    }

    [Fact]
    public void Esc_after_Backspace_puts_the_chip_back_instead_of_deleting_it()
    {
        var list = Addresses();
        list.Draft = "a@example.test, b@example.test,";
        var changes = 0;
        list.ValuesChanged += () => changes++;

        Assert.True(list.RemoveLast());
        Assert.Equal(["a@example.test"], list.Values);

        Assert.True(list.RestoreDraft());
        Assert.Equal("", list.Draft);
        Assert.Equal(["a@example.test", "b@example.test"], list.Values);
        Assert.Equal(2, changes); // taken out, put back: the owner of the list saves both times
        Assert.False(list.RestoreDraft()); // the second Esc has nothing to undo, so it closes
    }

    [Fact]
    public void Esc_puts_an_edited_chip_back_in_its_place_even_after_typing_over_it()
    {
        var list = Addresses();
        list.Draft = "a@example.test, b@example.test, c@example.test,";

        list.Edit(list.Chips[1]);
        list.Draft = "something else";
        Assert.True(list.RestoreDraft());

        Assert.Equal(["a@example.test", "b@example.test", "c@example.test"], list.Values);
    }

    [Fact]
    public void Leaving_the_box_accepts_an_edit_so_Esc_no_longer_restores()
    {
        var list = Addresses();
        list.Draft = "a@example.test,";
        list.Edit(list.Chips[0]);
        list.Draft = "";

        list.CommitDraft(); // focus left the box

        Assert.False(list.RestoreDraft());
        Assert.Empty(list.Chips);
    }

    [Fact]
    public void Esc_clears_a_bad_address_the_close_put_back_instead_of_restoring_it()
    {
        var list = Addresses();
        list.Draft = "oops,";
        list.HoldCloseForProblem("Fix or clear this address first.");

        Assert.True(list.RestoreDraft());

        Assert.Empty(list.Chips);
    }

    [Fact]
    public void Removing_a_bad_chip_still_tells_the_owner_so_a_hand_edited_entry_leaves_the_file()
    {
        var list = Addresses();
        list.SetValues(["a@example.test", "alex"]);
        var changes = 0;
        list.ValuesChanged += () => changes++;

        list.Remove(list.Chips.Single(c => !c.IsValid));

        Assert.Equal(1, changes);
    }

    [Fact]
    public void An_entry_in_the_file_twice_or_also_a_bad_chip_shows_once()
    {
        var list = Addresses();
        list.Draft = "oops,";

        list.SetValues(["a@example.test", "A@example.test", "oops"]);

        Assert.Equal(["a@example.test", "oops"], list.Chips.Select(c => c.Text));
    }

    [Fact]
    public void Typing_a_chip_and_removing_it_are_announced()
    {
        var list = Addresses();
        list.Draft = "a@example.test, b@example.test,";
        Assert.Equal("Added a@example.test, b@example.test", list.Announcement);

        list.Remove(list.Chips[0]);
        Assert.Equal("Removed a@example.test", list.Announcement);
    }

    [Fact]
    public void Text_is_tidied_before_it_becomes_a_chip()
    {
        var list = new ChipList(clean: t => t.ToUpperInvariant());
        list.Draft = "ab,";
        Assert.Equal(["AB"], list.Values);
    }

    [Fact]
    public void A_chip_fixed_and_closed_with_a_comma_is_not_brought_back_next_to_the_new_one_by_Esc()
    {
        var list = Addresses();
        list.Draft = "a@x.test,";
        list.RemoveLast();
        list.Draft = "a@y.test,";

        Assert.False(list.RestoreDraft());

        Assert.Equal(["a@y.test"], list.Values);
    }

    [Fact]
    public void Clearing_a_bad_chip_the_close_put_back_saves_without_it()
    {
        var list = Addresses();
        list.SetValues(["a@example.test", "alex"]);
        var changes = 0;
        list.ValuesChanged += () => changes++;

        list.HoldCloseForProblem("Fix or clear this address first.");

        Assert.Equal(1, changes); // the listener compares Values with its saved list: "alex" is gone from it
        Assert.Equal(["a@example.test"], list.Values);
    }

    [Theory]
    [InlineData("\"Rivera, Alex\" <a@example.test>,", new[] { "\"Rivera, Alex\" <a@example.test>" })]
    [InlineData("Alex <a@example.test, b>, c@example.test,", new[] { "Alex <a@example.test, b>", "c@example.test" })]
    [InlineData("a@example.test\nb@example.test,", new[] { "a@example.test", "b@example.test" })]
    public void A_comma_inside_quotes_or_angle_brackets_does_not_split(string typed, string[] chips)
    {
        var list = new ChipList();
        list.Draft = typed;

        Assert.Equal(chips, list.Chips.Select(c => c.Text));
    }

    [Fact]
    public void The_same_announcement_twice_in_a_row_is_raised_both_times()
    {
        var list = Addresses();
        var heard = new List<string?>();
        list.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ChipList.Announcement)) heard.Add(list.Announcement); };

        list.Draft = "a@example.test,";
        list.Remove(list.Chips[0]);
        list.Draft = "a@example.test,";

        // Each is cleared first, so a repeat of "Added a@example.test" still changes the property.
        Assert.Equal(["Added a@example.test", null, "Removed a@example.test", null, "Added a@example.test"], heard);
    }

    [Theory]
    [InlineData("a@example.test\r\nb@example.test\r\n\r\nc@example.test")]
    [InlineData("a@example.test\nb@example.test\nc@example.test\n")]
    public void Pasted_lines_are_one_entry_each(string pasted)
    {
        var list = Addresses();
        var line = ChipList.OneLine(pasted);
        Assert.DoesNotContain('\n', line);
        list.Draft = line;
        list.CommitDraft();

        Assert.Equal(["a@example.test", "b@example.test", "c@example.test"], list.Values);
        Assert.Equal("a@example.test", ChipList.OneLine("a@example.test"));
    }
}
