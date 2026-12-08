namespace CopyFixPaste.Services.Installation;

/// <summary>Where this copy runs, for the Installation block of the App tab.</summary>
/// <param name="IsDevBuild">A build of the source tree: install, uninstall and updates are off.</param>
internal sealed record InstallationInfo(bool IsInstalled, bool IsDevBuild, string ExeFolder, string InstallFolder);

/// <summary>
/// Install, uninstall and delete as the app runs them: with their questions, and ending with the app's exit. The
/// Settings window calls them; the tests pass a fake.
/// </summary>
internal interface IInstallationActions
{
    InstallationInfo Info { get; }

    /// <summary>Installs this copy for the current user and restarts from the installed one, after asking.</summary>
    void Install();

    /// <summary>Uninstalls the installed copy, or deletes a portable one, after asking; the app then exits.</summary>
    void Uninstall();
}
