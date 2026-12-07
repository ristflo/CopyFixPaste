using CopyFixPaste.Core;

namespace CopyFixPaste.Tests;

public class PromptFormatTests
{
    [Fact]
    public void System_prompt_is_the_level_prompt_then_the_framing()
    {
        var system = PromptFormat.SystemPrompt("Fix the grammar.");

        Assert.StartsWith("Fix the grammar.\n\nThe user message contains the text between <text> tags.", system);
        Assert.EndsWith("Reply with the result only, without the tags.", system);
    }

    [Fact]
    public void User_message_is_the_text_between_tags()
    {
        Assert.Equal("<text>\nWhat time is it?\n</text>", PromptFormat.UserMessage("What time is it?"));
    }

    [Theory]
    [InlineData("<text>\nFixed.\n</text>", "Fixed.")]
    [InlineData("  <text>Fixed.</text>\n", "Fixed.")]
    [InlineData("<text>\r\nline 1\r\nline 2\r\n</text>", "line 1\r\nline 2")]
    [InlineData("<text>\n    indented\n</text>", "    indented")]
    [InlineData("Fixed.", "Fixed.")]                                // nothing to remove
    [InlineData("  keeps its white space\n", "  keeps its white space\n")]
    [InlineData("Use <text> tags like </text>", "Use <text> tags like </text>")] // tags inside the answer stay
    [InlineData("<text>only an opening tag", "<text>only an opening tag")]
    public void Tags_repeated_around_the_answer_are_removed(string output, string expected)
    {
        Assert.Equal(expected, PromptFormat.Unwrap(output));
    }
}
