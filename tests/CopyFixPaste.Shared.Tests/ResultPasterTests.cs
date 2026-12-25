using CopyFixPaste.Configuration;
using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class ResultPasterTests
{
    private static readonly IntPtr Source = new(42);
    private static readonly IntPtr Editor = new(420);

    private static FakeEnvironment Env() => new()
    {
        Foreground = new(Source, 4242, "Code - Insiders", "Chrome_WidgetWin_1", false, Editor),
    };

    private static CaptureResult Capture() =>
        new(CaptureFailure.None, "text", 1, Source, "Code - Insiders", SourceFocus: Editor);

    private static ResultPaster Paster(FakeEnvironment env) =>
        new(env, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), new FakeTime());

    private static async Task<PasteOutcome> Paste(FakeEnvironment env, CaptureSettings? settings = null, Func<bool>? clipboardOk = null,
        Action? whileWaiting = null)
    {
        var paster = Paster(env);
        using var watch = paster.BeginWatch();
        whileWaiting?.Invoke();
        return await paster.PasteAsync(Capture(), settings ?? new CaptureSettings(), watch, clipboardOk ?? (() => true), CancellationToken.None);
    }

    [Fact]
    public async Task Pastes_with_ctrl_v_when_the_source_is_still_in_front()
    {
        var env = Env();
        Assert.Equal(PasteOutcome.Pasted, await Paste(env));
        Assert.Equal([KeystrokeStyle.Standard], env.Pastes);
        Assert.Equal(0, env.Activations);
    }

    [Fact]
    public async Task Ctrl_insert_users_get_shift_insert()
    {
        var env = Env();
        await Paste(env, new CaptureSettings { CopyKeystroke = CopyKeystrokes.CtrlInsert });
        Assert.Equal([KeystrokeStyle.Insert], env.Pastes);
    }

    [Fact]
    public async Task Click_or_key_press_while_waiting_prevents_the_paste()
    {
        var env = Env();
        var outcome = await Paste(env, whileWaiting: () => env.UserInput!());
        Assert.Equal(PasteOutcome.UserActed, outcome);
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Watch_stops_listening_when_disposed()
    {
        var env = Env();
        await Paste(env);
        Assert.Null(env.UserInput);
    }

    [Fact]
    public async Task Source_window_is_brought_back_after_the_popup()
    {
        var env = Env();
        env.Foreground = env.Foreground! with { Window = new IntPtr(7), Focus = new IntPtr(70) }; // e.g. the level popup
        env.OnActivate = w => env.Foreground = new(w, 4242, "Code - Insiders", "Chrome_WidgetWin_1", false, Editor);

        Assert.Equal(PasteOutcome.Pasted, await Paste(env));
        Assert.Equal(1, env.Activations);
    }

    [Fact]
    public async Task Source_window_that_cannot_be_activated_is_not_pasted_into()
    {
        var env = Env();
        env.Foreground = env.Foreground! with { Window = new IntPtr(7) };
        env.OnActivate = _ => { };

        Assert.Equal(PasteOutcome.FocusChanged, await Paste(env));
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Different_focused_control_in_the_same_window_is_not_pasted_into()
    {
        var env = Env();
        env.Foreground = env.Foreground! with { Focus = new IntPtr(999) };

        Assert.Equal(PasteOutcome.FocusChanged, await Paste(env));
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Changed_clipboard_is_not_pasted()
    {
        var env = Env();
        Assert.Equal(PasteOutcome.ClipboardChanged, await Paste(env, clipboardOk: () => false));
        Assert.Empty(env.Pastes);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(99)]
    public async Task Focus_lost_while_modifiers_are_held_prevents_paste(int focus)
    {
        var env = Env();
        int polls = 0;
        env.KeysDown = () =>
        {
            if (polls++ == 0) return true;
            env.Foreground = env.Foreground! with { Focus = new IntPtr(focus) };
            return false;
        };

        Assert.Equal(PasteOutcome.FocusChanged, await Paste(env));
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Held_modifiers_prevent_the_paste()
    {
        var env = Env();
        env.KeysDown = () => true;
        Assert.Equal(PasteOutcome.KeysHeld, await Paste(env));
        Assert.Empty(env.Pastes);
    }

    [Fact]
    public async Task Refused_keystroke_is_reported()
    {
        var env = Env();
        env.PasteAccepted = false;
        Assert.Equal(PasteOutcome.Failed, await Paste(env));
    }
}
