namespace CopyFixPaste.Tests;

/// <summary>A test that only Windows can run; it is skipped, not passed, elsewhere.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute(string reason)
    {
        if (!OperatingSystem.IsWindows()) Skip = reason;
    }
}
