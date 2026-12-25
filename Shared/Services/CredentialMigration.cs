namespace CopyFixPaste.Services;

/// <summary>Decides where a plaintext key from an older settings file belongs.</summary>
internal static class CredentialMigration
{
    /// <summary>
    /// Returns the provider credential id the key can be identified with by its format, or null when
    /// it is ambiguous and the user has to decide. The provider selected in settings is deliberately
    /// not used: the single shared key may have been entered for a different provider.
    /// </summary>
    public static string? Identify(string key)
    {
        var k = key.Trim();
        if (k.StartsWith("sk-ant-", StringComparison.Ordinal)) return Configuration.CredentialIds.Anthropic;
        if (k.StartsWith("AIza", StringComparison.Ordinal)) return Configuration.CredentialIds.Gemini;
        return null;
    }
}
