using ModularAudioRouter.Core.Engine;

namespace ModularAudioRouter.Tests.Engine;

public sealed class ParameterValueParserTests
{
    [Theory]
    [InlineData("440", 20f, 8000f, "Hz", 440f, false)]
    [InlineData("440 Hz", 20f, 8000f, "Hz", 440f, false)]
    [InlineData("1.5k", 20f, 18000f, "Hz", 1500f, false)]
    [InlineData("2.4 kHz", 20f, 18000f, "Hz", 2400f, false)]
    [InlineData("0.5", 0f, 1f, "", 0.5f, false)]
    [InlineData("50%", 0f, 1f, "", 0.5f, false)]
    [InlineData("75.5%", 0f, 1f, "", 0.755f, false)]
    [InlineData("-6.5 dB", -60f, 12f, "dB", -6.5f, false)]
    [InlineData("1.2s", 1f, 2000f, "ms", 1200f, false)]
    [InlineData("25000", 20f, 18000f, "Hz", 18000f, true)]
    [InlineData("5", 20f, 18000f, "Hz", 20f, true)]
    [InlineData("150%", 0f, 1f, "", 1f, true)]
    public void ParsesFloatValuesAudioShortcutsAndClampsOutOfRangeWithWarning(
        string input,
        float min,
        float max,
        string unit,
        float expected,
        bool expectedClamped)
    {
        ValueParseResult res = ParameterValueParser.TryParse(input, min, max, ValueInputKind.Float, unit);
        Assert.True(res.IsValid, $"Expected '{input}' to parse validly, got message: {res.Message}");
        Assert.Equal(expected, res.ClampedValue, precision: 3);
        Assert.Equal(expectedClamped, res.WasClamped);
        if (expectedClamped)
        {
            Assert.False(string.IsNullOrWhiteSpace(res.Message));
        }
    }

    [Theory]
    [InlineData("A4", 440.0f)]
    [InlineData("a4", 440.0f)]
    [InlineData("C4", 261.6256f)]
    [InlineData("C#3", 138.5913f)]
    [InlineData("Bb2", 116.5409f)]
    public void ParsesMusicalNoteNamesOnHzSliders(string noteInput, float expectedHz)
    {
        ValueParseResult res = ParameterValueParser.TryParse(noteInput, 20f, 18000f, ValueInputKind.Float, "Hz");
        Assert.True(res.IsValid);
        Assert.False(res.WasClamped);
        Assert.InRange(res.ClampedValue, expectedHz - 0.05f, expectedHz + 0.05f);
        Assert.Contains("Note", res.ParsedHint);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("abc")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1.2.3")]
    [InlineData("A4")] // Note names must NOT parse on non-Hz sliders!
    public void RejectsInvalidFloatInputs(string invalidInput)
    {
        ValueParseResult res = ParameterValueParser.TryParse(invalidInput, 0f, 1f, ValueInputKind.Float, "");
        Assert.False(res.IsValid);
        Assert.False(string.IsNullOrWhiteSpace(res.Message));
    }

    [Fact]
    public void ValidatesIntegerSlidersStrictlyAndClampsOutOfRange()
    {
        ValueParseResult valid = ParameterValueParser.TryParse("12", 2f, 16f, ValueInputKind.Integer, "");
        Assert.True(valid.IsValid);
        Assert.Equal(12f, valid.ClampedValue);
        Assert.False(valid.WasClamped);

        ValueParseResult clamped = ParameterValueParser.TryParse("99", 2f, 16f, ValueInputKind.Integer, "");
        Assert.True(clamped.IsValid);
        Assert.Equal(16f, clamped.ClampedValue);
        Assert.True(clamped.WasClamped);
        Assert.Contains("clamp", clamped.Message, StringComparison.OrdinalIgnoreCase);

        ValueParseResult decimalRejected = ParameterValueParser.TryParse("3.5", 2f, 16f, ValueInputKind.Integer, "");
        Assert.False(decimalRejected.IsValid);

        ValueParseResult alphaRejected = ParameterValueParser.TryParse("eight", 2f, 16f, ValueInputKind.Integer, "");
        Assert.False(alphaRejected.IsValid);
    }
}
