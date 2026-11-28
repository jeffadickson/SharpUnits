using System.Globalization;

namespace SharpUnits;

/// <summary>
/// Represents a dimensionally consistent physical quantity interval with nominal value, lower bound, upper bound,
/// and symmetric tolerance percentage (parsed from forms such as <c>"2.7V..3.3V"</c>, <c>"2.5V +/- 5%"</c>,
/// <c>"2.5V ± 5%"</c>, or <c>"3.3V +- 100mV"</c>).
/// </summary>
public readonly record struct QuantityRange(
    Quantity Nominal,
    Quantity Min,
    Quantity Max,
    double TolerancePercent,
    string OriginalText)
{
    /// <summary>Canonical exact rational dimension shared by <see cref="Nominal"/>, <see cref="Min"/>, and <see cref="Max"/>.</summary>
    public RationalDimension RationalDimension => Nominal.RationalDimension;

    /// <summary>Total width of the interval (<see cref="Max"/> - <see cref="Min"/>).</summary>
    public Quantity Span => Max - Min;

    /// <summary>Returns <see langword="true"/> when <paramref name="value"/> has the same dimension and lies within [<see cref="Min"/>, <see cref="Max"/>].</summary>
    public bool Contains(Quantity value) =>
        value.RationalDimension == RationalDimension &&
        value.SiValue >= Min.SiValue &&
        value.SiValue <= Max.SiValue;

    /// <summary>Returns <see langword="true"/> when two ranges share the same dimension and have a non-empty intersection.</summary>
    public bool Overlaps(QuantityRange other) =>
        other.RationalDimension == RationalDimension &&
        Min.SiValue <= other.Max.SiValue &&
        other.Min.SiValue <= Max.SiValue;

    /// <inheritdoc />
    public override string ToString() => $"{Min}..{Max}";
}

/// <summary>
/// Fuzz-hardened, deterministic, zero-throw parser for physical quantity ranges and tolerances:
/// <list type="bullet">
/// <item><description>Explicit ranges: <c>"2.7V..3.3V"</c>, <c>"-0.3V..3.6V"</c>, <c>"10kOhm..20kOhm"</c></description></item>
/// <item><description>Percentage tolerances: <c>"2.5V +/- 5%"</c>, <c>"2.5V ± 5%"</c>, <c>"10kOhm +- 1%"</c></description></item>
/// <item><description>Absolute tolerances: <c>"3.3V +/- 100mV"</c>, <c>"100MHz ± 50kHz"</c></description></item>
/// <item><description>Compact single quantities: <c>"2.5V"</c>, <c>"2.5mA"</c>, <c>"100nF"</c></description></item>
/// </list>
/// </summary>
public static class QuantityRangeParser
{
    /// <summary>Maximum allowed character length for a range/tolerance expression.</summary>
    public const int MaxInputLength = QuantityTextFormat.MaxInputLength;

    /// <summary>Parses a physical quantity range or tolerance expression, throwing <see cref="FormatException"/> on invalid input.</summary>
    public static QuantityRange Parse(string text, UnitRegistry? registry = null, double defaultTolerancePercent = 0.0)
    {
        if (TryParse(text, out var range, out string? error, registry, defaultTolerancePercent))
            return range;
        throw new FormatException(error ?? $"Invalid quantity range '{text}'.");
    }

    /// <summary>Attempts to parse a physical quantity range or tolerance expression without throwing.</summary>
    public static bool TryParse(
        string? text,
        out QuantityRange range,
        out string? error,
        UnitRegistry? registry = null,
        double defaultTolerancePercent = 0.0)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Quantity range string is empty.";
            return false;
        }
        if (text.Length > MaxInputLength)
        {
            error = $"Quantity range exceeds maximum length ({MaxInputLength} chars).";
            return false;
        }
        if (!double.IsFinite(defaultTolerancePercent) || defaultTolerancePercent < 0 || defaultTolerancePercent > 100)
        {
            error = "Default tolerance percentage must be finite and within 0..100.";
            return false;
        }
        foreach (char c in text)
        {
            if (char.IsControl(c))
            {
                error = "Quantity range contains control characters.";
                return false;
            }
        }

        var reg = registry ?? UnitRegistry.Standard;
        var fmt = new QuantityTextFormat(reg);
        string trimmed = text.Trim();

        // 1. Explicit range syntax: "2.7V..3.3V"
        int dotsIdx = trimmed.IndexOf("..", StringComparison.Ordinal);
        if (dotsIdx >= 0)
        {
            if (trimmed.IndexOf("..", dotsIdx + 2, StringComparison.Ordinal) >= 0)
            {
                error = $"Malformed range '{text}': multiple '..' separators.";
                return false;
            }

            string left = trimmed[..dotsIdx].Trim();
            string right = trimmed[(dotsIdx + 2)..].Trim();
            if (!TryParseSingle(fmt, left, out var qMin, out error)) return false;
            if (!TryParseSingle(fmt, right, out var qMax, out error)) return false;

            if (qMin.RationalDimension != qMax.RationalDimension)
            {
                error = $"Incompatible dimensions in range '{text}': '{left}' vs '{right}'.";
                return false;
            }
            if (qMin.SiValue > qMax.SiValue)
            {
                error = $"Invalid range '{text}': lower bound ({qMin}) exceeds upper bound ({qMax}).";
                return false;
            }

            double nomSi = qMin.SiValue + (qMax.SiValue - qMin.SiValue) * 0.5;
            if (!double.IsFinite(nomSi))
            {
                error = $"Range '{text}' overflows finite numeric bounds.";
                return false;
            }
            double halfSpan = (qMax.SiValue - qMin.SiValue) * 0.5;
            double tolPct = Math.Abs(nomSi) > 1e-12 ? (halfSpan / Math.Abs(nomSi)) * 100.0 : 0.0;
            var nomUnit = qMax.Unit ?? qMin.Unit;
            var nominal = nomUnit is not null
                ? Quantity.FromSiValue(nomSi, nomUnit, qMin.Scale, qMin.Spec)
                : new Quantity(nomSi, qMin.RationalDimension);
            range = new QuantityRange(nominal, qMin, qMax, tolPct, text);
            error = null;
            return true;
        }

        // 2. Tolerance syntax: "+/-", "±", or "+-"
        string? sep = trimmed.Contains("+/-", StringComparison.Ordinal) ? "+/-"
            : trimmed.Contains("±", StringComparison.Ordinal) ? "±"
            : trimmed.Contains("+-", StringComparison.Ordinal) ? "+-"
            : null;

        if (sep is not null)
        {
            int sepIdx = trimmed.IndexOf(sep, StringComparison.Ordinal);
            string basePart = trimmed[..sepIdx].Trim();
            string tolPart = trimmed[(sepIdx + sep.Length)..].Trim();
            if (tolPart.Length == 0)
            {
                error = $"Missing tolerance magnitude after '{sep}' in '{text}'.";
                return false;
            }
            if (!TryParseSingle(fmt, basePart, out var qBase, out error)) return false;

            if (tolPart.EndsWith('%'))
            {
                string pctNum = tolPart[..^1].Trim();
                if (!double.TryParse(pctNum, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) ||
                    !double.IsFinite(pct) || pct < 0 || pct > 100)
                {
                    error = $"Invalid percentage tolerance '{tolPart}' in '{text}'.";
                    return false;
                }
                double deltaSi = Math.Abs(qBase.SiValue) * (pct / 100.0);
                double minSi = qBase.SiValue - deltaSi;
                double maxSi = qBase.SiValue + deltaSi;
                if (!double.IsFinite(deltaSi) || !double.IsFinite(minSi) || !double.IsFinite(maxSi))
                {
                    error = $"Tolerance range '{text}' overflows finite numeric bounds.";
                    return false;
                }
                var qMin = MakeSameUnit(qBase, minSi);
                var qMax = MakeSameUnit(qBase, maxSi);
                range = new QuantityRange(qBase, qMin, qMax, pct, text);
                error = null;
                return true;
            }

            if (!TryParseSingle(fmt, tolPart, out var qDelta, out error)) return false;
            if (qDelta.RationalDimension != qBase.RationalDimension)
            {
                error = $"Incompatible tolerance dimension in '{text}': '{basePart}' vs '{tolPart}'.";
                return false;
            }
            if (qDelta.SiValue < 0)
            {
                error = $"Tolerance magnitude '{tolPart}' in '{text}' cannot be negative.";
                return false;
            }

            double absMinSi = qBase.SiValue - qDelta.SiValue;
            double absMaxSi = qBase.SiValue + qDelta.SiValue;
            if (!double.IsFinite(absMinSi) || !double.IsFinite(absMaxSi))
            {
                error = $"Tolerance range '{text}' overflows finite numeric bounds.";
                return false;
            }
            double absTolPct = Math.Abs(qBase.SiValue) > 1e-12 ? (qDelta.SiValue / Math.Abs(qBase.SiValue)) * 100.0 : 0.0;
            range = new QuantityRange(qBase, MakeSameUnit(qBase, absMinSi), MakeSameUnit(qBase, absMaxSi), absTolPct, text);
            error = null;
            return true;
        }

        // 3. Plain single quantity with optional default tolerance
        if (!TryParseSingle(fmt, trimmed, out var qSingle, out error)) return false;
        double defDeltaSi = Math.Abs(qSingle.SiValue) * (defaultTolerancePercent / 100.0);
        double defMinSi = qSingle.SiValue - defDeltaSi;
        double defMaxSi = qSingle.SiValue + defDeltaSi;
        if (!double.IsFinite(defMinSi) || !double.IsFinite(defMaxSi))
        {
            error = $"Quantity '{text}' overflows finite numeric bounds.";
            return false;
        }
        range = new QuantityRange(qSingle, MakeSameUnit(qSingle, defMinSi), MakeSameUnit(qSingle, defMaxSi), defaultTolerancePercent, text);
        error = null;
        return true;
    }

    private static Quantity MakeSameUnit(Quantity template, double siValue) =>
        template.Unit is not null
            ? Quantity.FromSiValue(siValue, template.Unit, template.Scale, template.Spec)
            : new Quantity(siValue, template.RationalDimension);

    private static bool TryParseSingle(QuantityTextFormat fmt, string text, out Quantity quantity, out string? error)
    {
        try
        {
            quantity = fmt.Parse(text);
            if (!double.IsFinite(quantity.SiValue))
            {
                quantity = default;
                error = $"Quantity '{text}' overflows finite range.";
                return false;
            }
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException or InvalidOperationException or ArgumentException or OverflowException)
        {
            quantity = default;
            error = ex.Message;
            return false;
        }
    }
}
