using CopyFixPaste.Services;

namespace CopyFixPaste.Tests;

[Collection(DiagnosticsLogTests.Name)]
public class DiagnosticsTests
{
    [Fact]
    public void Log_rotates_above_the_size_limit_and_errors_carry_a_stack_trace()
    {
        var previous = Diagnostics.LogDirectory!;
        var dir = Path.Combine(Path.GetTempPath(), "CopyFixPaste.Tests", "log-" + Guid.NewGuid().ToString("N"));
        try
        {
            Diagnostics.Initialize(dir);

            var line = new string('x', 8 * 1024);
            for (int i = 0; i < 40; i++) Diagnostics.Log("test", line); // 320 KB, past the 256 KB limit
            Assert.Equal(Path.Combine(dir, "CopyFixPaste.diagnostics.log"), Diagnostics.LogFile);
            Assert.True(File.Exists(Path.Combine(dir, "CopyFixPaste.diagnostics.1.log")));
            Assert.True(new FileInfo(Diagnostics.LogFile!).Length < 256 * 1024);

            try { throw new InvalidOperationException("secret text"); }
            catch (InvalidOperationException ex) { Diagnostics.Error("test", ex); }
            var log = File.ReadAllText(Diagnostics.LogFile!);
            Assert.Contains("System.InvalidOperationException", log);
            Assert.Contains(nameof(Log_rotates_above_the_size_limit_and_errors_carry_a_stack_trace), log);
            Assert.DoesNotContain("secret text", log);
        }
        finally
        {
            Diagnostics.Initialize(previous);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
