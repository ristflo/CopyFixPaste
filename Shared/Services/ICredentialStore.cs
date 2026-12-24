namespace CopyFixPaste.Services;

/// <summary>Keeps one secret per provider in the system's password store.</summary>
internal interface ICredentialStore
{
    string? Get(string id);
    void Set(string id, string secret);
    void Delete(string id);
}
