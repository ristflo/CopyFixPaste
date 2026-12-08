using CopyFixPaste.Services;
using Microsoft.Win32;

namespace CopyFixPaste.Tests;

public sealed class WindowsClipboardFeaturesTests : IDisposable
{
    private readonly TestRegistry _user = new();
    private readonly TestRegistry _machine = new();

    public void Dispose()
    {
        _user.Dispose();
        _machine.Dispose();
    }

    private WindowsClipboardFeatures Features => new(_user.Root, _machine.Root);

    private object? UserValue(string name)
    {
        using var key = _user.Root.OpenSubKey(WindowsClipboardFeatures.ClipboardKey);
        return key?.GetValue(name);
    }

    private void SetPolicy(string name, int value)
    {
        using var key = _machine.Root.CreateSubKey(WindowsClipboardFeatures.PolicyKey);
        key.SetValue(name, value, RegistryValueKind.DWord);
    }

    [Fact]
    public void Off_and_not_blocked_when_nothing_is_set() =>
        Assert.Equal(new ClipboardFeatureState(false, false, null, null), Features.Read());

    [Fact]
    public void History_is_the_value_Windows_writes()
    {
        Features.SetHistory(true);
        Assert.Equal(1, UserValue(WindowsClipboardFeatures.HistoryValue));
        Assert.True(Features.Read().History);

        Features.SetHistory(false);
        Assert.Equal(0, UserValue(WindowsClipboardFeatures.HistoryValue));
        Assert.False(Features.Read().History);
    }

    [Fact]
    public void Sync_needs_both_values_and_sets_both()
    {
        using (var key = _user.Root.CreateSubKey(WindowsClipboardFeatures.ClipboardKey))
            key.SetValue(WindowsClipboardFeatures.CloudValue, 1, RegistryValueKind.DWord);
        Assert.False(Features.Read().Sync); // automatic upload is off

        Features.SetSync(true);
        Assert.Equal(1, UserValue(WindowsClipboardFeatures.CloudValue));
        Assert.Equal(1, UserValue(WindowsClipboardFeatures.CloudUploadValue));
        Assert.True(Features.Read().Sync);
    }

    [Fact]
    public void Group_policy_blocks_each_feature_on_its_own()
    {
        SetPolicy(WindowsClipboardFeatures.HistoryPolicy, 0);
        SetPolicy(WindowsClipboardFeatures.SyncPolicy, 1);

        var state = Features.Read();

        Assert.Equal(WindowsClipboardFeatures.BlockedByPolicy, state.HistoryBlocked);
        Assert.Null(state.SyncBlocked);
    }

    [Fact]
    public void Apply_writes_only_what_changed_and_never_a_blocked_feature()
    {
        SetPolicy(WindowsClipboardFeatures.SyncPolicy, 0);
        var before = Features.Read();

        Features.Apply(before, history: false, sync: true);
        Assert.Null(UserValue(WindowsClipboardFeatures.HistoryValue));
        Assert.Null(UserValue(WindowsClipboardFeatures.CloudValue));

        Features.Apply(before, history: true, sync: true);
        Assert.Equal(1, UserValue(WindowsClipboardFeatures.HistoryValue));
        Assert.Null(UserValue(WindowsClipboardFeatures.CloudValue));
    }
}
