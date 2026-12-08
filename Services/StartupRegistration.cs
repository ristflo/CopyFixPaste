using Microsoft.Win32;

namespace CopyFixPaste.Services;

/// <summary>
/// Starts CopyFixPaste when the user signs in, through the per-user Run key. Needs no admin rights.
/// Windows lists the entry under Settings > Apps > Startup, where the user can also turn it off; that
/// choice is stored separately under StartupApproved and is respected here.
/// </summary>
internal sealed class StartupRegistration(RegistryKey root, string exePath)
{
    public const string ValueName = "CopyFixPaste";
    public const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    /// <summary>The registration of the running app under the current user.</summary>
    public static StartupRegistration ForCurrentUser() =>
        new(Registry.CurrentUser, Environment.ProcessPath ?? throw new InvalidOperationException("No process path."));

    private string Command => $"\"{exePath}\"";

    /// <summary>
    /// True when this copy of the app starts at sign-in: the Run entry points to it and the user has not
    /// turned it off in Windows' Startup apps. An entry for a copy elsewhere (the exe was moved) is false.
    /// </summary>
    public bool IsEnabled => PointsHere && !TurnedOffInWindows();

    /// <summary>True when the Run entry starts this copy, whether or not Startup apps turned it off.</summary>
    public bool PointsHere
    {
        get
        {
            using var run = root.OpenSubKey(RunKey);
            return run?.GetValue(ValueName) is string command &&
                   string.Equals(command.Trim(), Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Adds or removes the Run entry. Turning it on also clears a "turned off" made in Startup apps.</summary>
    public void SetEnabled(bool enabled)
    {
        if (enabled)
        {
            using (var run = root.CreateSubKey(RunKey))
                run.SetValue(ValueName, Command, RegistryValueKind.String);
            using var approved = root.OpenSubKey(ApprovedKey, writable: true);
            approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        else
        {
            using var run = root.OpenSubKey(RunKey, writable: true);
            run?.DeleteValue(ValueName, throwOnMissingValue: false);
        }
    }

    /// <summary>
    /// Points the Run entry at this copy and leaves the Startup apps state as it is: a moved entry that the user turned
    /// off in Windows stays off.
    /// </summary>
    public void Retarget()
    {
        using var run = root.CreateSubKey(RunKey);
        run.SetValue(ValueName, Command, RegistryValueKind.String);
    }

    /// <summary>Startup apps stores 12 bytes per entry; an odd first byte means the user turned it off.</summary>
    private bool TurnedOffInWindows()
    {
        using var approved = root.OpenSubKey(ApprovedKey);
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } state && (state[0] & 1) == 1;
    }
}
