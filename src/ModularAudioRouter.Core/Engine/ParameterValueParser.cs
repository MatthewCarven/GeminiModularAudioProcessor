using System.Globalization;

namespace ModularAudioRouter.Core.Engine;

public enum ValueInputKind
{
    Float = 0,
    Integer = 1,
}

public readonly record struct ValueParseResult(
    bool IsValid,
    float ClampedValue,
    float RawParsedValue,
    bool WasClamped,
    string? Message,
    string? ParsedHint);

/// <summary>
/// Type-safe parser and validator for numeric parameter input boxes, with optional audio-friendly
/// shortcuts (k/kHz and musical note names like A4/C#3 on Hz sliders, % on 0..1 sliders, and trailing unit stripping).
/// </summary>
public static class ParameterValueParser
{
    public static ValueParseResult TryParse(
        string? rawInput,
        float min,
        float max,
        ValueInputKind kind,
        string? unit = null)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return new ValueParseResult(false, min, 0f, false, "Enter a number.", null);
        }

        string text = rawInput.Trim();
        string unitClean = (unit ?? string.Empty).Trim();
        string unitLower = unitClean.ToLowerInvariant();

        if (kind == ValueInputKind.Integer)
        {
            string intText = StripTrailingUnit(text, unitLower);
            if (!int.TryParse(intText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedInt))
            {
                return new ValueParseResult(
                    false,
                    min,
                    0f,
                    false,
                    $"Enter a whole number ({min:0} to {max:0}).",
                    null);
            }

            int iMin = (int)MathF.Round(min);
            int iMax = (int)MathF.Round(max);
            int clampedInt = Math.Clamp(parsedInt, iMin, iMax);
            bool wasClamped = clampedInt != parsedInt;
            string? msg = wasClamped
                ? $"Outside range ({iMin}..{iMax}) — will clamp to {clampedInt}."
                : null;
            return new ValueParseResult(true, clampedInt, parsedInt, wasClamped, msg, null);
        }

        // Float parameter: check audio shortcuts before plain float parsing
        if (unitLower == "hz" && TryParseMusicalNoteHz(text, out double noteHz, out string canonicalNote))
        {
            return BuildFloatResult(noteHz, min, max, unitClean, $"Note {canonicalNote} = {noteHz:0.##} Hz");
        }

        // Percentage shortcut on normalized 0..1 or -1..1 sliders (e.g. "50%" -> 0.5)
        if (min >= -1.01f && max <= 1.01f && text.EndsWith('%'))
        {
            string pctPart = text[..^1].Trim();
            if (double.TryParse(pctPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double pctVal) &&
                double.IsFinite(pctVal))
            {
                double normalized = pctVal * 0.01;
                return BuildFloatResult(normalized, min, max, unitClean, $"{pctVal:0.##}% = {normalized:0.###}");
            }
        }

        // k / kHz shorthand on Hz sliders (e.g. "1.5k" or "2.4 kHz" -> 1500 / 2400 Hz)
        if (unitLower == "hz")
        {
            string lower = text.ToLowerInvariant();
            string? kiloPart = null;
            if (lower.EndsWith("khz"))
            {
                kiloPart = text[..^3].Trim();
            }
            else if (lower.EndsWith('k'))
            {
                kiloPart = text[..^1].Trim();
            }

            if (kiloPart is not null &&
                double.TryParse(kiloPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double kVal) &&
                double.IsFinite(kVal))
            {
                double hzVal = kVal * 1000.0;
                return BuildFloatResult(hzVal, min, max, unitClean, $"{kVal:0.###} kHz = {hzVal:0.##} Hz");
            }
        }

        // Seconds shorthand on ms sliders (e.g. "1.2s" -> 1200 ms)
        if (unitLower == "ms")
        {
            string lower = text.ToLowerInvariant();
            if (lower.EndsWith('s') && !lower.EndsWith("ms"))
            {
                string secPart = text[..^1].Trim();
                if (double.TryParse(secPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double secVal) &&
                    double.IsFinite(secVal))
                {
                    double msVal = secVal * 1000.0;
                    return BuildFloatResult(msVal, min, max, unitClean, $"{secVal:0.###} s = {msVal:0.##} ms");
                }
            }
        }

        // Plain float (with tolerant trailing unit stripping like "-6 dB", "440Hz", "+12st")
        string numPart = StripTrailingUnit(text, unitLower);
        if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) ||
            !double.IsFinite(parsed))
        {
            string rangeStr = $"{FormatValue(min, unitClean)} to {FormatValue(max, unitClean)}";
            return new ValueParseResult(false, min, 0f, false, $"Enter a valid number ({rangeStr}).", null);
        }

        return BuildFloatResult(parsed, min, max, unitClean, null);
    }

    public static bool TryParseMusicalNoteHz(string text, out double freqHz, out string canonicalNote)
    {
        freqHz = 0.0;
        canonicalNote = string.Empty;
        if (text.Length < 2 || text.Length > 4)
        {
            return false;
        }

        char letter = char.ToUpperInvariant(text[0]);
        int baseSemi = letter switch
        {
            'C' => 0,
            'D' => 2,
            'E' => 4,
            'F' => 5,
            'G' => 7,
            'A' => 9,
            'B' => 11,
            _ => -1,
        };
        if (baseSemi < 0)
        {
            return false;
        }

        int idx = 1;
        int accidental = 0;
        string accStr = string.Empty;
        if (idx < text.Length && (text[idx] == '#' || text[idx] == 'b' || text[idx] == 'B'))
        {
            // Distinguish accidental 'b' from octave digits (octave must follow)
            if (idx + 1 < text.Length)
            {
                if (text[idx] == '#')
                {
                    accidental = 1;
                    accStr = "#";
                    idx++;
                }
                else
                {
                    accidental = -1;
                    accStr = "b";
                    idx++;
                }
            }
        }

        string octPart = text[idx..];
        if (!int.TryParse(octPart, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int octave) ||
            octave < -1 || octave > 9)
        {
            return false;
        }

        int midi = (octave + 1) * 12 + baseSemi + accidental;
        if (midi < 0 || midi > 132)
        {
            return false;
        }

        freqHz = 440.0 * Math.Pow(2.0, (midi - 69.0) / 12.0);
        canonicalNote = $"{letter}{accStr}{octave}";
        return true;
    }

    public static string FormatValue(float value, string? unit)
    {
        string num = MathF.Abs(value) >= 100f
            ? value.ToString("0.##", CultureInfo.InvariantCulture)
            : value.ToString("0.###", CultureInfo.InvariantCulture);
        return string.IsNullOrWhiteSpace(unit) ? num : $"{num} {unit.Trim()}";
    }

    private static ValueParseResult BuildFloatResult(
        double raw,
        float min,
        float max,
        string unitClean,
        string? hint)
    {
        float rawF = (float)raw;
        float clamped = Math.Clamp(rawF, min, max);
        bool wasClamped = Math.Abs(raw - clamped) > 1e-4;
        string? msg = wasClamped
            ? $"Outside range ({FormatValue(min, unitClean)}..{FormatValue(max, unitClean)}) — will clamp to {FormatValue(clamped, unitClean)}."
            : null;
        return new ValueParseResult(true, clamped, rawF, wasClamped, msg, hint);
    }

    private static string StripTrailingUnit(string text, string unitLower)
    {
        if (string.IsNullOrEmpty(unitLower))
        {
            return text;
        }

        if (text.Length > unitLower.Length &&
            text.EndsWith(unitLower, StringComparison.OrdinalIgnoreCase))
        {
            return text[..^unitLower.Length].Trim();
        }

        return text;
    }
}
