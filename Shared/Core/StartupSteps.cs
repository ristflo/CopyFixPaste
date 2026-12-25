using CopyFixPaste.Services;

namespace CopyFixPaste.Core;

/// <summary>
/// Runs an optional start-up step: a failure is logged and start-up goes on, so a dialog that can't be shown never
/// leaves the app without its tray icon and shortcuts.
/// </summary>
/// <remarks>A catch-all is right at this boundary only; the steps themselves catch what they expect.</remarks>
internal static class StartupSteps
{
    /// <summary>Runs <paramref name="step"/>; false when it threw (the exception is logged as "startup-<paramref name="name"/>").</summary>
    public static bool Run(string name, Action step)
    {
        try
        {
            step();
            return true;
        }
        catch (Exception ex)
        {
            Diagnostics.Error($"startup-{name}", ex);
            return false;
        }
    }

    /// <summary>Runs <paramref name="step"/>, or returns <paramref name="fallback"/>'s value when it threw (logged).</summary>
    public static T Run<T>(string name, Func<T> step, Func<T> fallback)
    {
        try
        {
            return step();
        }
        catch (Exception ex)
        {
            Diagnostics.Error($"startup-{name}", ex);
            return fallback();
        }
    }
}
