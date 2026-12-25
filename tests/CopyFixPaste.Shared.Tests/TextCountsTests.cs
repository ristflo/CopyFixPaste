using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

/// <summary>The word and token counts of the statistics.</summary>
public class TextCountsTests
{
    [Theory]
    [InlineData("", 0)]
    [InlineData("  one  two\tthree\nfour ", 4)]
    [InlineData("don't stop-here.", 2)]
    [InlineData("日本語を話す", 6)]
    [InlineData("今日は、晴れ。Hello world", 7)]
    [InlineData("안녕하세요 세계", 2)]
    public void Words_are_runs_of_non_space_and_each_CJK_character(string text, int words) => Assert.Equal(words, TextCounts.Words(text));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(4, 1)]
    [InlineData(5, 2)]
    public void Tokens_are_estimated_at_four_characters_rounded_up(int chars, long tokens) =>
        Assert.Equal(tokens, TextCounts.EstimateTokens(chars));
}
