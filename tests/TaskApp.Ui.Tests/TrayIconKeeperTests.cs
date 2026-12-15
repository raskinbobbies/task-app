namespace TaskApp.Ui.Tests;

public class TrayIconKeeperTests
{
    private bool _works, _timer;
    private int _adds;
    private readonly List<string> _log = [];
    private readonly TrayIconKeeper _keeper;

    public TrayIconKeeperTests() => _keeper = new(() => { _adds++; return _works; }, on => _timer = on, _log.Add);

    [Fact]
    public void An_icon_Windows_takes_at_once_needs_no_timer()
    {
        _works = true;
        Assert.True(_keeper.Add());
        Assert.Equal((1, false), (_adds, _timer));
        Assert.Empty(_log);
    }

    [Fact]
    public void A_refused_icon_is_tried_again_until_it_is_there()
    {
        Assert.False(_keeper.Add());
        Assert.True(_timer);
        _keeper.Tick();
        Assert.True(_timer);
        _works = true;
        _keeper.Tick();
        Assert.Equal((3, false), (_adds, _timer));
    }

    [Fact]
    public void The_tries_end_after_about_a_minute_and_the_next_failed_change_starts_again()
    {
        _keeper.Add();
        var ticks = 0;
        while (_timer && ticks < 1000) { _keeper.Tick(); ticks++; }
        Assert.Equal(TimeSpan.FromMinutes(1), ticks * TrayIconKeeper.Every);
        Assert.Equal(2, _log.Count); // one line when it starts, one when it gives up

        _works = true;
        Assert.True(_keeper.Changed(false));
        Assert.False(_timer);
    }

    [Fact]
    public void A_change_that_fails_adds_the_icon_again()
    {
        _works = true;
        _keeper.Add();
        Assert.True(_keeper.Changed(true));
        Assert.Equal(1, _adds);

        _works = false;
        Assert.False(_keeper.Changed(false));
        Assert.Equal((2, true), (_adds, _timer));
        Assert.False(_keeper.Changed(false)); // already trying: the timer does it
        Assert.Equal(2, _adds);
    }
}
