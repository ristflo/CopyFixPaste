namespace CopyFixPaste.Configuration;

/// <summary>
/// A setting that a migration changed or added. <see cref="Field"/> is the config path of the setting, for
/// example "Shortcuts.MainShortcutBehavior", or "Modes[*].Thinking" for every mode; the Settings window uses
/// the same string as the field's key to highlight it.
/// </summary>
internal sealed record ChangeNotice(string Field, string Message, DateTimeOffset Since);

/// <summary>How long a change notice highlights its field, and which notices still do.</summary>
internal static class ChangeNotices
{
    /// <summary>A notice highlights its field for this long after it was raised. Expired notices are removed on the next save.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(3);

    public static bool IsActive(ChangeNotice notice, DateTimeOffset now) => now - notice.Since < Lifetime;

    public static List<ChangeNotice> Active(IEnumerable<ChangeNotice> notices, DateTimeOffset now) =>
        notices.Where(n => IsActive(n, now)).ToList();

    /// <summary>The active notices for a field key. "Modes[*].X" also matches a key such as "Modes[grammar].X".</summary>
    public static List<ChangeNotice> For(IEnumerable<ChangeNotice> notices, string fieldKey, DateTimeOffset now) =>
        notices.Where(n => IsActive(n, now) && Matches(n.Field, fieldKey)).ToList();

    private static bool Matches(string noticeField, string fieldKey)
    {
        if (string.Equals(noticeField, fieldKey, StringComparison.Ordinal)) return true;
        const string anyMode = "Modes[*].";
        return noticeField.StartsWith(anyMode, StringComparison.Ordinal) &&
               fieldKey.StartsWith("Modes[", StringComparison.Ordinal) &&
               fieldKey.EndsWith("]." + noticeField[anyMode.Length..], StringComparison.Ordinal);
    }
}
