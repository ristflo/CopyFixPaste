using CopyFixPaste.Configuration;
using CopyFixPaste.Core;
using CopyFixPaste.Services.Llm;

namespace CopyFixPaste.Tests;

/// <summary>The rules that keep a rewrite from replacing a text with a partial result, and the popup's keys.</summary>
public class RewriteRuleTests
{
    private static RewriteRequest Request(string text, string prompt = "Fix it.") =>
        new(text, prompt, new RewriteSetup(ProviderIds.Local, "m", ThinkingLevel.Default));

    // ---------------- Context budget ----------------

    [Fact]
    public void Estimate_is_three_characters_per_token_rounded_up()
    {
        Assert.Equal(0, ContextBudget.EstimateTokens(""));
        Assert.Equal(1, ContextBudget.EstimateTokens("a"));
        Assert.Equal(1, ContextBudget.EstimateTokens("abc"));
        Assert.Equal(2, ContextBudget.EstimateTokens("abcd"));
        Assert.Equal(1000, ContextBudget.EstimateTokens(new string('a', 3000)));
    }

    [Fact]
    public void Output_room_is_the_text_times_one_point_three_plus_a_margin()
    {
        Assert.Equal(256 + 130, ContextBudget.OutputTokens(new string('x', 300)));
    }

    [Fact]
    public void Unknown_limit_gives_no_decision()
    {
        Assert.Null(ContextBudget.Check(Request("text"), null));
    }

    [Fact]
    public void A_text_fits_when_input_and_output_room_fit_the_context()
    {
        var request = Request(new string('x', 3000));
        int needed = ContextBudget.InputTokens(request.Prompt, request.Text) + ContextBudget.OutputTokens(request.Text);

        Assert.True(ContextBudget.Check(request, new ContextLimit("m", Tokens: needed))!.Fits);

        var tooSmall = ContextBudget.Check(request, new ContextLimit("small-model", Tokens: needed - 1))!;
        Assert.False(tooSmall.Fits);
        Assert.Equal(needed, tooSmall.Needed);
        Assert.Equal(
            $"This text is too long for small-model (about {needed:N0} tokens; it can take about {needed - 1:N0}). Nothing was changed. " +
            "Select less text or choose a mode with a larger model.", tooSmall.Message);
    }

    [Fact]
    public void A_character_limit_counts_the_whole_prompt()
    {
        var request = Request(new string('x', 29_000));

        var check = ContextBudget.Check(request, new ContextLimit("the Antigravity CLI", Characters: 30_000))!;
        Assert.True(check.Fits);

        var longer = ContextBudget.Check(Request(new string('x', 30_000)), new ContextLimit("the Antigravity CLI", Characters: 30_000))!;
        Assert.False(longer.Fits);
        Assert.Equal("characters", longer.Unit);
    }

    [Fact]
    public void A_rewrite_that_would_hit_the_output_cap_is_refused()
    {
        // 16,000 output tokens hold about 36,000 characters at the estimate.
        var check = ContextBudget.Check(Request(new string('x', 40_000)), new ContextLimit("claude-opus-5-5", Tokens: 1_000_000, MaxOutputTokens: 16_000))!;

        Assert.False(check.Fits);
        Assert.Equal("tokens of output", check.Unit);
        Assert.Equal(ContextCheckReason.OutputCap, check.Reason);
        // A larger model doesn't help: the cap is per request.
        Assert.DoesNotContain("larger model", check.Message, StringComparison.Ordinal);
        Assert.Equal($"This text is too long for one rewrite: the answer would need about {check.Needed:N0} tokens, and a rewrite " +
                     "can have at most 16,000. Nothing was changed. Select less text.", check.Message);
    }

    [Fact]
    public void Thinking_needs_room_next_to_the_answer_on_the_claude_api()
    {
        // About 11,000 tokens of answer: fits 16,000 alone and with Low's reserve, not with High's.
        var request = Request(new string('x', 25_000));
        var limit = new ContextLimit("claude-opus-5-5", Tokens: 1_000_000, MaxOutputTokens: 16_000);

        Assert.True(ContextBudget.Check(request, limit)!.Fits);
        Assert.True(ContextBudget.Check(request, limit with { ThinkingReserve = AnthropicProvider.ThinkingReserve(ThinkingLevel.Low) })!.Fits);
        var high = ContextBudget.Check(request, limit with { ThinkingReserve = AnthropicProvider.ThinkingReserve(ThinkingLevel.High) })!;
        Assert.False(high.Fits);
        Assert.Equal(ContextCheckReason.OutputCap, high.Reason);
        Assert.Equal([0, 2_000, 4_000, 8_000, 0],
            new[] { ThinkingLevel.Default, ThinkingLevel.Low, ThinkingLevel.Medium, ThinkingLevel.High, ThinkingLevel.Off }
                .Select(AnthropicProvider.ThinkingReserve));
    }

    // ---------------- Length rule ----------------

    [Theory]
    [InlineData(1000, 599, true)]
    [InlineData(1000, 600, false)]
    [InlineData(1000, 2000, false)]
    [InlineData(1000, 2001, true)]
    [InlineData(400, 10, false)] // short texts are not checked
    [InlineData(401, 10, true)]
    public void Results_much_shorter_or_longer_than_the_text_are_suspicious(int input, int output, bool suspicious)
    {
        var check = LengthRule.Check(ExpectedLength.Same, new string('x', input), new string('y', output));
        Assert.Equal(suspicious, check is not null);
    }

    [Fact]
    public void Modes_with_any_expected_length_are_never_checked()
    {
        Assert.Null(LengthRule.Check(ExpectedLength.Any, new string('x', 5000), "short"));
    }

    [Fact]
    public void The_length_message_names_both_lengths()
    {
        Assert.Equal("The result is much shorter than your text (500 of 1,000 characters). It may be incomplete.",
            new LengthCheck(1000, 500).Message);
        Assert.Equal("The result is much longer than your text (3,000 instead of 1,000 characters). Check it before using it.",
            new LengthCheck(1000, 3000).Message);
    }

    // ---------------- Popup keys ----------------

    [Fact]
    public void Each_mode_gets_a_digit_and_its_first_free_letter()
    {
        var keys = ModeAccessKeys.Assign(["Grammar only", "Improve text", "Gloss", "Professional rewrite", "Generate prompt"]);

        Assert.Equal(['1', '2', '3', '4', '5'], keys.Select(k => k.Digit!.Value));
        Assert.Equal(['G', 'I', 'L', 'P', 'E'], keys.Select(k => k.Letter!.Value));
        Assert.Equal([0, 0, 1, 0, 1], keys.Select(k => k.LetterIndex));
    }

    [Fact]
    public void Modes_after_the_ninth_have_no_digit_and_letters_can_run_out()
    {
        var names = Enumerable.Range(0, 11).Select(i => i == 10 ? "a" : $"Mode {i}").Prepend("A").ToList();
        var keys = ModeAccessKeys.Assign(names);

        Assert.Null(keys[9].Digit);
        Assert.Equal('9', keys[8].Digit);
        Assert.Null(keys[^1].Letter); // "a": A is taken
        Assert.Equal(-1, keys[^1].LetterIndex);
    }

    // ---------------- Thinking capabilities ----------------

    [Theory]
    [InlineData(ProviderIds.ClaudeCli, nameof(ThinkingLevel.Off), nameof(ThinkingLevel.Default))]
    [InlineData(ProviderIds.AntigravityCli, nameof(ThinkingLevel.Off), nameof(ThinkingLevel.Default))]
    [InlineData(ProviderIds.ClaudeCli, nameof(ThinkingLevel.High), nameof(ThinkingLevel.High))]
    [InlineData(ProviderIds.Anthropic, nameof(ThinkingLevel.Off), nameof(ThinkingLevel.Off))]
    [InlineData(ProviderIds.Local, nameof(ThinkingLevel.Low), nameof(ThinkingLevel.Low))]
    public void Unsupported_levels_fall_back_to_default(string provider, string level, string effective)
    {
        Assert.Equal(Enum.Parse<ThinkingLevel>(effective), ProviderCapabilities.EffectiveThinking(provider, Enum.Parse<ThinkingLevel>(level)));
        Assert.Equal(level == effective, ProviderCapabilities.SupportsThinking(provider, Enum.Parse<ThinkingLevel>(level)));
    }

    [Fact]
    public void Labels_name_provider_model_and_thinking()
    {
        Assert.Equal("Claude API · claude-haiku-5-5 · thinking low",
            new RewriteSetup(ProviderIds.Anthropic, "claude-haiku-5-5", ThinkingLevel.Low).Label);
        Assert.Equal("Local model · running model", new RewriteSetup(ProviderIds.Local, "", ThinkingLevel.Default).Label);
        Assert.Equal("Claude CLI · CLI default · thinking off", new RewriteSetup(ProviderIds.ClaudeCli, "", ThinkingLevel.Off).Label);
    }

    [Fact]
    public void Non_Latin_text_is_estimated_at_up_to_one_token_per_character()
    {
        Assert.True(ContextBudget.EstimateTokens(new string('漢', 1000)) >= 1000);
        Assert.True(ContextBudget.EstimateTokens(new string('か', 1000)) >= 1000);
        Assert.True(ContextBudget.EstimateTokens(new string('한', 1000)) >= 1000);
        Assert.True(ContextBudget.EstimateTokens(string.Concat(Enumerable.Repeat("😀", 500))) >= 500); // 1,000 UTF-16 units
        Assert.Equal(500, ContextBudget.EstimateTokens(new string('ж', 1000)));
    }
}
