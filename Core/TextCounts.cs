namespace CopyFixPaste.Core;

/// <summary>Word and token counts for the statistics. They count; they never keep the text.</summary>
internal static class TextCounts
{
    /// <summary>
    /// Runs of non-space characters. Chinese and Japanese characters count one word each, since those languages
    /// write no spaces between words; Korean does, so Hangul counts like Latin text.
    /// </summary>
    public static int Words(string text)
    {
        int words = 0;
        bool inWord = false;
        foreach (char c in text)
        {
            if (IsCjkIdeographOrKana(c))
            {
                words++;
                inWord = false;
            }
            else if (char.IsWhiteSpace(c) || IsCjkPunctuation(c))
            {
                inWord = false;
            }
            else if (!inWord)
            {
                words++;
                inWord = true;
            }
        }
        return words;
    }

    /// <summary>
    /// Tokens at four characters per token, rounded up: the usual average for English, used only when a provider
    /// reports no usage. (The pre-flight check uses three, to err on the side of "too long".)
    /// </summary>
    public static long EstimateTokens(int characters) => (characters + 3L) / 4;

    private static bool IsCjkIdeographOrKana(char c) =>
        c is >= '぀' and <= 'ヿ'   // Hiragana, Katakana
          or >= '㐀' and <= '䶿'   // CJK Extension A
          or >= '一' and <= '鿿'   // CJK Unified Ideographs
          or >= '豈' and <= '﫿';  // CJK Compatibility Ideographs

    /// <summary>The ideographic space, comma and full stop and the other CJK symbols separate words.</summary>
    private static bool IsCjkPunctuation(char c) => c is >= '　' and <= '〿' or >= '＀' and <= '／';
}
