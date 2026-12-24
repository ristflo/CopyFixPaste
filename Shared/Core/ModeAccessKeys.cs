namespace CopyFixPaste.Core;

/// <summary>The keys that choose a mode in the popup.</summary>
/// <param name="Digit">'1'–'9' for the first nine modes, otherwise null.</param>
/// <param name="Letter">The first letter of the name that no earlier mode took, upper case, or null.</param>
/// <param name="LetterIndex">Where <see cref="Letter"/> is in the name, for underlining it, or -1.</param>
internal sealed record ModeAccessKey(char? Digit, char? Letter, int LetterIndex);

internal static class ModeAccessKeys
{
    /// <summary>Assigns the keys in mode order: a digit to each of the first nine, and to each mode its first free letter.</summary>
    public static List<ModeAccessKey> Assign(IReadOnlyList<string> names)
    {
        var used = new HashSet<char>();
        var keys = new List<ModeAccessKey>(names.Count);
        for (int i = 0; i < names.Count; i++)
        {
            char? digit = i < 9 ? (char)('1' + i) : null;
            char? letter = null;
            int index = -1;
            var name = names[i];
            for (int j = 0; j < name.Length; j++)
            {
                if (!char.IsAsciiLetter(name[j])) continue;
                var upper = char.ToUpperInvariant(name[j]);
                if (!used.Add(upper)) continue;
                letter = upper;
                index = j;
                break;
            }
            keys.Add(new ModeAccessKey(digit, letter, index));
        }
        return keys;
    }
}
