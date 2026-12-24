using CopyFixPaste.Configuration;

namespace CopyFixPaste.Core;

/// <summary>What the user decides about a result whose length is suspicious.</summary>
internal enum LengthDecision
{
    /// <summary>No answer, or the user discarded it. The result stays under "Copy last result".</summary>
    Discard,
    CopyOnly,
    Paste,
}

/// <summary>A result much shorter or longer than its text.</summary>
internal sealed record LengthCheck(int InputLength, int OutputLength)
{
    public bool IsShorter => OutputLength < InputLength;

    public string Message => IsShorter
        ? $"The result is much shorter than your text ({OutputLength:N0} of {InputLength:N0} characters). It may be incomplete."
        : $"The result is much longer than your text ({OutputLength:N0} instead of {InputLength:N0} characters). Check it before using it.";
}

/// <summary>
/// Catches a model that shortened the text or stopped early without saying so (§3.3 of the 2.0 plan). For a mode
/// whose result should be about as long as the text, a result below 60 % or above 200 % of a text over 400
/// characters is not pasted or copied without asking.
/// </summary>
internal static class LengthRule
{
    public const int MinimumInput = 400;
    public const double MinimumRatio = 0.6;
    public const double MaximumRatio = 2.0;

    /// <summary>The finding, or null when the result may be used as it is.</summary>
    public static LengthCheck? Check(ExpectedLength expected, string input, string output)
    {
        if (expected != ExpectedLength.Same || input.Length <= MinimumInput) return null;
        double ratio = (double)output.Length / input.Length;
        return ratio is < MinimumRatio or > MaximumRatio ? new LengthCheck(input.Length, output.Length) : null;
    }
}
