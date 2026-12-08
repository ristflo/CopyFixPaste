using CopyFixPaste.Configuration;

namespace CopyFixPaste.Tests;

public class ChangeNoticeTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_notice_highlights_for_three_days()
    {
        var notice = new ChangeNotice("Interface.HoverHelp", "New.", Since);

        Assert.True(ChangeNotices.IsActive(notice, Since));
        Assert.True(ChangeNotices.IsActive(notice, Since.AddDays(3).AddSeconds(-1)));
        Assert.False(ChangeNotices.IsActive(notice, Since.AddDays(3)));
    }

    [Fact]
    public void A_notice_for_every_mode_matches_each_mode_field()
    {
        ChangeNotice[] notices =
        [
            new("Modes[*].Thinking", "New: thinking.", Since),
            new("Shortcuts.MainShortcutBehavior", "Changed.", Since),
            new("Interface.HoverHelp", "Old.", Since.AddDays(-4)),
        ];

        Assert.Single(ChangeNotices.For(notices, "Modes[grammar].Thinking", Since));
        Assert.Single(ChangeNotices.For(notices, "Modes[m-1a2b3c].Thinking", Since));
        Assert.Empty(ChangeNotices.For(notices, "Modes[grammar].Prompt", Since));
        Assert.Single(ChangeNotices.For(notices, "Shortcuts.MainShortcutBehavior", Since));
        Assert.Empty(ChangeNotices.For(notices, "Interface.HoverHelp", Since)); // expired
        Assert.Equal(2, ChangeNotices.Active(notices, Since).Count);
    }
}
