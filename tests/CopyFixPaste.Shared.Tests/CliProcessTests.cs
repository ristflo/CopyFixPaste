using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

public sealed class CliProcessTests : IDisposable
{
    private static readonly string Ending = OperatingSystem.IsWindows() ? ".exe" : "";
    private readonly TempFolder _temp = new("cli-");
    private readonly string _name = "cfp-" + Guid.NewGuid().ToString("N"); // surely not on PATH

    public void Dispose() => _temp.Dispose();

    [Fact]
    public void A_program_is_found_by_its_name_alone()
    {
        var program = _temp.File($"bin/{_name}{Ending}", "");

        var found = CliProcess.Find(_name, configuredPath: null, [_temp.Path, _temp.At("bin")]);

        Assert.Equal(new ResolvedCli(program, IsShellShim: false), found);
        Assert.Null(CliProcess.Find(_name, configuredPath: null, [_temp.Path]));
    }

    [Fact]
    public void A_configured_path_is_used_as_it_is_and_never_replaced_by_a_search()
    {
        var program = _temp.File($"own/{_name}{Ending}", "");

        Assert.Equal(program, CliProcess.Find("claude", $"\"{program}\"", [])?.Path);
        Assert.Null(CliProcess.Find(_name, _temp.At("missing/claude"), [_temp.At("own")]));
    }
}
