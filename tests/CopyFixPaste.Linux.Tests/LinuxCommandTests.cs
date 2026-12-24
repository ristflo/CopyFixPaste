using CopyFixPaste.Configuration;

namespace CopyFixPaste.Linux.Tests;

public class LinuxCommandTests
{
    [Fact]
    public void Without_arguments_the_app_runs() => Assert.Equal(new LinuxCommand(LinuxAction.Run), LinuxCommand.Parse([]));

    [Fact]
    public void A_key_is_saved_for_a_named_provider()
    {
        Assert.Equal(new LinuxCommand(LinuxAction.SetKey, CredentialIds.Anthropic), LinuxCommand.Parse(["--set-key", "Claude"]));
        Assert.Equal(new LinuxCommand(LinuxAction.DeleteKey, CredentialIds.Gemini), LinuxCommand.Parse(["--delete-key", "gemini"]));
    }

    [Fact]
    public void A_key_typed_as_an_argument_is_refused_and_not_repeated()
    {
        var command = LinuxCommand.Parse(["--set-key", "claude", "sk-secret"]);

        Assert.Equal(LinuxAction.Help, command.Action);
        Assert.DoesNotContain("secret", command.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--set-key")]
    [InlineData("--nonsense")]
    public void Unusable_arguments_show_the_help_with_a_reason(string argument)
    {
        var command = LinuxCommand.Parse([argument]);

        Assert.Equal(LinuxAction.Help, command.Action);
        Assert.NotNull(command.Error);
    }
}
