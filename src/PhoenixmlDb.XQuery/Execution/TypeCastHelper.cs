using System.Numerics;
using System.Text;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Serialization;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Functions;
using PhoenixmlDb.XQuery.Optimizer;

namespace PhoenixmlDb.XQuery.Execution;

/// <summary>
/// Helper for type casting and type checking operations.
/// </summary>
public static class TypeCastHelper
{
    private static readonly char[] XmlWhitespace = [' ', '\t', '\n', '\r'];

    /// <summary>
    /// Wraps date/time/dateTime/duration parsing to convert .NET exceptions into FORG0001.
    /// </summary>
    internal static T SafeParseDateType<T>(Func<T> parse, string typeName, string input)
    {
        try
        {
            return parse();
        }
        catch (XQueryRuntimeException) { throw; }
        catch (OverflowException ex)
        {
            // Well-formed but outside the supported range: FODT0002 for a duration, FODT0001
            // for a date/time (F&O 3.1 §10). It was FORG0001, "invalid lexical form", which the
            // value is not; .NET's "too large for an Int32" was the whole diagnostic.
            throw new XQueryRuntimeException(OverflowCodeFor(typeName),
                $"'{input}' is outside the range this processor supports for {typeName}", ex);
        }
        catch (Exception ex)
        {
            throw DateTimeLexicalError(ex, input, typeName);
        }
    }

    /// <summary>
    /// The error for a date or time whose lexical form the value type refused. The value types
    /// report a year past the supported range as a FormatException that names FODT0001;
    /// relabelled FORG0001 it read "invalid lexical form" for a well-formed date, with the right
    /// code only in the text (37 QT3 cases).
    /// </summary>
    internal static XQueryRuntimeException DateTimeLexicalError(Exception ex, string input, string typeName) =>
        ex.Message.StartsWith("FODT0001:", StringComparison.Ordinal)
            ? new XQueryRuntimeException("FODT0001",
                $"'{input}' is outside the range this processor supports for {typeName}", ex)
            : new XQueryRuntimeException("FORG0001", $"Cannot cast '{input}' to {typeName}: {ex.Message}");

    /// <summary>
    /// A float or double cast to xs:integer (F&amp;O 3.1 §19.1.2.2): NaN and ±INF have no integer
    /// value (FOCA0002); anything finite truncates, to a BigInteger past long's range, since
    /// xs:integer is unbounded.
    /// </summary>
    internal static object DoubleToInteger(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
            throw new XQueryRuntimeException("FOCA0002", $"{FormatNonFinite(d)} cannot be cast to xs:integer");
        return d >= long.MinValue && d < 9.2233720368547758e18 ? (long)d : (object)new BigInteger(Math.Truncate(d));
    }

    /// <summary>
    /// A float, double or wide integer cast to xs:decimal (F&amp;O 3.1 §19.1.2.2): NaN and ±INF are
    /// FOCA0002; a finite value beyond the decimals this implementation holds is FOCA0001.
    /// </summary>
    /// <summary>
    /// xs:decimal has one zero. A .NET decimal keeps the sign of zero (decimal.Parse("-0"),
    /// 0m * -1m, -0m), and the sign then reappears on promotion: -0m * -1e0 was +0 where
    /// 0 * -1e0 is -0 (QT3 orderBy29, whose xs:decimal data holds "-0").
    /// </summary>
    internal static decimal UnsignedZero(decimal m) => m == 0m ? 0m : m;

    internal static decimal DoubleToDecimal(double d)
    {
        if (double.IsNaN(d) || double.IsInfinity(d))
            throw new XQueryRuntimeException("FOCA0002", $"{FormatNonFinite(d)} cannot be cast to xs:decimal");
        try { return UnsignedZero((decimal)d); }
        catch (OverflowException ex)
        {
            throw new XQueryRuntimeException("FOCA0001",
                $"{d.ToString("R", System.Globalization.CultureInfo.InvariantCulture)} is too large for xs:decimal", ex);
        }
    }

    internal static decimal BigIntegerToDecimal(BigInteger bi)
    {
        try { return (decimal)bi; }
        catch (OverflowException ex)
        {
            throw new XQueryRuntimeException("FOCA0001", $"{bi} is too large for xs:decimal", ex);
        }
    }

    private static string FormatNonFinite(double d)
        => double.IsNaN(d) ? "NaN" : d > 0 ? "INF" : "-INF";

    /// <summary>The overflow error for a date/time or duration type (F&amp;O 3.1 §10).</summary>
    internal static string OverflowCodeFor(string typeName) =>
        typeName.Contains("uration", StringComparison.Ordinal) ? "FODT0002" : "FODT0001";

    private static string? OverflowCodeFor(ItemType type) => type switch
    {
        ItemType.Duration or ItemType.DayTimeDuration or ItemType.YearMonthDuration => "FODT0002",
        ItemType.Date or ItemType.DateTime or ItemType.Time or ItemType.GYear or ItemType.GYearMonth => "FODT0001",
        _ => null,
    };

    /// <summary>
    /// Strict type check for let/for bindings: the value must either be xs:untypedAtomic
    /// (implicit conversion) or already match the target atomic type. Numeric-to-numeric
    /// subtype promotion is permitted per function-conversion rules.
    /// </summary>
    public static void RequireAtomicTypeMatch(object? value, ItemType targetType, string context)
    {
        if (value is null) return;
        if (value is Xdm.XsUntypedAtomic) return;
        bool ok = targetType switch
        {
            ItemType.String or ItemType.AnyAtomicType => value is string,
            ItemType.AnyUri => value is Xdm.XsAnyUri or string,
            ItemType.Integer => value is long or int or short or byte or System.Numerics.BigInteger,
            ItemType.Decimal => value is decimal or long or int or short or byte or System.Numerics.BigInteger,
            ItemType.Double => value is double or long or int or decimal or System.Numerics.BigInteger,
            ItemType.Float => value is float or double or long or int or decimal,
            ItemType.Boolean => value is bool,
            ItemType.Date => value is Xdm.XsDate,
            ItemType.DateTime => value is Xdm.XsDateTime,
            ItemType.Time => value is Xdm.XsTime,
            ItemType.QName => value is PhoenixmlDb.Core.QName,
            _ => true
        };
        if (!ok)
            throw new XQueryRuntimeException("XPTY0004",
                $"{context}: value of type {value.GetType().Name} does not match declared {targetType}");
    }

    /// <summary>
    /// Strict SequenceType matching for variable declarations (let, declare variable).
    /// XQuery §3.8.1, §3.10.3: NO promotion, NO untypedAtomic casting — only subtype matching.
    /// Raises XPTY0004 on mismatch.
    /// </summary>
    public static void RequireSequenceTypeMatch(object? value, XdmSequenceType declaredType, string context,
        Func<NamespaceId, string?>? namespaceResolver = null, ISchemaProvider? schemaProvider = null)
    {
        var items = value switch
        {
            null => Array.Empty<object?>(),
            object?[] arr => arr,
            _ => new[] { value }
        };

        if (!MatchesType(items, declaredType, schemaProvider, namespaceResolver: namespaceResolver))
            throw new XQueryRuntimeException("XPTY0004",
                $"{context}: value does not match declared type {declaredType}" +
                $" (got {DescribeValueType(items)})");
    }

    /// <summary>Describes what a value actually was, for a type-mismatch message.</summary>
    private static string DescribeValueType(IReadOnlyList<object?> items) => items.Count switch
    {
        0 => "empty-sequence()",
        1 => XdmShape.TypeNameOf(items[0]),
        _ => $"a sequence of {items.Count} items",
    };

    /// <summary>
    /// Numeric type promotion: promotes a value to the target item type.
    /// Per XQuery 3.1 §3.1.5.3: xs:float/xs:double promotion from integer/decimal.
    /// Also handles xs:anyURI → xs:string promotion.
    /// </summary>
    public static object? PromoteNumeric(object? value, ItemType target)
    {
        if (value == null) return null;
        return target switch
        {
            ItemType.Double => Convert.ToDouble(value),
            ItemType.Float => Convert.ToSingle(value),
            ItemType.Decimal => Convert.ToDecimal(value),
            ItemType.String when value is Xdm.XsAnyUri uri => uri.Value,
            _ => value
        };
    }

    /// <summary>
    /// Whether <paramref name="ex"/>, thrown by <see cref="CastValue"/>, is an error the function
    /// conversion rules raise as it is. Casting xs:untypedAtomic to the required type is part of
    /// those rules (XPath 3.1 §3.1.5.2), so a value with no valid form in that type raises the
    /// cast's error: <c>local:f(&lt;a/&gt;)</c> for an xs:boolean parameter is FORG0001. The call
    /// sites kept the uncast value and reported XPTY0004 (QT3 K2-FunctionProlog-24). XPTY0004
    /// itself, a source type that cannot be cast at all, still falls through to the type check.
    /// </summary>
    internal static bool IsConversionCastError(Exception ex)
        => ex is XQueryRuntimeException { ErrorCode: not "XPTY0004" };

    /// <summary>
    /// The xs:decimal lexical form (XSD 1.1 §3.3.3): an optional sign, digits and one decimal point, with the
    /// surrounding whitespace the cast collapses. NumberStyles.Number, used before, also took group separators
    /// and a trailing sign: "1,000" and "5-" became 1000 and -5.
    /// </summary>
    internal const System.Globalization.NumberStyles DecimalLexicalStyles = System.Globalization.NumberStyles.AllowLeadingWhite
        | System.Globalization.NumberStyles.AllowTrailingWhite | System.Globalization.NumberStyles.AllowLeadingSign
        | System.Globalization.NumberStyles.AllowDecimalPoint;

    /// <summary>
    /// Casts <paramref name="value"/> to <paramref name="targetType"/>, translating the CLR
    /// conversion exceptions into the XQuery error codes the spec assigns.
    /// <para>
    /// The conversion primitives underneath (<c>Convert.To*</c>, <c>*.Parse</c>) throw
    /// <see cref="FormatException"/>, <see cref="InvalidCastException"/> and
    /// <see cref="OverflowException"/>. Those escaped the engine verbatim, so
    /// <c>xs:int('abc')</c> reported "The input string 'abc' was not in a correct format" —
    /// not an XQuery error at all, and unmatchable against any expected code. 536 QT3 cases
    /// were failing on raw CLR exceptions, ~300 of them through this method.
    /// </para>
    /// <para>
    /// The wrapper lives here rather than in <c>CastOperator.ExecuteAsync</c> because that is an
    /// <c>async IAsyncEnumerable</c> iterator, and C# forbids <c>yield return</c> inside a
    /// <c>try</c> with a <c>catch</c> — which is the likeliest reason this was never wrapped.
    /// Putting it here also covers the other eight callers.
    /// </para>
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1508")]
    public static object? CastValue(object? value, ItemType targetType)
    {
        try
        {
            return CastValueCore(value, targetType);
        }
        catch (FormatException ex)
        {
            // The lexical form is invalid for the target type: FORG0001, "invalid value for
            // cast/constructor".
            throw new XQueryRuntimeException("FORG0001",
                $"'{value}' is not a valid lexical value for {targetType}", ex);
        }
        catch (InvalidCastException ex)
        {
            // The SOURCE type has no conversion to the target at all — xs:date to a numeric,
            // say. That is a type error (XPTY0004), a different fault from a bad lexical form,
            // and the distinction is why this is not one blanket catch.
            throw new XQueryRuntimeException("XPTY0004",
                $"Cannot cast {value?.GetType().Name ?? "()"} to {targetType}", ex);
        }
        catch (OverflowException ex)
        {
            // Numeric overflow during conversion: FOCA0002; for a date/time or duration target,
            // FODT0001 / FODT0002. Range checks that the engine itself performs raise FORG0001
            // directly and never reach here.
            throw new XQueryRuntimeException(OverflowCodeFor(targetType) ?? "FOCA0002",
                $"Value out of range casting to {targetType}: {ex.Message}", ex);
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA1508")]
    private static object? CastValueCore(object? value, ItemType targetType)
    {
        if (value == null)
            return null;

        // xs:error — the empty union type (XSD 1.1): no value can ever be cast to xs:error
        if (targetType == ItemType.Error)
            throw new XQueryRuntimeException("FORG0001",
                "Cannot cast to xs:error — xs:error has no values");

        // Node/function/map/array target types: return the value unchanged (don't atomize)
        if (targetType.IsNodeKind() || targetType is ItemType.Item
            or ItemType.Map or ItemType.Array or ItemType.Function)
            return value;

        // Atomize XDM nodes before casting to atomic types
        value = QueryExecutionContext.Atomize(value);
        if (value == null)
            return null;

        // xs:untypedAtomic is treated as its string value for casting (XPath/XQuery spec §19.1)
        if (value is Xdm.XsUntypedAtomic untypedVal)
            value = untypedVal.Value;

        // XSD string subtypes: unwrap to plain string for casting purposes
        if (value is Xdm.XsTypedString typedStr)
            value = typedStr.Value;

        // A string is cast after whitespace normalization by the target's whiteSpace facet
        // (XPath 3.1 §19.2): collapse for every atomic type other than xs:string and
        // xs:untypedAtomic. The number parsers skip leading and trailing whitespace on their own,
        // the boolean and special-value matches did not: an element of a type derived from
        // xs:boolean holding "  true  " kept its value untyped (W3C type-expr-0201).
        if (value is string padded && targetType is not (ItemType.String or ItemType.UntypedAtomic or ItemType.AnyAtomicType))
            value = padded.Trim(XmlWhitespace);

        // Cross-type casting rejection per XQuery 3.1 casting table
        RejectInvalidCast(value, targetType);

        return targetType switch
        {
            ItemType.String => Functions.ConcatFunction.XQueryStringValue(value),
            ItemType.Integer => value switch
            {
                long l => l,
                int i => (long)i,
                BigInteger bi => bi >= long.MinValue && bi <= long.MaxValue ? (object)(long)bi : bi,
                bool b => b ? 1L : 0L,
                double d => DoubleToInteger(d),
                float f => DoubleToInteger(f),
                decimal m when m >= long.MinValue && m <= long.MaxValue => (long)m,
                decimal m => (BigInteger)m,
                string s => long.TryParse(s, out var r) ? r
                    : BigInteger.TryParse(s, out var bi2) ? (object)bi2
                    : throw new XQueryRuntimeException("FORG0001", $"Cannot cast '{s}' to xs:integer"),
                _ => Convert.ToInt64(value)
            },
            ItemType.Double => value switch
            {
                double d => d,
                string s when s == "INF" || s == "+INF" => double.PositiveInfinity,
                string s when s == "-INF" => double.NegativeInfinity,
                string s when s == "NaN" => double.NaN,
                string s => double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var r) ? r
                    : throw new XQueryRuntimeException("FORG0001", $"Cannot cast '{s}' to xs:double"),
                bool b => b ? 1.0 : 0.0,
                BigInteger bi => (double)bi,
                _ => Convert.ToDouble(value)
            },
            ItemType.Float => value switch
            {
                float f => f,
                BigInteger bi => (float)bi,
                string s when s == "INF" || s == "+INF" => float.PositiveInfinity,
                string s when s == "-INF" => float.NegativeInfinity,
                string s when s == "NaN" => float.NaN,
                string s => float.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var r) ? r
                    : throw new XQueryRuntimeException("FORG0001", $"Cannot cast '{s}' to xs:float"),
                _ => Convert.ToSingle(value)
            },
            ItemType.Decimal => value switch
            {
                decimal m => m,
                BigInteger bi => BigIntegerToDecimal(bi),
                double d => DoubleToDecimal(d),
                float f => DoubleToDecimal(f),
                string s => decimal.TryParse(s, DecimalLexicalStyles,
                    System.Globalization.CultureInfo.InvariantCulture, out var r) ? UnsignedZero(r)
                    : throw new XQueryRuntimeException("FORG0001", $"Cannot cast '{s}' to xs:decimal"),
                _ => Convert.ToDecimal(value)
            },
            ItemType.Boolean => value switch
            {
                bool b => b,
                string s when s is "true" or "1" => true,
                string s when s is "false" or "0" => false,
                string s => throw new XQueryRuntimeException("FORG0001", $"Cannot cast '{s}' to xs:boolean"),
                long l => l != 0,
                int i => i != 0,
                double d => d != 0 && !double.IsNaN(d),
                decimal m => m != 0,
                _ => QueryExecutionContext.EffectiveBooleanValue(value)
            },
            ItemType.QName => value is PhoenixmlDb.Core.QName ? value : ParseQName(value?.ToString() ?? ""),
            ItemType.AnyUri => value is Xdm.XsAnyUri ? value : new Xdm.XsAnyUri(value?.ToString() ?? ""),
            ItemType.UntypedAtomic => value is Xdm.XsUntypedAtomic ? value : new Xdm.XsUntypedAtomic(Functions.ConcatFunction.XQueryStringValue(value)),
            ItemType.AnyAtomicType => value, // No conversion needed
            // xs:numeric is a union of xs:double/xs:float/xs:decimal (and subtypes).
            // Casting to a union type yields the value typed as the matching member
            // type, so a value already numeric is preserved unchanged — including
            // derived-integer subtype tags (QT3 xs-numeric-013..017). Non-numeric
            // input (boolean, string, untypedAtomic) is cast to xs:double, the first
            // applicable member (xs-numeric-018).
            ItemType.Numeric => value switch
            {
                double or float or decimal or long or int or BigInteger
                    or Xdm.XsTypedInteger => value,
                bool b => b ? 1.0 : 0.0,
                string s when s == "INF" || s == "+INF" => double.PositiveInfinity,
                string s when s == "-INF" => double.NegativeInfinity,
                string s when s == "NaN" => double.NaN,
                string s => double.TryParse(s, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var r) ? r
                    : throw new XQueryRuntimeException("FORG0001", $"Cannot cast '{s}' to xs:numeric"),
                _ => Convert.ToDouble(value)
            },
            ItemType.Duration => value switch
            {
                Xdm.XsDuration d => d,
                TimeSpan ts => new Xdm.XsDuration(0, ts),
                YearMonthDuration ymd => new Xdm.XsDuration(ymd.TotalMonths, TimeSpan.Zero),
                string s => TypeCastHelper.SafeParseDateType(() => Xdm.XsDuration.Parse(s), "xs:duration", s),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:duration")
            },
            ItemType.YearMonthDuration => value switch
            {
                YearMonthDuration ymd => ymd,
                Xdm.XsDuration dur => new YearMonthDuration(dur.TotalMonths),
                TimeSpan => new YearMonthDuration(0), // dayTimeDuration has 0 months component
                string s => YearMonthDuration.Parse(s),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:yearMonthDuration")
            },
            ItemType.DayTimeDuration => value switch
            {
                TimeSpan ts => ts,
                Xdm.XsDuration dur => dur.DayTime,
                YearMonthDuration => TimeSpan.Zero, // yearMonthDuration has 0 days/time component
                string s => ParseDayTimeDuration(s),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:dayTimeDuration")
            },
            ItemType.DateTime => value switch
            {
                Xdm.XsDateTime xdt => xdt,
                DateTimeOffset dto => new Xdm.XsDateTime(dto, true),
                Xdm.XsDate xd => new Xdm.XsDateTime(
                    new DateTimeOffset(xd.Date.ToDateTime(TimeOnly.MinValue), xd.Timezone ?? TimeSpan.Zero),
                    xd.Timezone.HasValue),
                string s => TypeCastHelper.SafeParseDateType(() => Xdm.XsDateTime.Parse(s), "xs:dateTime", s),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:dateTime")
            },
            ItemType.Date => value switch
            {
                Xdm.XsDate xd => xd,
                Xdm.XsDateTime xdt => new Xdm.XsDate(DateOnly.FromDateTime(xdt.Value.DateTime), xdt.HasTimezone ? xdt.Value.Offset : null) { ExtendedYear = xdt.ExtendedYear },
                DateOnly d => new Xdm.XsDate(d, null),
                string s => TypeCastHelper.SafeParseDateType(() => Xdm.XsDate.Parse(s), "xs:date", s),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:date")
            },
            ItemType.Time => value switch
            {
                Xdm.XsTime xt => xt,
                Xdm.XsDateTime xdt => new Xdm.XsTime(TimeOnly.FromDateTime(xdt.Value.DateTime), xdt.HasTimezone ? xdt.Value.Offset : null, xdt.FractionalTicks),
                TimeOnly t => new Xdm.XsTime(t, null, (int)(t.Ticks % TimeSpan.TicksPerSecond)),
                string s => TypeCastHelper.SafeParseDateType(() => Xdm.XsTime.Parse(s), "xs:time", s),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:time")
            },
            ItemType.Base64Binary => value switch
            {
                PhoenixmlDb.Xdm.XdmValue v when v.Type == PhoenixmlDb.Xdm.XdmType.Base64Binary => v,
                PhoenixmlDb.Xdm.XdmValue v when v.Type == PhoenixmlDb.Xdm.XdmType.HexBinary =>
                    PhoenixmlDb.Xdm.XdmValue.Base64Binary((byte[])v.RawValue!),
                string s => PhoenixmlDb.Xdm.XdmValue.Base64Binary(Convert.FromBase64String(s.Trim())),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:base64Binary")
            },
            ItemType.HexBinary => value switch
            {
                PhoenixmlDb.Xdm.XdmValue v when v.Type == PhoenixmlDb.Xdm.XdmType.HexBinary => v,
                PhoenixmlDb.Xdm.XdmValue v when v.Type == PhoenixmlDb.Xdm.XdmType.Base64Binary =>
                    PhoenixmlDb.Xdm.XdmValue.HexBinary((byte[])v.RawValue!),
                string s => PhoenixmlDb.Xdm.XdmValue.HexBinary(Convert.FromHexString(s.Trim())),
                _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to xs:hexBinary")
            },
            ItemType.GYear => value switch
            {
                Xdm.XsGYear g => g,
                Xdm.XsDateTime dt => new Xdm.XsGYear(FormatGYear(dt.EffectiveYear, dt.HasTimezone ? dt.Value.Offset : (TimeSpan?)null)),
                Xdm.XsDate d => new Xdm.XsGYear(FormatGYear(d.EffectiveYear, d.Timezone)),
                string s => ParseGYear(s),
                // XQuery §19.1 permits casting to a gregorian type ONLY from xs:string,
                // xs:untypedAtomic, xs:date, xs:dateTime or the SAME gregorian type. Anything
                // else — a numeric, a boolean, xs:time, a duration, or a DIFFERENT gregorian
                // type — is a type error (XPTY0004). The catch-all below instead stringified the
                // operand and handed the text to the lexical parser, so
                // `xs:time("13:20:00-05:00") cast as xs:gYear` reported
                // "Invalid xs:gYear: '13:20:00-05:00'" (FORG0001): diagnosing a malformed
                // lexical form for a cast that was never legal in the first place. Same
                // fail-open shape as `_ => true` — the default arm accepting what it cannot
                // actually handle. Note the same-type arm is matched above, so listing every
                // gregorian type here is safe.
                int or long or double or float or decimal or System.Numerics.BigInteger
                    or bool or Xdm.XsTypedInteger or Xdm.XsTime or Xdm.XsDuration
                    or TimeSpan or Xdm.YearMonthDuration
                    or Xdm.XsGYearMonth or Xdm.XsGMonthDay or Xdm.XsGDay or Xdm.XsGMonth
                    => throw new XQueryRuntimeException("XPTY0004",
                        $"cast to xs:gYear requires an xs:string, xs:untypedAtomic, "
                        + "xs:date, xs:dateTime or xs:gYear operand"),
                _ => ParseGYear(value.ToString()!.Trim())
            },
            ItemType.GYearMonth => value switch
            {
                Xdm.XsGYearMonth g => g,
                Xdm.XsDateTime dt => new Xdm.XsGYearMonth(FormatGYearMonth(dt.EffectiveYear, dt.Value.Month, dt.HasTimezone ? dt.Value.Offset : (TimeSpan?)null)),
                Xdm.XsDate d => new Xdm.XsGYearMonth(FormatGYearMonth(d.EffectiveYear, d.Date.Month, d.Timezone)),
                string s => ParseGYearMonth(s),
                int or long or double or float or decimal or System.Numerics.BigInteger
                    or bool or Xdm.XsTypedInteger or Xdm.XsTime or Xdm.XsDuration
                    or TimeSpan or Xdm.YearMonthDuration
                    or Xdm.XsGYear or Xdm.XsGMonthDay or Xdm.XsGDay or Xdm.XsGMonth
                    => throw new XQueryRuntimeException("XPTY0004",
                        $"cast to xs:gYearMonth requires an xs:string, xs:untypedAtomic, "
                        + "xs:date, xs:dateTime or xs:gYearMonth operand"),
                _ => ParseGYearMonth(value.ToString()!.Trim())
            },
            ItemType.GMonthDay => value switch
            {
                Xdm.XsGMonthDay g => g,
                Xdm.XsDateTime dt => new Xdm.XsGMonthDay(FormatGMonthDay(dt.Value.Month, dt.Value.Day, dt.HasTimezone ? dt.Value.Offset : (TimeSpan?)null)),
                Xdm.XsDate d => new Xdm.XsGMonthDay(FormatGMonthDay(d.Date.Month, d.Date.Day, d.Timezone)),
                string s => ParseGMonthDay(s),
                int or long or double or float or decimal or System.Numerics.BigInteger
                    or bool or Xdm.XsTypedInteger or Xdm.XsTime or Xdm.XsDuration
                    or TimeSpan or Xdm.YearMonthDuration
                    or Xdm.XsGYear or Xdm.XsGYearMonth or Xdm.XsGDay or Xdm.XsGMonth
                    => throw new XQueryRuntimeException("XPTY0004",
                        $"cast to xs:gMonthDay requires an xs:string, xs:untypedAtomic, "
                        + "xs:date, xs:dateTime or xs:gMonthDay operand"),
                _ => ParseGMonthDay(value.ToString()!.Trim())
            },
            ItemType.GDay => value switch
            {
                Xdm.XsGDay g => g,
                Xdm.XsDateTime dt => new Xdm.XsGDay(FormatGDay(dt.Value.Day, dt.HasTimezone ? dt.Value.Offset : (TimeSpan?)null)),
                Xdm.XsDate d => new Xdm.XsGDay(FormatGDay(d.Date.Day, d.Timezone)),
                string s => ParseGDay(s),
                int or long or double or float or decimal or System.Numerics.BigInteger
                    or bool or Xdm.XsTypedInteger or Xdm.XsTime or Xdm.XsDuration
                    or TimeSpan or Xdm.YearMonthDuration
                    or Xdm.XsGYear or Xdm.XsGYearMonth or Xdm.XsGMonthDay or Xdm.XsGMonth
                    => throw new XQueryRuntimeException("XPTY0004",
                        $"cast to xs:gDay requires an xs:string, xs:untypedAtomic, "
                        + "xs:date, xs:dateTime or xs:gDay operand"),
                _ => ParseGDay(value.ToString()!.Trim())
            },
            ItemType.GMonth => value switch
            {
                Xdm.XsGMonth g => g,
                Xdm.XsDateTime dt => new Xdm.XsGMonth(FormatGMonth(dt.Value.Month, dt.HasTimezone ? dt.Value.Offset : (TimeSpan?)null)),
                Xdm.XsDate d => new Xdm.XsGMonth(FormatGMonth(d.Date.Month, d.Timezone)),
                string s => ParseGMonth(s),
                int or long or double or float or decimal or System.Numerics.BigInteger
                    or bool or Xdm.XsTypedInteger or Xdm.XsTime or Xdm.XsDuration
                    or TimeSpan or Xdm.YearMonthDuration
                    or Xdm.XsGYear or Xdm.XsGYearMonth or Xdm.XsGMonthDay or Xdm.XsGDay
                    => throw new XQueryRuntimeException("XPTY0004",
                        $"cast to xs:gMonth requires an xs:string, xs:untypedAtomic, "
                        + "xs:date, xs:dateTime or xs:gMonth operand"),
                _ => ParseGMonth(value.ToString()!.Trim())
            },
            _ => throw new XQueryRuntimeException("XPTY0004", $"Cannot cast to type {targetType}")
        };
    }

    private static TimeSpan ParseDayTimeDuration(string s)
    {
        var trimmed = s.Trim();
        var check = trimmed.StartsWith('-') ? trimmed[1..] : trimmed;
        if (check.StartsWith('P'))
        {
            var afterP = check[1..];
            var tIdx = afterP.IndexOf('T', StringComparison.Ordinal);
            // The part before 'T' (date part) must only contain digits and 'D' — no 'Y' or 'M'
            var datePart = tIdx >= 0 ? afterP[..tIdx] : afterP;
            if (datePart.Contains('Y', StringComparison.Ordinal) || datePart.Contains('M', StringComparison.Ordinal))
                throw new FormatException($"Invalid dayTimeDuration: contains year/month components");
        }
        // The lexical form is checked first, so a failure after it is a value too large for
        // TimeSpan (P9223372036854775807D): FODT0002, not an invalid lexical form.
        Functions.TypeConstructorFunction.ValidateDurationLexical(trimmed);
        try
        {
            return System.Xml.XmlConvert.ToTimeSpan(trimmed);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            throw new XQueryRuntimeException("FODT0002",
                $"'{trimmed}' is outside the range this processor supports for xs:dayTimeDuration", ex);
        }
    }

    /// <summary>
    /// Casts a lexical value to a built-in list type (xs:IDREFS, xs:NMTOKENS, xs:ENTITIES): a
    /// sequence of the member type, each item validated, and at least one item. Shared by
    /// <c>cast as</c> and the xs:IDREFS/NMTOKENS/ENTITIES constructor functions, which used to
    /// return plain unvalidated strings (QT3 CastAs-ListType-9..11).
    /// </summary>
    public static object?[] CastToListType(string lexical, string listTypeName, string memberTypeName)
    {
        var tokens = lexical.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
            throw new XQueryRuntimeException("FORG0001",
                $"'{lexical}' is not a valid xs:{listTypeName}: a list type requires at least one item.");
        var items = new object?[tokens.Length];
        for (var i = 0; i < tokens.Length; i++)
            items[i] = NormalizeStringSubtype(tokens[i], memberTypeName);
        return items;
    }

    public static Xdm.XsTypedString NormalizeStringSubtype(string value, string typeName)
    {
        // XSD whitespace facets: normalizedString = "replace", others = "collapse"
        string normalized = typeName switch
        {
            "normalizedString" => ReplaceWs(value),
            "token" or "language" or "Name" or "NCName" or "NMTOKEN"
                or "ID" or "IDREF" or "ENTITY" => CollapseWs(value),
            _ => value
        };
        // Lexical validation
        bool ok = typeName switch
        {
            "language" => System.Text.RegularExpressions.Regex.IsMatch(normalized, @"^[a-zA-Z]{1,8}(-[a-zA-Z0-9]{1,8})*$"),
            "Name" => IsValidXmlName(normalized),
            "NCName" or "ID" or "IDREF" or "ENTITY" => IsValidNCNameLex(normalized),
            "NMTOKEN" => IsValidNmtoken(normalized),
            _ => true
        };
        if (!ok)
            throw new XQueryRuntimeException("FORG0001", $"'{value}' is not a valid xs:{typeName}");
        return new Xdm.XsTypedString(normalized, typeName);
    }

    private static string ReplaceWs(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
            sb.Append(c is '\t' or '\n' or '\r' ? ' ' : c);
        return sb.ToString();
    }

    private static string CollapseWs(string s)
    {
        var replaced = ReplaceWs(s);
        // Collapse consecutive spaces and trim
        var sb = new System.Text.StringBuilder(replaced.Length);
        bool prevSpace = true; // trim leading
        foreach (var c in replaced)
        {
            if (c == ' ')
            {
                if (!prevSpace) { sb.Append(' '); prevSpace = true; }
            }
            else { sb.Append(c); prevSpace = false; }
        }
        // trim trailing
        while (sb.Length > 0 && sb[^1] == ' ') sb.Length--;
        return sb.ToString();
    }

    internal static bool IsStringSubtype(string typeName) => typeName is
        "normalizedString" or "token" or "language" or "NMTOKEN"
        or "Name" or "NCName" or "ID" or "IDREF" or "ENTITY";

    /// <summary>
    /// True when <paramref name="sub"/> is the same as or derived-by-restriction from
    /// <paramref name="super"/> in the XSD string-type hierarchy. The hierarchy:
    /// <list type="bullet">
    ///   <item>string → normalizedString → token → language</item>
    ///   <item>string → normalizedString → token → NMTOKEN</item>
    ///   <item>string → normalizedString → token → Name → NCName → ID/IDREF/ENTITY</item>
    /// </list>
    /// Returns false when sub is at the same depth or shallower (a wider type).
    /// Used by <see cref="IsSequenceTypeSubtypeOf"/> for function return-type
    /// covariance checks.
    /// </summary>
    private static bool IsStringSubtypeOf(string sub, string super)
    {
        if (sub == super) return true;
        // Walk parent links until we find super or hit string.
        var current = sub;
        while (current != null)
        {
            current = StringTypeParent(current);
            if (current == super) return true;
        }
        return false;
    }

    private static string? StringTypeParent(string typeName) => typeName switch
    {
        "normalizedString" => "string",
        "token" => "normalizedString",
        "language" => "token",
        "NMTOKEN" => "token",
        "Name" => "token",
        "NCName" => "Name",
        "ID" => "NCName",
        "IDREF" => "NCName",
        "ENTITY" => "NCName",
        _ => null
    };

    internal static bool IsValidNCNameLex(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (!(char.IsLetter(s[0]) || s[0] == '_')) return false;
        for (int i = 1; i < s.Length; i++)
        {
            var c = s[i];
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_')) return false;
        }
        return true;
    }

    private static bool IsValidXmlName(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        if (!(char.IsLetter(s[0]) || s[0] == '_' || s[0] == ':')) return false;
        for (int i = 1; i < s.Length; i++)
        {
            var c = s[i];
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' || c == ':')) return false;
        }
        return true;
    }

    private static bool IsValidNmtoken(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var c in s)
            if (!(char.IsLetterOrDigit(c) || c == '.' || c == '-' || c == '_' || c == ':')) return false;
        return true;
    }

    public static void ValidateIntegerSubtype(long value, string typeName)
    {
        bool valid = typeName switch
        {
            "long" => true, // xs:long = full long range
            "int" => value >= int.MinValue && value <= int.MaxValue,
            "short" => value >= short.MinValue && value <= short.MaxValue,
            "byte" => value >= sbyte.MinValue && value <= sbyte.MaxValue,
            "unsignedLong" => value >= 0,
            "unsignedInt" => value >= 0 && value <= uint.MaxValue,
            "unsignedShort" => value >= 0 && value <= ushort.MaxValue,
            "unsignedByte" => value >= 0 && value <= byte.MaxValue,
            "positiveInteger" => value > 0,
            "nonNegativeInteger" => value >= 0,
            "negativeInteger" => value < 0,
            "nonPositiveInteger" => value <= 0,
            _ => true
        };
        if (!valid)
            throw new XQueryRuntimeException("FORG0001",
                $"Value {value} is out of range for xs:{typeName}");
    }

    /// <summary>
    /// Validates an out-of-long-range BigInteger value against an xs:integer subtype.
    /// Only xs:integer (unbounded), xs:nonNegativeInteger, xs:nonPositiveInteger,
    /// xs:positiveInteger, xs:negativeInteger, and xs:unsignedLong admit values outside
    /// the long range. All bounded long-or-smaller subtypes reject such values.
    /// </summary>
    public static void ValidateIntegerSubtype(BigInteger value, string typeName)
    {
        // The unbounded xs:integer subtypes — only their sign matters.
        bool valid = typeName switch
        {
            "integer" => true,
            "nonNegativeInteger" => value >= 0,
            "positiveInteger" => value > 0,
            "nonPositiveInteger" => value <= 0,
            "negativeInteger" => value < 0,
            // xs:unsignedLong: 0 ≤ value ≤ 2^64 - 1. BigInteger can exceed long.MaxValue for
            // values in (long.MaxValue, 2^64 - 1].
            "unsignedLong" => value >= 0 && value <= ulong.MaxValue,
            // All other subtypes (long, int, short, byte, unsignedInt, unsignedShort, unsignedByte)
            // are fully bounded within long.Range — any BigInteger outside long.Range is invalid.
            _ => false
        };
        if (!valid)
            throw new XQueryRuntimeException("FORG0001",
                $"Value {value} is out of range for xs:{typeName}");
    }

    private static void RejectInvalidCast(object value, ItemType target)
    {
        // String can cast to anything — no rejection
        if (value is string) return;
        // AnyAtomicType accepts all atomic values
        if (target == ItemType.AnyAtomicType) return;
        // Numeric → non-numeric/non-string targets (except boolean)
        bool isNumeric = value is int or long or double or float or decimal or BigInteger;
        if (isNumeric && target is ItemType.Duration or ItemType.YearMonthDuration
            or ItemType.DayTimeDuration or ItemType.DateTime or ItemType.Date or ItemType.Time
            or ItemType.GYear or ItemType.GYearMonth or ItemType.GMonthDay or ItemType.GDay
            or ItemType.GMonth or ItemType.QName or ItemType.AnyUri
            or ItemType.Base64Binary or ItemType.HexBinary)
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast {value.GetType().Name} to {target}");
        // Boolean → date/time/duration/binary targets
        if (value is bool && target is ItemType.Duration or ItemType.YearMonthDuration
            or ItemType.DayTimeDuration or ItemType.DateTime or ItemType.Date or ItemType.Time
            or ItemType.GYear or ItemType.GYearMonth or ItemType.GMonthDay or ItemType.GDay
            or ItemType.GMonth or ItemType.QName or ItemType.AnyUri
            or ItemType.Base64Binary or ItemType.HexBinary)
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast xs:boolean to {target}");
        // Duration → numeric/boolean/QName/anyURI/binary targets
        bool isDuration = value is TimeSpan or Xdm.YearMonthDuration or Xdm.XsDuration;
        if (isDuration && target is ItemType.Integer or ItemType.Double or ItemType.Float
            or ItemType.Decimal or ItemType.Boolean or ItemType.QName or ItemType.AnyUri
            or ItemType.Base64Binary or ItemType.HexBinary
            or ItemType.DateTime or ItemType.Date or ItemType.Time
            or ItemType.GYear or ItemType.GYearMonth or ItemType.GMonthDay or ItemType.GDay or ItemType.GMonth)
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast duration to {target}");
        // Date/time → numeric/boolean/QName/anyURI/binary/duration targets
        bool isDateTime = value is Xdm.XsDateTime or Xdm.XsDate or Xdm.XsTime
            or DateTimeOffset or DateOnly or TimeOnly;
        if (isDateTime && target is ItemType.Integer or ItemType.Double or ItemType.Float
            or ItemType.Decimal or ItemType.Boolean or ItemType.QName or ItemType.AnyUri
            or ItemType.Base64Binary or ItemType.HexBinary
            or ItemType.Duration or ItemType.YearMonthDuration or ItemType.DayTimeDuration)
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast date/time to {target}");
        // QName → anything except string/untypedAtomic
        if (value is QName && target is not (ItemType.String or ItemType.UntypedAtomic or ItemType.QName))
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast xs:QName to {target}");
        // anyURI → only string/untypedAtomic/anyURI
        if (value is Xdm.XsAnyUri && target is not (ItemType.String or ItemType.UntypedAtomic or ItemType.AnyUri))
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast xs:anyURI to {target}");
        // g-types → only string/untypedAtomic/same-type/date/dateTime
        bool isGType = value is Xdm.XsGYear or Xdm.XsGYearMonth or Xdm.XsGMonthDay or Xdm.XsGDay or Xdm.XsGMonth;
        if (isGType && target is ItemType.Integer or ItemType.Double or ItemType.Float
            or ItemType.Decimal or ItemType.Boolean or ItemType.QName or ItemType.AnyUri
            or ItemType.Base64Binary or ItemType.HexBinary
            or ItemType.Duration or ItemType.YearMonthDuration or ItemType.DayTimeDuration
            or ItemType.DateTime or ItemType.Date or ItemType.Time)
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast g-type to {target}");
        // base64Binary/hexBinary → only string/untypedAtomic/base64Binary/hexBinary
        bool isBinary = value is PhoenixmlDb.Xdm.XdmValue xv2
            && (xv2.Type == PhoenixmlDb.Xdm.XdmType.Base64Binary || xv2.Type == PhoenixmlDb.Xdm.XdmType.HexBinary);
        if (isBinary && target is not (ItemType.String or ItemType.UntypedAtomic
            or ItemType.Base64Binary or ItemType.HexBinary or ItemType.AnyAtomicType))
            throw new XQueryRuntimeException("XPTY0004", $"Cannot cast binary to {target}");
    }

    private static void ValidateGTypeYear(string s)
    {
        // Extract the year digits and check for overflow
        var start = s.StartsWith('-') ? 1 : 0;
        var end = start;
        while (end < s.Length && char.IsDigit(s[end])) end++;
        var yearStr = s[start..end];
        if (yearStr.Length > 9 || (yearStr.Length >= 5 && !long.TryParse(yearStr, out var y)))
            throw new XQueryRuntimeException("FODT0001", $"Overflow in xs:gYear value: '{s}'");
        // Per XSD 1.1, year 0000 represents 1 BCE and is valid. XSD 1.0 excluded it; we follow
        // XSD 1.1 since that is the XQuery/XPath 3.1+ default. See QT3 cbcl-castable-gYear-002..
    }

    private static void ValidateGTypeMonth(string monthStr)
    {
        if (int.TryParse(monthStr, out var m) && (m < 1 || m > 12))
            throw new XQueryRuntimeException("FORG0001", $"Invalid month: {monthStr}");
    }

    private static void ValidateGTypeDay(string dayStr)
    {
        if (int.TryParse(dayStr, out var d) && (d < 1 || d > 31))
            throw new XQueryRuntimeException("FORG0001", $"Invalid day: {dayStr}");
    }

    private static string FormatTz(DateTimeOffset dto, bool hasTz) =>
        hasTz ? (dto.Offset == TimeSpan.Zero ? "Z" : dto.ToString("zzz", System.Globalization.CultureInfo.InvariantCulture)) : "";

    private static string FormatGYear(long year, TimeSpan? tz)
    {
        var sb = new System.Text.StringBuilder(16);
        if (year < 0) { sb.Append('-'); sb.Append((-year).ToString("D4", System.Globalization.CultureInfo.InvariantCulture)); }
        else sb.Append(year.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
        Xdm.XsDate.AppendTimezone(sb, tz);
        return sb.ToString();
    }
    private static string FormatGYearMonth(long year, int month, TimeSpan? tz)
    {
        var sb = new System.Text.StringBuilder(20);
        if (year < 0) { sb.Append('-'); sb.Append((-year).ToString("D4", System.Globalization.CultureInfo.InvariantCulture)); }
        else sb.Append(year.ToString("D4", System.Globalization.CultureInfo.InvariantCulture));
        sb.Append('-');
        sb.Append(month.ToString("D2", System.Globalization.CultureInfo.InvariantCulture));
        Xdm.XsDate.AppendTimezone(sb, tz);
        return sb.ToString();
    }
    private static string FormatGMonthDay(int month, int day, TimeSpan? tz)
    { var sb = new System.Text.StringBuilder(16); sb.Append("--"); sb.Append(month.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)); sb.Append('-'); sb.Append(day.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)); Xdm.XsDate.AppendTimezone(sb, tz); return sb.ToString(); }
    private static string FormatGDay(int day, TimeSpan? tz)
    { var sb = new System.Text.StringBuilder(12); sb.Append("---"); sb.Append(day.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)); Xdm.XsDate.AppendTimezone(sb, tz); return sb.ToString(); }
    private static string FormatGMonth(int month, TimeSpan? tz)
    { var sb = new System.Text.StringBuilder(12); sb.Append("--"); sb.Append(month.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)); Xdm.XsDate.AppendTimezone(sb, tz); return sb.ToString(); }

    // gYearMonth: -?YYYY-MM(Z|(+|-)hh:mm)?
    private static Xdm.XsGYearMonth ParseGYearMonth(string s)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^-?\d{4,}-\d{2}(Z|[+-]\d{2}:\d{2})?$"))
            throw new XQueryRuntimeException("FORG0001", $"Invalid xs:gYearMonth: '{s}'");
        ValidateGTypeYear(s);
        // Validate month 01-12
        var dashIdx = s.StartsWith('-') ? s.IndexOf('-', 1) : s.IndexOf('-');
        if (dashIdx > 0)
        {
            var monthStr = s.Substring(dashIdx + 1, 2);
            if (int.TryParse(monthStr, out var month) && (month < 1 || month > 12))
                throw new XQueryRuntimeException("FORG0001", $"Invalid month in xs:gYearMonth: '{s}'");
        }
        // XSD 1.1 canonical form: "-0000-MM" → "0000-MM" (year 0 has no sign)
        if (s.StartsWith("-0000-", StringComparison.Ordinal))
            s = s[1..];
        return new Xdm.XsGYearMonth(s);
    }

    // gYear: -?YYYY(Z|(+|-)hh:mm)?
    private static Xdm.XsGYear ParseGYear(string s)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^-?\d{4,}(Z|[+-]\d{2}:\d{2})?$"))
            throw new XQueryRuntimeException("FORG0001", $"Invalid xs:gYear: '{s}'");
        // Validate year is in representable range
        ValidateGTypeYear(s);
        // XSD 1.1 canonical form: "-0000(...)" → "0000(...)" (year 0 has no sign)
        if (s.StartsWith("-0000", StringComparison.Ordinal))
            s = s[1..];
        return new Xdm.XsGYear(s);
    }

    // gMonthDay: --MM-DD(Z|(+|-)hh:mm)?
    private static Xdm.XsGMonthDay ParseGMonthDay(string s)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^--\d{2}-\d{2}(Z|[+-]\d{2}:\d{2})?$"))
            throw new XQueryRuntimeException("FORG0001", $"Invalid xs:gMonthDay: '{s}'");
        ValidateGTypeMonth(s[2..4]);
        ValidateGTypeDay(s[5..7]);
        return new Xdm.XsGMonthDay(s);
    }

    // gDay: ---DD(Z|(+|-)hh:mm)?
    private static Xdm.XsGDay ParseGDay(string s)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^---\d{2}(Z|[+-]\d{2}:\d{2})?$"))
            throw new XQueryRuntimeException("FORG0001", $"Invalid xs:gDay: '{s}'");
        ValidateGTypeDay(s[3..5]);
        return new Xdm.XsGDay(s);
    }

    // gMonth: --MM(Z|(+|-)hh:mm)?
    private static Xdm.XsGMonth ParseGMonth(string s)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(s, @"^--\d{2}(Z|[+-]\d{2}:\d{2})?$"))
            throw new XQueryRuntimeException("FORG0001", $"Invalid xs:gMonth: '{s}'");
        return new Xdm.XsGMonth(s);
    }

    /// <summary>Whether <see cref="ParseQName"/> reads <paramref name="s"/> as a name with a prefix.</summary>
    internal static bool IsPrefixedQName(string s)
    {
        var trimmed = s.Trim();
        var colon = trimmed.IndexOf(':', StringComparison.Ordinal);
        return colon > 0 && IsValidNCNameLex(trimmed[..colon]) && IsValidNCNameLex(trimmed[(colon + 1)..]);
    }

    private static QName ParseQName(string s)
    {
        // Per XML Namespaces, a lexical QName is either an NCName or prefix:NCName.
        // The validation here rejects non-QName strings (e.g. "aGVsbG8=") so that
        // `castable as xs:QName` returns false for invalid lexical forms.
        var trimmed = s.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new XQueryRuntimeException("FORG0001", "Cannot cast empty string to xs:QName");

        var colonIdx = trimmed.IndexOf(':', StringComparison.Ordinal);
        if (colonIdx > 0)
        {
            var prefix = trimmed[..colonIdx];
            var localName = trimmed[(colonIdx + 1)..];
            if (!IsValidNCNameLex(prefix) || !IsValidNCNameLex(localName))
                throw new XQueryRuntimeException("FORG0001",
                    $"'{s}' is not a valid lexical xs:QName");
            var nsId = new NamespaceId((uint)Math.Abs(prefix.GetHashCode()));
            return new QName(nsId, localName, prefix);
        }
        if (!IsValidNCNameLex(trimmed))
            throw new XQueryRuntimeException("FORG0001",
                $"'{s}' is not a valid lexical xs:QName");
        return new QName(NamespaceId.None, trimmed);
    }

    /// <summary>
    /// The local name of a document's element child. Only fn:parse-xml caches it on the
    /// document; a constructed document (<c>document { }</c>) or a loaded source file leaves the
    /// cache empty, so <c>document-node(element(Root))</c> rejected them (QT3 NodeTest004).
    /// The element itself is resolved through the query's node provider when the cache is empty.
    /// </summary>
    private static string? DocumentElementLocalName(Xdm.Nodes.XdmDocument doc, Func<NodeId, XdmNode?>? nodeResolver)
    {
        if (doc.DocumentElementLocalName is { } cached)
            return cached;
        if (DocumentElementOf(doc, nodeResolver) is { } element)
            return element.LocalName;
        return null;
    }

    /// <summary>
    /// The element child of <paramref name="doc"/>, read in the document's own store; a document no
    /// store holds uses <paramref name="nodeResolver"/>. It was read through the caller's resolver,
    /// which has other nodes under the same ids for a document of another store.
    /// </summary>
    private static Xdm.Nodes.XdmElement? DocumentElementOf(Xdm.Nodes.XdmDocument doc, Func<NodeId, XdmNode?>? nodeResolver)
    {
        if (doc.DocumentElement is not { } elementId)
            return null;
        return (doc.Store is { } own ? own.GetNode(elementId) : nodeResolver?.Invoke(elementId)) as Xdm.Nodes.XdmElement;
    }

    /// <summary>
    /// Whether the name of a node (its local name and the namespace id of its own store) matches a
    /// name of a type: <paramref name="testLocal"/>, and <paramref name="testNamespace"/> when it is
    /// not null (null = any namespace; "" = no namespace). The URI is read in the node's own store;
    /// it was read through the caller's resolver, which gives another URI for the same id in
    /// another store, and with no resolver the namespace was not checked. A node no store holds
    /// keeps the caller's resolver, and is not checked without one, as before.
    /// </summary>
    internal static bool NameMatches(XdmNode node, string localName, NamespaceId ns, string? testLocal, string? testNamespace,
        Func<NamespaceId, string?>? namespaceResolver)
    {
        if (testLocal != null && localName != testLocal)
            return false;
        if (testNamespace == null)
            return true;
        if (testNamespace.Length == 0 || ns == NamespaceId.None)
            return testNamespace.Length == 0 && ns == NamespaceId.None;
        var uri = NameUri(node, ns, namespaceResolver);
        return uri == null || uri == testNamespace;
    }

    /// <summary>
    /// The URI of the namespace id <paramref name="ns"/> of <paramref name="node"/>: from the node's own
    /// store, where an id the store does not know is FODC0002, as when such a node is copied
    /// (<see cref="ForeignTreeImporter"/>); for a node no store holds, from the caller's resolver, or
    /// null without one.
    /// </summary>
    private static string? NameUri(XdmNode node, NamespaceId ns, Func<NamespaceId, string?>? namespaceResolver)
    {
        if (ns == NamespaceId.None)
            return "";
        if (node.Store is { } own)
            return own.GetNamespaceUri(ns)
                ?? throw new XQueryRuntimeException("FODC0002",
                    $"Node {node} is from another node store, which does not know its namespace id {ns.Value}.");
        return namespaceResolver is null ? null : namespaceResolver(ns) ?? "";
    }

    /// <summary>
    /// Whether an atomic item is an instance of a simple type declared by an imported schema.
    /// A union holds an item that is an instance of any of its members (XQuery 3.1 §2.5.5.2).
    /// A schema-declared atomic type is a restriction, so only a value annotated with it could be
    /// an instance, and this engine does not annotate atomic values with schema types. A list type
    /// is not an item type at all.
    /// </summary>
    internal static bool MatchesSchemaSimpleType(object item, string? namespaceUri, string localName,
        ISchemaProvider? schemaProvider)
    {
        // Answering without the schema would silently accept any atomic value, so a check that
        // cannot see the type fails loudly instead.
        if (schemaProvider?.GetSchemaSimpleType(namespaceUri, localName) is not { } simpleType)
            throw new XQueryRuntimeException("XPST0051",
                $"Q{{{namespaceUri}}}{localName} is not a simple type declared by an imported schema");
        switch (simpleType.Variety)
        {
            case SchemaSimpleTypeVariety.Union when !simpleType.IsPureUnion:
                throw new XQueryRuntimeException("XPST0051",
                    $"Q{{{namespaceUri}}}{localName} is a union derived by restriction or with non-atomic members, " +
                    "so it is not a generalized atomic type and cannot be used as an item type");
            case SchemaSimpleTypeVariety.Union:
                foreach (var member in simpleType.MemberTypes)
                {
                    if (member.IsBuiltIn)
                    {
                        if (BuiltInSequenceType(member.LocalName) is { } builtIn
                            && MatchesType([item], builtIn))
                            return true;
                    }
                    else if (MatchesSchemaSimpleType(item, member.NamespaceUri, member.LocalName, schemaProvider))
                    {
                        return true;
                    }
                }
                return false;
            case SchemaSimpleTypeVariety.List:
                throw new XQueryRuntimeException("XPST0051",
                    $"Q{{{namespaceUri}}}{localName} is a list type, which is not an item type");
            default:
                // An atomic type: a restriction, so only a value that was made as one (by a
                // cast, a constructor function, or the atomization of a validated node) is an
                // instance, of that type and of every schema type it is derived from.
                return TryGetSchemaType(item, out var tag)
                    && ((tag.LocalName == localName && (tag.NamespaceUri ?? "") == (namespaceUri ?? ""))
                        || schemaProvider.IsSchemaSimpleTypeDerivedFrom(tag.NamespaceUri, tag.LocalName, namespaceUri, localName));
        }
    }

    /// <summary>The schema-defined atomic type a value was made as.</summary>
    internal sealed record SchemaTypeTag(string? NamespaceUri, string LocalName);

    // The schema-defined type of an atomic value, by the identity of the value's object. A value
    // is a boxed CLR value or a string here, and the engine has no wrapper that could carry a
    // type name through every operator. The entry belongs to the one object a cast produced: it
    // travels with it through variables, parameters and sequences, and a value computed from it
    // (the sum of two sizes) is a new object with no entry, which is what the type rules say.
    // Weak, so an entry lives as long as its value.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, SchemaTypeTag> s_schemaTypes = new();

    /// <summary>
    /// <paramref name="value"/> as an instance of the schema-defined atomic type: a copy of it
    /// that carries the type. A value that cannot be copied is returned as it is, without one.
    /// </summary>
    internal static object? WithSchemaType(object? value, string? namespaceUri, string localName)
    {
        object? own = value switch
        {
            null or object?[] => null,
            // string.Empty is one shared object: it cannot carry a type of its own.
            string { Length: > 0 } text => new string(text.AsSpan()),
            ValueType => System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(value),
            _ => null,
        };
        if (own is null)
            return value;
        s_schemaTypes.AddOrUpdate(own, new SchemaTypeTag(namespaceUri, localName));
        return own;
    }

    /// <summary>The schema-defined atomic type <paramref name="value"/> was made as, if any.</summary>
    internal static bool TryGetSchemaType(object? value, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SchemaTypeTag? tag)
    {
        tag = null;
        return value is not null and not object?[] && s_schemaTypes.TryGetValue(value, out tag);
    }

    /// <summary>
    /// Casts to a built-in atomic type, honouring derived-integer ranges and tags and derived-string
    /// normalization, as <c>cast as xs:NAME</c> does.
    /// </summary>
    /// <summary>
    /// Casts a lexical QName to xs:QName, resolving its prefix against the context's in-scope
    /// namespace bindings and the predeclared prefixes; FONS0004 if the prefix is unbound. An
    /// unprefixed name is in no namespace.
    /// </summary>
    /// <summary>The in-scope prefix bindings of <paramref name="context"/>, plus the predeclared ones.</summary>
    internal static Func<string, string?> PrefixResolverFor(QueryExecutionContext? context) => prefix =>
    {
        if (context?.PrefixNamespaceBindings?.TryGetValue(prefix, out var bound) == true && !string.IsNullOrEmpty(bound))
            return bound;
        return PredeclaredPrefix(prefix);
    };

    private static string? PredeclaredPrefix(string prefix) => prefix switch
    {
        "fn" => "http://www.w3.org/2005/xpath-functions",
        "xs" => "http://www.w3.org/2001/XMLSchema",
        "xsi" => "http://www.w3.org/2001/XMLSchema-instance",
        "math" => "http://www.w3.org/2005/xpath-functions/math",
        "phx" => "https://schemas.phoenixml.dev/2026/functions",
        "map" => "http://www.w3.org/2005/xpath-functions/map",
        "array" => "http://www.w3.org/2005/xpath-functions/array",
        "err" => "http://www.w3.org/2005/xqt-errors",
        "local" => "http://www.w3.org/2005/xquery-local-functions",
        "xml" => "http://www.w3.org/XML/1998/namespace",
        _ => null
    };

    internal static Core.QName CastStringToQName(string lexical, QueryExecutionContext? context)
    {
        var s = lexical.Trim();
        if (s.Length == 0)
            throw new XQueryRuntimeException("FORG0001", "Cannot cast empty string to xs:QName");
        var colonIdx = s.IndexOf(':', StringComparison.Ordinal);
        if (colonIdx <= 0)
        {
            if (!IsValidNCNameLex(s))
                throw new XQueryRuntimeException("FORG0001", $"'{s}' is not a valid lexical xs:QName");
            return new Core.QName(Core.NamespaceId.None, s);
        }
        var prefix = s[..colonIdx];
        var localName = s[(colonIdx + 1)..];
        if (!IsValidNCNameLex(prefix) || !IsValidNCNameLex(localName))
            throw new XQueryRuntimeException("FORG0001", $"'{s}' is not a valid lexical xs:QName");
        var nsUri = PrefixResolverFor(context)(prefix);
        if (string.IsNullOrEmpty(nsUri))
            throw new XQueryRuntimeException("FONS0004", $"No namespace binding for prefix '{prefix}' in cast as xs:QName");
        var nsId = new Core.NamespaceId((uint)Math.Abs(nsUri.GetHashCode()));
        return new Core.QName(nsId, localName, prefix) { RuntimeNamespace = nsUri };
    }

    /// <summary>
    /// xs:dateTimeStamp is xs:dateTime with a REQUIRED timezone. The parser models it as
    /// ItemType.DateTime, so a cast to it produced a dateTime and the timezone requirement was
    /// enforced only by the xs:dateTimeStamp() constructor function: `'2020-01-01T00:00:00'
    /// castable as xs:dateTimeStamp` was true, and `cast as` returned a value without one.
    /// </summary>
    internal static void ValidateDateTimeStamp(object? castResult, string? typeLocalName)
    {
        if (typeLocalName == "dateTimeStamp" && castResult is Xdm.XsDateTime { HasTimezone: false })
            throw new XQueryRuntimeException("FORG0001", "xs:dateTimeStamp requires a timezone component");
    }

    internal static object? CastToBuiltIn(object? value, XdmSequenceType target, QueryExecutionContext? context = null)
    {
        // xs:QName and xs:NOTATION are namespace-sensitive: a lexical form resolves its prefix
        // in the static context. Without one here, a schema type derived from xs:QName reached
        // CastValue and crashed (QT3 qname-cast-*, CastAs-UnionType-10..33: NullReference).
        if (target.ItemType is ItemType.QName or ItemType.Notation && value is string or Xdm.XsUntypedAtomic)
            return CastStringToQName(value is Xdm.XsUntypedAtomic ua ? ua.Value : (string)value, context);
        // xs:QName and xs:NOTATION (and the types derived from it) cast to a NOTATION type
        // (XPath 3.1 §19.1, the casting table): the value is the same expanded name. It was
        // "Cannot cast xs:QName to Notation".
        if (target.ItemType is ItemType.Notation && value is PhoenixmlDb.Core.QName)
            return value;
        var result = CastValue(value, target.ItemType);
        // Validate integer subtype ranges (long, int, unsignedLong, etc. — xs:integer has no bound).
        // Use LocalTypeName so xs:int (prefixed) and int (unprefixed via xpath-default-namespace)
        // both validate; UnprefixedTypeName is reserved for the XSLT XPST0051 contract.
        var typeLocalName = target.LocalTypeName ?? target.UnprefixedTypeName;
        if (typeLocalName != null && result is long l)
            ValidateIntegerSubtype(l, typeLocalName);
        else if (typeLocalName != null && result is BigInteger bi)
            ValidateIntegerSubtype(bi, typeLocalName);
        ValidateDateTimeStamp(result, typeLocalName);
        // A cast to xs:dateTimeStamp gives a value of that type; a cast to xs:dateTime gives an
        // xs:dateTime, also from an xs:dateTimeStamp (Core's XsDateTime.IsDateTimeStamp).
        if (result is Xdm.XsDateTime castDateTime)
            result = castDateTime with { IsDateTimeStamp = typeLocalName == "dateTimeStamp" };
        // Tag the result with its derived-integer subtype so its dynamic type is the
        // cast target (xs:short, xs:long, …), not bare xs:integer. This makes
        // `xs:long(120) cast as xs:short instance of xs:short` hold, matching the
        // tagging performed by the xs:short(...) etc. constructor functions. Untagged
        // integers (literals, arithmetic, xs:integer cast) remain bare xs:integer.
        if (target.DerivedIntegerType is { } derivedInt && derivedInt != "integer"
            && result is long dl)
            result = new Xdm.XsTypedInteger(dl, derivedInt);
        // A value beyond the range of long (xs:unsignedLong up to 2^64-1, the unbounded
        // subtypes) cannot be an XsTypedInteger; its type is kept with the value itself. It
        // was a bare xs:integer, so `xs:unsignedLong('18446744073709551615') instance of
        // xs:unsignedLong` was false.
        else if (target.DerivedIntegerType is { } bigDerived && bigDerived != "integer"
            && result is BigInteger big)
            result = TagBigDerivedInteger(big, bigDerived);
        // Normalize/validate xs:string derived subtypes
        if (target.ItemType == ItemType.String && typeLocalName != null)
        {
            var strVal = result is Xdm.XsTypedString ts ? ts.Value : result as string;
            if (strVal != null)
                result = NormalizeStringSubtype(strVal, typeLocalName);
        }
        return result;
    }

    /// <summary>
    /// The lexical form whose validity decides a cast to a schema-defined type. A string is used
    /// as it stands. Any other value is first cast to the target's built-in base and then written
    /// in XML Schema's canonical form, which is what the pattern facet is checked against
    /// (F&amp;O 3.1 §19.3.1). .NET's ToString() was used instead: 12 against a decimal type
    /// requiring a fraction part was "12" and failed, and 1e7 against a double type requiring an
    /// exponent was "10000000" (QT3 CastableAs653..662).
    /// </summary>
    internal static string SchemaCastLexical(object value, string? namespaceUri, string localName,
        ISchemaProvider provider, QueryExecutionContext? context)
    {
        if (value is string text)
            return text;
        if (value is Xdm.XsUntypedAtomic untyped)
            return untyped.Value;
        if (provider.GetSchemaSimpleType(namespaceUri, localName)
                is { Variety: SchemaSimpleTypeVariety.Atomic, BuiltInBaseLocalName: { } baseName }
            && BuiltInSequenceType(baseName) is { } baseType)
        {
            var primitive = CastToBuiltIn(value, baseType, context);
            switch (baseName, primitive)
            {
                case ("decimal", decimal or long or int or BigInteger):
                    var digits = Functions.ConcatFunction.XQueryStringValue(primitive);
                    return digits.Contains('.', StringComparison.Ordinal) ? digits : digits + ".0";
                case ("double", double d):
                    return CanonicalFloatingPoint(d, d.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
                case ("float", float f):
                    return CanonicalFloatingPoint(f, f.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            }
            return Functions.ConcatFunction.XQueryStringValue(primitive);
        }
        return Functions.ConcatFunction.XQueryStringValue(value);
    }

    /// <summary>
    /// XML Schema's canonical form of a float or double: one digit before the point, at least one
    /// after, then E and the exponent (1.0E7, 9.37E1, 0.0E0).
    /// </summary>
    private static string CanonicalFloatingPoint(double value, string roundTrip)
    {
        if (double.IsNaN(value)) return "NaN";
        if (double.IsPositiveInfinity(value)) return "INF";
        if (double.IsNegativeInfinity(value)) return "-INF";
        if (value == 0) return double.IsNegative(value) ? "-0.0E0" : "0.0E0";
        // roundTrip holds the shortest digits that round-trip, so 93.7 is 9.37E1 and not
        // 9.3700000000000003E1; a float supplies its own, which widening to double would lose.
        var negative = roundTrip.StartsWith('-');
        if (negative) roundTrip = roundTrip[1..];
        var exponent = 0;
        var e = roundTrip.IndexOf('E', StringComparison.Ordinal);
        if (e >= 0)
        {
            exponent = int.Parse(roundTrip[(e + 1)..], System.Globalization.CultureInfo.InvariantCulture);
            roundTrip = roundTrip[..e];
        }
        var point = roundTrip.IndexOf('.', StringComparison.Ordinal);
        var allDigits = point < 0 ? roundTrip : roundTrip.Remove(point, 1);
        exponent += (point < 0 ? roundTrip.Length : point) - 1;
        var leading = 0;
        while (leading < allDigits.Length - 1 && allDigits[leading] == '0') { leading++; exponent--; }
        allDigits = allDigits[leading..].TrimEnd('0');
        if (allDigits.Length == 0) allDigits = "0";
        var mantissa = allDigits.Length == 1 ? allDigits + ".0" : allDigits[..1] + "." + allDigits[1..];
        return (negative ? "-" : "") + mantissa + "E" + exponent.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// <c>$value cast as T</c> for a simple type T an imported schema declares; also what T's
    /// constructor function does. Facets are the provider's to check. A union yields the value of
    /// its first accepting member; an atomic type yields its built-in base's value, since atomic
    /// values carry no schema annotation here; a list keeps the lexical form.
    /// </summary>
    internal static object? CastToSchemaSimpleType(object value, string? namespaceUri, string localName,
        ISchemaProvider provider, QueryExecutionContext? context = null)
    {
        // A typed value cast to a union is cast to its members in turn (XQuery 3.1 §19.3.5); its
        // text decides nothing. Checking the text first refused 123.12 for a union of integer
        // and date, where the cast to the integer member succeeds (QT3 CastAs-UnionType-3).
        // A union derived by restriction has facets of its own, which are checked on the text.
        if (value is not (string or Xdm.XsUntypedAtomic)
            && provider.GetSchemaSimpleType(namespaceUri, localName)
                is { Variety: SchemaSimpleTypeVariety.Union, IsDerivedByRestriction: false } typedUnion)
            return CastToSchemaUnion(value, typedUnion, provider, context);
        var lexical = SchemaCastLexical(value, namespaceUri, localName, provider, context);
        if (!SchemaTypeAccepts(provider, namespaceUri, localName, lexical, context))
            throw new XQueryRuntimeException("FORG0001",
                $"'{lexical}' is not a valid value for schema type '{{{namespaceUri}}}{localName}'.");
        return provider.GetSchemaSimpleType(namespaceUri, localName) switch
        {
            { Variety: SchemaSimpleTypeVariety.Union } union => CastToSchemaUnion(value, union, provider, context),
            { Variety: SchemaSimpleTypeVariety.Atomic, BuiltInBaseLocalName: { } baseName }
                when BuiltInSequenceType(baseName) is { } baseType
                // A type derived from xs:NOTATION makes an xs:NOTATION: `instance of xs:NOTATION`
                // was false for a value its constructor function made.
                => baseName == "NOTATION"
                    ? AsNotation(CastToBuiltIn(value, baseType, context), new NotationType(namespaceUri, localName))
                    : WithSchemaType(CastToBuiltIn(value, baseType, context), namespaceUri, localName),
            // A list: one item per token, each as the item type. The lexical form was returned
            // whole, so s:decimalList("2 2.3") was one string and not (2, 2.3).
            { Variety: SchemaSimpleTypeVariety.List } list
                when SchemaListItems(list, lexical, provider, context) is { } items => items,
            _ => lexical,
        };
    }

    /// <summary>
    /// The items of a value of a schema list type: one for each token, as the item type. The
    /// provider gives them where the item type needs nothing but the text; an item type that is a
    /// union with a namespace-sensitive member (xs:QName) needs the query's prefixes, so each token
    /// is cast to it here. The provider gave nothing for one, and the list was refused or kept
    /// whole (QT3 CastAs-UnionType-28..32).
    /// </summary>
    private static object?[]? SchemaListItems(SchemaSimpleType list, string lexical, ISchemaProvider provider,
        QueryExecutionContext? context)
    {
        if (provider.GetSchemaListItems(list.NamespaceUri, list.LocalName, lexical) is { } items)
            return items;
        if (list.ListItemType is not { IsBuiltIn: false } itemRef
            || provider.GetSchemaSimpleType(itemRef.NamespaceUri, itemRef.LocalName) is not { Variety: SchemaSimpleTypeVariety.Union } itemUnion)
            return null;
        var tokens = lexical.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var result = new List<object?>(tokens.Length);
        foreach (var token in tokens)
        {
            if (CastToSchemaUnion(token, itemUnion, provider, context) is object?[] several)
                result.AddRange(several);
            else
                result.Add(CastToSchemaUnion(token, itemUnion, provider, context));
        }
        return result.ToArray();
    }

    /// <summary>
    /// Whether <paramref name="lexical"/> is a value of the schema type, as the provider judges
    /// it. The provider matches the type's pattern facets, so a match that runs past the query's
    /// regex limit ends here as the same error a timed-out fn:matches gives.
    /// </summary>
    internal static bool SchemaTypeAccepts(ISchemaProvider provider, string? namespaceUri, string localName,
        string lexical, Ast.ExecutionContext? context, bool resolvePrefixes = true)
    {
        try
        {
            Functions.XQueryRegexHelper.ThrowIfCancelled(context);
            return resolvePrefixes
                ? provider.TryCastToSchemaSimpleType(namespaceUri, localName, lexical, PrefixResolverFor(context as QueryExecutionContext))
                : provider.TryCastToSchemaSimpleType(namespaceUri, localName, lexical);
        }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException ex)
        {
            throw Functions.XQueryRegexHelper.MatchTimedOut(context, ex);
        }
    }

    /// <summary>
    /// Casts to a union type an imported schema declares (XQuery 3.1 §3.14.2): a value already an
    /// instance of a member is kept; otherwise the members are tried in declaration order and the
    /// first cast that succeeds is the result. A schema-declared atomic member yields its built-in
    /// base's value, since atomic values carry no schema annotation here.
    /// </summary>
    internal static object? CastToSchemaUnion(object value, SchemaSimpleType union, ISchemaProvider provider, QueryExecutionContext? context = null)
    {
        if (union.IsPureUnion && value is not (string or Xdm.XsUntypedAtomic)
            && MatchesSchemaSimpleType(value, union.NamespaceUri, union.LocalName, provider))
            return value;
        foreach (var member in union.MemberTypes)
        {
            try
            {
                if (member.IsBuiltIn)
                {
                    if (BuiltInSequenceType(member.LocalName) is { } builtIn)
                        return CastToBuiltIn(value, builtIn, context);
                    // The three built-in list types: one item of the item type for each token,
                    // and at least one. They are not atomic, so the line above passed them by,
                    // and a union with one as its first member cast to its second
                    // (QT3 CastAs-UnionType-27).
                    if (member.LocalName is "IDREFS" or "NMTOKENS" or "ENTITIES"
                        && value is string or Xdm.XsUntypedAtomic
                        && BuiltInSequenceType(member.LocalName[..^1]) is { } listItem)
                    {
                        var tokens = (value.ToString() ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (tokens.Length > 0)
                            return tokens.Select(token => CastToBuiltIn(token, listItem, context)).ToArray();
                    }
                }
                else if (provider.GetSchemaSimpleType(member.NamespaceUri, member.LocalName) is { } memberType)
                {
                    if (memberType.Variety == SchemaSimpleTypeVariety.Union)
                        return CastToSchemaUnion(value, memberType, provider, context);
                    // Only a string or untyped value casts to a list type: 1 is not castable to
                    // a union of date and a decimal list, though "1" is.
                    // A list of a namespace-sensitive type (QName tokens) is valid only with the
                    // query's prefixes in hand, which the second check has.
                    if (memberType.Variety == SchemaSimpleTypeVariety.List
                        && value is string or Xdm.XsUntypedAtomic
                        && (SchemaTypeAccepts(provider, member.NamespaceUri, member.LocalName, value.ToString() ?? "", context, resolvePrefixes: false)
                            || SchemaTypeAccepts(provider, member.NamespaceUri, member.LocalName, value.ToString() ?? "", context))
                        && SchemaListItems(memberType, value.ToString() ?? "", provider, context) is { } listItems)
                        return listItems;
                    if (memberType.Variety == SchemaSimpleTypeVariety.Atomic
                        && SchemaTypeAccepts(provider, member.NamespaceUri, member.LocalName,
                            SchemaCastLexical(value, member.NamespaceUri, member.LocalName, provider, context), context, resolvePrefixes: false)
                        && BuiltInSequenceType(memberType.BuiltInBaseLocalName ?? "anyAtomicType") is { } baseType)
                        return WithSchemaType(CastToBuiltIn(value, baseType, context), member.NamespaceUri, member.LocalName);
                }
            }
            catch (Exception ex) when (ex is XQueryRuntimeException or FormatException or OverflowException or InvalidCastException)
            {
                // not castable to this member; try the next
            }
        }
        throw new XQueryRuntimeException("FORG0001",
            $"'{value}' is not castable to any member of union type Q{{{union.NamespaceUri}}}{union.LocalName}");
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, XdmSequenceType?> s_builtInSequenceTypes =
        new(StringComparer.Ordinal);

    /// <summary>
    /// The sequence type <c>xs:NAME</c> as the parser builds it, so a union's built-in member is
    /// matched with the same derived-type refinements a written <c>instance of xs:NAME</c> gets.
    /// Null for a name that is not an atomic type (a list or complex built-in).
    /// </summary>
    /// <summary>
    /// Whether a node carries a type annotation at all. The reference tests are the fast path for
    /// the overwhelmingly common unvalidated node, whose annotation is the shared default.
    /// </summary>
    internal static bool HasSchemaTypedValue(Xdm.XdmTypeName annotation) =>
        !ReferenceEquals(annotation.LocalName, Xdm.XdmTypeName.Untyped.LocalName)
        && !ReferenceEquals(annotation.LocalName, Xdm.XdmTypeName.UntypedAtomic.LocalName)
        && annotation != Xdm.XdmTypeName.Untyped && annotation != Xdm.XdmTypeName.UntypedAtomic;

    /// <summary>
    /// How to build the typed value of a node annotated with a schema-defined type, per node
    /// store: the schema provider records an entry for each such type as it annotates a tree
    /// into the store. Atomization has the store in hand but not the provider, and the entry is
    /// all it needs. Weak on the store, so it lives exactly as long as the nodes do.
    /// </summary>
    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,
        System.Collections.Concurrent.ConcurrentDictionary<Xdm.XdmTypeName, Func<string, object?>>> TypedValueRecipes = new();

    /// <summary>
    /// The store each node was annotated into, for those nodes whose typed value needs it: a
    /// schema-defined type's recipe is per store, and a QName's prefix is resolved through the
    /// node's ancestors. Only such nodes are entered, by the provider as it annotates a tree.
    /// </summary>
    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Xdm.Nodes.XdmNode, object> AnnotatingStores = new();

    /// <summary>The content of an element's type, as fn:deep-equal distinguishes it (F&amp;O 3.1 §14.2.1).</summary>
    internal enum ContentVariety { Simple, ElementOnly, Mixed, Empty }

    /// <summary>
    /// The content variety of each schema-defined type an element of the store is annotated with,
    /// recorded by the provider as it annotates, as <see cref="TypedValueRecipes"/> is.
    /// </summary>
    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object,
        System.Collections.Concurrent.ConcurrentDictionary<Xdm.XdmTypeName, ContentVariety>> ContentVarieties = new();

    /// <summary>
    /// The content variety of an element's type annotation, or null where it is not known: an
    /// untyped element, or one annotated xs:anyType. A built-in type is a simple type.
    /// </summary>
    internal static ContentVariety? ElementContentVariety(XdmElement element)
    {
        var annotation = element.TypeAnnotation;
        if (!HasSchemaTypedValue(annotation) || annotation.LocalName is "anyType")
            return null;
        if (annotation.Namespace == NamespaceId.Xsd)
            return ContentVariety.Simple;
        return AnnotatingStores.TryGetValue(element, out var store)
            && ContentVarieties.TryGetValue(store, out var varieties)
            && varieties.TryGetValue(annotation, out var variety)
            ? variety
            : null;
    }

    /// <summary>
    /// The typed value of an annotated node (XDM 3.1 §5.15). For a built-in type: the string value
    /// cast to that type, or one item per token for the built-in list types. For a schema-defined
    /// type: what its recipe in <see cref="TypedValueRecipes"/> builds. Validation has already
    /// accepted the value, so a cast that fails here means the annotation is one this engine
    /// cannot represent; the value then stays xs:untypedAtomic, as it was before annotations
    /// were read at all.
    /// </summary>
    internal static object? SchemaTypedValue(Xdm.XdmTypeName annotation, string stringValue, object? nodeStore = null,
        Xdm.Nodes.XdmNode? node = null)
    {
        // Much of the engine atomizes with no store in hand (comparison and arithmetic operands,
        // for a start). The node's own entry supplies it.
        if (nodeStore is null && node != null && annotation != Xdm.XdmTypeName.AnyType)
            AnnotatingStores.TryGetValue(node, out nodeStore);
        // A nilled element has no typed value: the empty sequence (XDM 3.1 §6.2.2). It was
        // given the value of its type built from the empty string (QT3 fn-nilled-38, -51).
        if (node is XdmElement nilCandidate
            && IsNilled(nilCandidate, nodeStore is INodeProvider nilStore ? nilStore.GetNode : null))
            return null;
        try
        {
            if (annotation.Namespace != NamespaceId.Xsd)
            {
                if (nodeStore != null && TypedValueRecipes.TryGetValue(nodeStore, out var recipes)
                    && recipes.TryGetValue(annotation, out var recipe))
                {
                    if (ReferenceEquals(recipe, NamespaceSensitiveRecipe))
                        return NamespaceSensitiveTypedValue(stringValue, node, nodeStore);
                    if (ReferenceEquals(recipe, NamespaceSensitiveListRecipe))
                        return Array.ConvertAll(stringValue.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries),
                            token => NamespaceSensitiveTypedValue(token, node, nodeStore));
                    var made = recipe(stringValue);
                    return made is NotationType notation
                        ? AsNotation(NamespaceSensitiveTypedValue(stringValue, node, nodeStore),
                            notation.Namespace is null ? null : notation)
                        : made;
                }
                return new Xdm.XsUntypedAtomic(stringValue);
            }
            if (annotation.LocalName is "QName")
                return NamespaceSensitiveTypedValue(stringValue, node, nodeStore);
            if (annotation.LocalName is "NOTATION")
                return AsNotation(NamespaceSensitiveTypedValue(stringValue, node, nodeStore), null);
            if (BuiltInTypedValue(annotation.LocalName, stringValue) is { } typed)
                return typed;
        }
        catch (XQueryRuntimeException ex) when (ex.ErrorCode != "FOTY0012")
        {
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidCastException)
        {
        }
        return new Xdm.XsUntypedAtomic(stringValue);
    }

    /// <summary>
    /// Stands in <see cref="TypedValueRecipes"/> for a type derived from xs:QName or xs:NOTATION.
    /// Its value cannot be built from the string alone: the prefix means what the node's
    /// in-scope namespaces say it means.
    /// </summary>
    internal static readonly Func<string, object?> NamespaceSensitiveRecipe = static value => new Xdm.XsUntypedAtomic(value);

    /// <summary>
    /// Stands in <see cref="TypedValueRecipes"/> for a list type whose item type is derived from
    /// xs:QName: each token is a QName resolved through the node's in-scope namespaces. The items
    /// were xs:untypedAtomic, so a list of QNames compared with a QName raised XPTY0004
    /// (W3C validation-0401: use-attribute-sets in the schema for XSLT).
    /// </summary>
    internal static readonly Func<string, object?> NamespaceSensitiveListRecipe = static value =>
        Array.ConvertAll(value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), static token => (object?)new Xdm.XsUntypedAtomic(token));

    /// <summary>
    /// What the recipe of a schema type derived from xs:NOTATION returns in place of a value:
    /// the type, for <see cref="SchemaTypedValue"/> to tag the value it builds with.
    /// </summary>
    internal sealed record NotationType(string? Namespace, string LocalName);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> s_notationValues = new();

    /// <summary>Whether a value is an xs:NOTATION (a QName made as the typed value of a NOTATION type).</summary>
    internal static bool IsNotationValue(object? value)
        => value is PhoenixmlDb.Core.QName && s_notationValues.TryGetValue(value, out _);

    private static object? AsNotation(object? value, NotationType? type)
    {
        if (value is not PhoenixmlDb.Core.QName)
            return value;
        var own = type is null ? System.Runtime.CompilerServices.RuntimeHelpers.GetObjectValue(value)
            : WithSchemaType(value, type.Namespace, type.LocalName);
        if (own is not null)
            s_notationValues.AddOrUpdate(own, own);
        return own;
    }

    /// <summary>
    /// The typed value of a node whose type is xs:QName, xs:NOTATION or derived from one: the
    /// lexical QName resolved against the node's in-scope namespaces, the default namespace
    /// included (XML Schema Part 2 §3.2.18). Two nodes holding <c>a:jpeg</c> and <c>b:jpeg</c>
    /// with both prefixes bound to one URI are equal, which comparing them as text got wrong
    /// (QT3 Comp-notation-5..21). Without the node or its store the value stays untyped.
    /// </summary>
    private static object NamespaceSensitiveTypedValue(string stringValue, Xdm.Nodes.XdmNode? node, object? nodeStore)
    {
        var lexical = stringValue.Trim();
        var colon = lexical.IndexOf(':', StringComparison.Ordinal);
        var prefix = colon < 0 ? "" : lexical[..colon];
        var localName = colon < 0 ? lexical : lexical[(colon + 1)..];
        // The bindings are read in the node's own store, the given one for a node no store holds.
        var provider = nodeStore as INodeProvider;
        if (node is null || (provider is null && node.Store is null) || !IsValidNCNameLex(localName)
            || (prefix.Length > 0 && !IsValidNCNameLex(prefix)))
            return new Xdm.XsUntypedAtomic(stringValue);

        string? uri = prefix == "xml" ? "http://www.w3.org/XML/1998/namespace" : null;
        var scope = node as Xdm.Nodes.XdmElement
            ?? (node.Parent is { } ownerId ? NodeNamespaces.NodeOf(node, ownerId, provider) as Xdm.Nodes.XdmElement : null);
        for (var depth = 0; uri is null && scope != null && depth < 4096; depth++)
        {
            foreach (var binding in scope.NamespaceDeclarations)
            {
                if (binding.Prefix != prefix)
                    continue;
                uri = binding.Namespace == NamespaceId.None
                    ? "" : NodeNamespaces.UriOf(scope, binding.Namespace, provider);
                break;
            }
            scope = scope.Parent is { } parentId ? NodeNamespaces.NodeOf(scope, parentId, provider) as Xdm.Nodes.XdmElement : null;
        }
        if (string.IsNullOrEmpty(uri))
            // An unbound prefix cannot survive validation; an unprefixed name with no default
            // namespace is simply in no namespace.
            return prefix.Length == 0
                ? new Core.QName(Core.NamespaceId.None, localName)
                : new Xdm.XsUntypedAtomic(stringValue);
        var namespaceId = new Core.NamespaceId((uint)Math.Abs(uri.GetHashCode()));
        return new Core.QName(namespaceId, localName, prefix.Length == 0 ? null : prefix) { RuntimeNamespace = uri };
    }

    /// <summary>
    /// A string value as the built-in type named, or null when that type has no typed value of
    /// its own here (xs:anyType and friends, and the namespace-sensitive types, whose lexical
    /// form needs the node's in-scope namespaces).
    /// </summary>
    internal static object? BuiltInTypedValue(string builtInLocalName, string stringValue)
    {
        if (builtInLocalName is "untyped" or "untypedAtomic" or "anyType" or "anySimpleType"
            or "anyAtomicType" or "QName" or "NOTATION")
            return null;
        var memberType = builtInLocalName switch
        {
            "IDREFS" => "IDREF", "NMTOKENS" => "NMTOKEN", "ENTITIES" => "ENTITY", _ => null,
        };
        if (memberType != null)
            return CastToListType(stringValue, builtInLocalName, memberType);
        return BuiltInSequenceType(builtInLocalName) is { } target
            ? CastToBuiltIn(new Xdm.XsUntypedAtomic(stringValue), target)
            : null;
    }

    /// <summary>
    /// The sequence type <c>xs:localName</c> with <paramref name="occurrence"/> ("", "?", "*"
    /// or "+"); null when there is no such built-in type.
    /// </summary>
    internal static XdmSequenceType? BuiltInSequenceType(string localName, string occurrence = "") =>
        s_builtInSequenceTypes.GetOrAdd(localName + occurrence, static name =>
        {
            try
            {
                var parsed = new Parser.XQueryParserFacade().Parse(
                    $"() instance of Q{{http://www.w3.org/2001/XMLSchema}}{name}");
                if (parsed is ModuleExpression module)
                    parsed = module.Body;
                return (parsed as InstanceOfExpression)?.TargetType;
            }
            catch (Parser.XQueryParseException)
            {
                return null;
            }
        });

    public static bool MatchesType(IReadOnlyList<object?> items, XdmSequenceType type,
        ISchemaProvider? schemaProvider = null,
        Func<NamespaceId, string?>? namespaceResolver = null,
        Func<NodeId, XdmNode?>? nodeResolver = null)
    {
        // Check occurrence
        var count = items.Count;
        switch (type.Occurrence)
        {
            case Occurrence.ExactlyOne when count != 1:
                return false;
            case Occurrence.ZeroOrOne when count > 1:
                return false;
            case Occurrence.OneOrMore when count < 1:
                return false;
            case Occurrence.ZeroOrMore:
                break;
        }

        if (type.ItemType == ItemType.Item)
            return true;

        // Check each item matches the type
        foreach (var item in items)
        {
            if (item == null)
            {
                if (type.Occurrence == Occurrence.ExactlyOne || type.Occurrence == Occurrence.OneOrMore)
                    return false;
                continue;
            }

            if (!MatchesItemType(item, type.ItemType) || !MatchesUpdatingAssertion(item, type))
                return false;

            // A simple type declared by an imported schema. Only decidable with the provider;
            // without one the item was matched against its xs:anyAtomicType stand-in above.
            if (type.SchemaTypeLocalName is { } schemaLocal
                && !MatchesSchemaSimpleType(item, type.SchemaTypeNamespace, schemaLocal, schemaProvider))
                return false;

            // Check derived integer subtype. XsTypedInteger values carry a specific
            // subtype tag (set by xs:byte(...), xs:long(...), etc.) — strict hierarchy
            // check via the XSD integer derivation tree.
            //
            // An *untagged* integer value (a literal, the result of xs:integer(...),
            // or the product of integer arithmetic) has dynamic type xs:integer. Per
            // the XDM type hierarchy it is an instance of xs:integer (and its
            // supertypes) only — never of a proper subtype such as xs:byte or
            // xs:nonNegativeInteger, regardless of whether its value happens to fall
            // in that subtype's range. (functx:atomic-type(2) must report "xs:integer",
            // not "xs:byte".) Derived-typed values are always tagged XsTypedInteger by
            // their constructors and handled by the branch above.
            if (type.DerivedIntegerType != null && type.ItemType == ItemType.Integer)
            {
                if (item is Xdm.XsTypedInteger tagged)
                {
                    if (!tagged.IsSubtypeOf(type.DerivedIntegerType))
                        return false;
                }
                else if (item is BigInteger && s_bigDerivedIntegers.TryGetValue(item, out var bigType))
                {
                    if (!new Xdm.XsTypedInteger(0, (string)bigType).IsSubtypeOf(type.DerivedIntegerType))
                        return false;
                }
                else if (!string.Equals(type.DerivedIntegerType, "integer", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            // Check derived string subtype hierarchy (xs:normalizedString, xs:token, xs:NCName, etc.).
            // Use LocalTypeName so xs:NCName (prefixed) and bare NCName (under xpath-default-namespace)
            // both run the subtype check.
            var stringLocalName = type.LocalTypeName ?? type.UnprefixedTypeName;
            if (stringLocalName != null && type.ItemType == ItemType.String
                && IsStringSubtype(stringLocalName))
            {
                if (item is Xdm.XsTypedString ts)
                {
                    if (!ts.IsSubtypeOf(stringLocalName))
                        return false;
                }
                else
                {
                    // Plain string is xs:string — not a subtype of any derived string type
                    return false;
                }
            }

            // xs:dateTimeStamp, derived from xs:dateTime: only a value of that type, which the
            // xs:dateTimeStamp constructor or a cast to it gives. An xs:dateTime with a timezone
            // matched it (xs:dateTime('2026-01-01T00:00:00Z') instance of xs:dateTimeStamp was true;
            // Saxon-HE 12.10: false).
            if (stringLocalName == "dateTimeStamp" && type.ItemType == ItemType.DateTime
                && item is not Xdm.XsDateTime { IsDateTimeStamp: true })
                return false;

            // Check typed function type: function(ParamTypes) as ReturnType
            // Uses contravariant parameter types and covariant return type
            if (type.FunctionParameterTypes != null && item is XQueryFunction fn)
            {
                if (!MatchesFunctionType(fn, type.FunctionParameterTypes, type.FunctionReturnType, schemaProvider))
                    return false;
            }
            // Map checked against function(K) as V: per XPath 3.1 §2.5.4.2
            // A map matches function(K) as V iff arity=1 AND the return type V can accommodate
            // the empty sequence (since looking up a non-existent key returns ()).
            // We also check that all actual values in the map match V.
            else if (type.FunctionParameterTypes != null && item is IDictionary<object, object?> fnMap)
            {
                if (type.FunctionParameterTypes.Count != 1)
                    return false;
                // The return type must allow empty sequence (map may return () for unknown keys)
                if (type.FunctionReturnType != null)
                {
                    var retOcc = type.FunctionReturnType.Occurrence;
                    if (retOcc == Occurrence.ExactlyOne || retOcc == Occurrence.OneOrMore)
                        return false;
                    // Check all actual values match the return type
                    foreach (var kvp in fnMap)
                    {
                        var valItems = NormalizeToList(kvp.Value);
                        if (!MatchesType(valItems, type.FunctionReturnType, schemaProvider, namespaceResolver, nodeResolver))
                            return false;
                    }
                }
            }
            // Array checked against function(xs:integer) as V: arity=1, every member matches V
            else if (type.FunctionParameterTypes != null && item is List<object?> fnArr)
            {
                if (type.FunctionParameterTypes.Count != 1)
                    return false;
                // Array is function(xs:integer) as V — param must be compatible with xs:integer
                if (type.FunctionReturnType != null)
                {
                    foreach (var member in fnArr)
                    {
                        var memberItems = NormalizeToList(member);
                        if (!MatchesType(memberItems, type.FunctionReturnType, schemaProvider, namespaceResolver, nodeResolver))
                            return false;
                    }
                }
            }

            // Check parameterized map type: map(KeyType, ValueType)
            // Every key must match KeyType and every value must match ValueType
            if (type.MapKeyType != null && item is IDictionary<object, object?> mapDict)
            {
                foreach (var kvp in mapDict)
                {
                    if (!MatchesItemType(kvp.Key, type.MapKeyType.Value))
                        return false;
                    if (type.MapValueSequenceType != null)
                    {
                        var valItems = NormalizeToList(kvp.Value);
                        if (!MatchesType(valItems, type.MapValueSequenceType, schemaProvider, namespaceResolver, nodeResolver))
                            return false;
                    }
                    else if (type.MapValueType != null)
                    {
                        // Legacy: simple ItemType-only value check
                        if (kvp.Value == null || !MatchesItemType(kvp.Value, type.MapValueType.Value))
                            return false;
                    }
                }
            }

            // Check parameterized array type: array(MemberType)
            // Every member of the array must match MemberType
            if (type.ArrayMemberType != null && item is List<object?> arrayList)
            {
                foreach (var member in arrayList)
                {
                    var memberItems = NormalizeToList(member);
                    if (!MatchesType(memberItems, type.ArrayMemberType, schemaProvider, namespaceResolver, nodeResolver))
                        return false;
                }
            }

            // Check named element constraint: element(name) or element(name, type)
            if (type.ElementName != null && item is Xdm.Nodes.XdmElement elem
                && !NameMatches(elem, elem.LocalName, elem.Namespace, type.ElementName, type.ElementNamespace, namespaceResolver))
                return false;

            // Check named attribute constraint: attribute(name) or attribute(name, type)
            if (type.AttributeName != null && item is Xdm.Nodes.XdmAttribute attr2
                && !NameMatches(attr2, attr2.LocalName, attr2.Namespace, type.AttributeName, type.AttributeNamespace, namespaceResolver))
                return false;

            // Check schema-element(name). Provider-aware: when supplied, route through
            // MatchesSchemaElement so substitution-group members and elements with schema
            // type annotations are recognized. Local-name fallback otherwise.
            if (type.SchemaElementName != null && item is Xdm.Nodes.XdmElement schemaElem2)
            {
                if (schemaProvider is not null)
                {
                    if (!MatchesSchemaElementTest(schemaElem2, type.SchemaElementNamespace,
                        type.SchemaElementName, schemaProvider, namespaceResolver))
                        return false;
                }
                else if (schemaElem2.LocalName != type.SchemaElementName)
                {
                    return false;
                }
            }

            // Check schema-attribute(name).
            if (type.SchemaAttributeName != null && item is Xdm.Nodes.XdmAttribute schemaAttr2)
            {
                if (schemaProvider is not null)
                {
                    if (!MatchesSchemaAttributeTest(schemaAttr2, type.SchemaAttributeNamespace,
                        type.SchemaAttributeName, schemaProvider, namespaceResolver))
                        return false;
                }
                else if (schemaAttr2.LocalName != type.SchemaAttributeName)
                {
                    return false;
                }
            }

            // Check document-node(element(name)) constraint
            if (type.DocumentElementName != null && item is Xdm.Nodes.XdmDocument doc)
            {
                if (DocumentElementLocalName(doc, nodeResolver) != type.DocumentElementName)
                    return false;
            }
            // The document element passes the inner test as an item: its namespace, its type, and
            // for schema-element(N) the substitution group of N. Only its local name was tested,
            // and schema-element(N) not at all, so every document was a document-node(schema-element(N)).
            // The element is read in the document's own store. A document whose element cannot be
            // read does not pass (choice M): it kept only the local-name test, and a document of
            // another store was tested with the element the caller's store has under that id.
            if (type.DocumentElementType is { } documentElementType && item is Xdm.Nodes.XdmDocument typedDoc
                && (DocumentElementOf(typedDoc, nodeResolver) is not { } documentElement
                    || !MatchesType([documentElement], documentElementType, schemaProvider, namespaceResolver, nodeResolver)))
                return false;

            // Check type annotation for element(*, type) and attribute(*, type)
            if (type.TypeAnnotation is { } ta)
            {
                if (!MatchesTypeAnnotation(item, ta, schemaProvider))
                    return false;
                // element(N, T) excludes nilled elements; element(N, T?) admits them.
                if (!type.TypeAnnotationNillable && item is XdmElement typedElem && IsNilled(typedElem, nodeResolver))
                    return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Checks if a function matches a typed function type using subtype rules:
    /// - Arity must match exactly
    /// - Parameter types are CONTRAVARIANT: function's declared param type must be
    ///   a subtype of (or equal to) the test's param type. This means the function
    ///   accepts at least everything the test type requires.
    /// - Return type is COVARIANT: function's declared return type must be a subtype
    ///   of (or equal to) the test's return type.
    /// </summary>
    public static bool MatchesFunctionType(XQueryFunction fn,
        IReadOnlyList<XdmSequenceType> requiredParamTypes, XdmSequenceType? requiredReturnType,
        ISchemaProvider? schemaProvider = null)
    {
        // Arity must match
        if (fn.Parameters.Count != requiredParamTypes.Count)
            return false;

        // Check parameter types (contravariant):
        // For each parameter position, the function's declared param type must be
        // a subtype of the required param type. i.e., the required type must be
        // a supertype of the function's type.
        for (int i = 0; i < requiredParamTypes.Count; i++)
        {
            var fnParamType = fn.Parameters[i].Type;
            var reqParamType = requiredParamTypes[i];

            // If the function's param type is the untyped default (item()*), accept:
            // inline function literals without declared parameter types are effectively wildcard.
            if (IsUntypedDefault(fnParamType))
                continue;

            // Contravariant: the required param type must be a subtype of the function's param type
            // (the function must accept everything the caller might pass)
            if (!IsSequenceTypeSubtypeOf(reqParamType, fnParamType, schemaProvider))
                return false;
        }

        // Return type (covariant): the function's declared return type must be a subtype
        // of the required return type. Per XPath 3.1 §2.5.4, for instance-of checks,
        // the function's return type must be compatible.
        if (requiredReturnType != null && fn.ReturnType != null)
        {
            if (!IsSequenceTypeSubtypeOf(fn.ReturnType, requiredReturnType, schemaProvider))
                return false;
        }

        return true;
    }

    private static bool IsUntypedDefault(XdmSequenceType t)
        => t.ItemType == ItemType.Item && t.Occurrence == Occurrence.ZeroOrMore
           && t.ElementName == null && t.AttributeName == null && t.TypeAnnotation == null
           && t.FunctionParameterTypes == null;

    /// <summary>
    /// Checks if type A is a subtype of type B (A subtype-of B).
    /// A is a subtype of B if every value that matches A also matches B.
    /// </summary>
    /// <summary>
    /// element(*, U) is a subtype of element(*, V) only when U derives from V. Both annotations
    /// were only required to be present, so a function taking element(*, lu:restrictedUnion)
    /// matched function(element(*, lu:approximateDate)) (QT3 FunctionCall-052..054). Without a
    /// schema provider to ask, differing annotations are still accepted, as before.
    /// </summary>
    private static bool AnnotationDerivesFrom(Xdm.XdmTypeName? sub, Xdm.XdmTypeName? super, ISchemaProvider? schemaProvider)
        => sub is not { } u || super is not { } v || u == v || schemaProvider is null || schemaProvider.IsSubtypeOf(u, v);

    private static bool IsSequenceTypeSubtypeOf(XdmSequenceType subType, XdmSequenceType superType,
        ISchemaProvider? schemaProvider = null)
    {
        // Check occurrence compatibility: sub's occurrence must be "narrower" than super's
        if (!IsOccurrenceSubtypeOf(subType.Occurrence, superType.Occurrence))
            return false;

        // Check item type
        if (!IsItemTypeSubtypeOf(subType.ItemType, superType.ItemType))
            return false;

        // For element types: check name and type annotation constraints
        if (superType.ItemType == ItemType.Element)
        {
            // element(name) vs element(*): sub must have same or more specific name
            if (superType.ElementName != null && subType.ElementName != superType.ElementName)
                return false;
            // The namespace too: a named supertype needs the same name AND URI, and a subtype with
            // no namespace constraint does not satisfy one. Only the local names were compared.
            if (superType.ElementName != null && superType.ElementNamespace != null
                && subType.ElementNamespace != superType.ElementNamespace)
                return false;
            // element(*, type) or element(name, type): sub must have a type annotation that derives-from
            // If super has a type annotation but sub doesn't, sub is NOT a subtype
            // (sub could match elements of any type, super requires specific type)
            if (superType.TypeAnnotation != null && subType.TypeAnnotation == null)
                return false;
            if (!AnnotationDerivesFrom(subType.TypeAnnotation, superType.TypeAnnotation, schemaProvider))
                return false;
        }

        // For attribute types: similar name/type annotation constraints
        if (superType.ItemType == ItemType.Attribute)
        {
            if (superType.AttributeName != null && subType.AttributeName != superType.AttributeName)
                return false;
            if (superType.AttributeName != null && superType.AttributeNamespace != null
                && subType.AttributeNamespace != superType.AttributeNamespace)
                return false;
            if (superType.TypeAnnotation != null && subType.TypeAnnotation == null)
                return false;
            if (!AnnotationDerivesFrom(subType.TypeAnnotation, superType.TypeAnnotation, schemaProvider))
                return false;
        }

        // document-node(element(...)): the inner element tests compare by the same rule.
        if (superType.ItemType == ItemType.Document && superType.DocumentElementName != null)
        {
            if (subType.DocumentElementName != superType.DocumentElementName)
                return false;
            if (superType.DocumentElementType is { } superInner
                && (subType.DocumentElementType is not { } subInner || !IsSequenceTypeSubtypeOf(subInner, superInner, schemaProvider)))
                return false;
        }

        // String-subtype hierarchy: when both are strings but super has a derived
        // local name (xs:NCName, xs:ID, xs:token, etc.), sub must declare the same
        // or a more-specific subtype. Plain xs:string is NOT a subtype of any
        // derived string type. Required for QT3 instanceof128:
        // `name#1 instance of function(element(A)) as xs:NCName` must be false
        // because fn:name returns xs:string, not xs:NCName.
        if (superType.ItemType == ItemType.String)
        {
            var superStringName = superType.LocalTypeName ?? superType.UnprefixedTypeName;
            if (superStringName != null && IsStringSubtype(superStringName))
            {
                var subStringName = subType.LocalTypeName ?? subType.UnprefixedTypeName;
                if (subStringName == null || !IsStringSubtypeOf(subStringName, superStringName))
                    return false;
            }
        }

        // For parameterized map types: map(K1,V1) subtype-of map(K2,V2) iff K1 subtype-of K2 AND V1 subtype-of V2
        if (superType.ItemType == ItemType.Map && superType.MapKeyType != null)
        {
            // sub is map(*) (no key type) — not a subtype of map(K,V)
            if (subType.MapKeyType == null)
                return false;
            if (!IsItemTypeSubtypeOf(subType.MapKeyType.Value, superType.MapKeyType.Value))
                return false;
            if (superType.MapValueSequenceType != null)
            {
                if (subType.MapValueSequenceType == null)
                    return false;
                if (!IsSequenceTypeSubtypeOf(subType.MapValueSequenceType, superType.MapValueSequenceType, schemaProvider))
                    return false;
            }
        }

        // For parameterized array types: array(T1) subtype-of array(T2) iff T1 subtype-of T2
        if (superType.ItemType == ItemType.Array && superType.ArrayMemberType != null)
        {
            if (subType.ArrayMemberType == null)
                return false;
            if (!IsSequenceTypeSubtypeOf(subType.ArrayMemberType, superType.ArrayMemberType, schemaProvider))
                return false;
        }

        // XQUF 3.0 §2.3.2: the functions the sub type's updating function assertion admits must be
        // among those the super type's admits. A map or an array is a simple function.
        if (superType.ItemType == ItemType.Function && superType.Updating != UpdatingAssertion.Allowed
            && (subType.ItemType == ItemType.Function ? subType.Updating : UpdatingAssertion.Prohibited) != superType.Updating)
            return false;

        // For typed function types: function(P1) as R1 subtype-of function(P2) as R2
        // iff P2 subtype-of P1 (contravariant) AND R1 subtype-of R2 (covariant)
        if (superType.FunctionParameterTypes != null)
        {
            // Handle map(K,V) subtype-of function(P) as R:
            // map(K,V) is equivalent to function(K) as V? for subtype purposes.
            // Additionally, per XQuery 3.1 §17.1.2, every map IS-A function(xs:anyAtomicType) as item()*
            // (the "universal map function type") regardless of its specific K and V.
            if (subType.FunctionParameterTypes == null && subType.ItemType == ItemType.Map
                && superType.FunctionParameterTypes.Count == 1)
            {
                // Check the universal map function type shortcut first:
                // function(xs:anyAtomicType) as item()* is a supertype of every map.
                var superParam = superType.FunctionParameterTypes[0];
                bool superParamIsAnyAtomic = superParam.ItemType == ItemType.AnyAtomicType
                    && superParam.Occurrence == Occurrence.ExactlyOne
                    && superParam.FunctionParameterTypes == null;
                bool superReturnIsItemStar = superType.FunctionReturnType == null
                    || (superType.FunctionReturnType.ItemType == ItemType.Item
                        && superType.FunctionReturnType.Occurrence == Occurrence.ZeroOrMore
                        && superType.FunctionReturnType.FunctionParameterTypes == null);
                if (superParamIsAnyAtomic && superReturnIsItemStar)
                    return true; // every map is function(xs:anyAtomicType) as item()*

                // Standard map-to-function subtype: map(K,V) <: function(P) as R
                // iff P <: K (contravariant) AND V? <: R (covariant).
                if (subType.MapKeyType != null)
                {
                    var mapKeySeqType = new XdmSequenceType { ItemType = subType.MapKeyType.Value, Occurrence = Occurrence.ExactlyOne };
                    if (!IsSequenceTypeSubtypeOf(superType.FunctionParameterTypes[0], mapKeySeqType, schemaProvider))
                        return false;
                }
                // Map's value type (as V?) must be a subtype of the required return type
                if (superType.FunctionReturnType != null && subType.MapValueSequenceType != null)
                {
                    // Map values may be empty (key not found), so effective return type is V?
                    var effectiveRetType = subType.MapValueSequenceType.Occurrence == Occurrence.ExactlyOne
                        ? new XdmSequenceType { ItemType = subType.MapValueSequenceType.ItemType, Occurrence = Occurrence.ZeroOrOne,
                            MapKeyType = subType.MapValueSequenceType.MapKeyType, MapValueSequenceType = subType.MapValueSequenceType.MapValueSequenceType,
                            ArrayMemberType = subType.MapValueSequenceType.ArrayMemberType, FunctionParameterTypes = subType.MapValueSequenceType.FunctionParameterTypes,
                            FunctionReturnType = subType.MapValueSequenceType.FunctionReturnType,
                            Updating = subType.MapValueSequenceType.Updating }
                        : subType.MapValueSequenceType;
                    if (!IsSequenceTypeSubtypeOf(effectiveRetType, superType.FunctionReturnType, schemaProvider))
                        return false;
                }
            }
            // Handle array(T) subtype-of function(P) as R:
            // array(T) is equivalent to function(xs:integer) as T for subtype purposes
            else if (subType.FunctionParameterTypes == null && subType.ItemType == ItemType.Array
                     && superType.FunctionParameterTypes.Count == 1)
            {
                // Array param is xs:integer; check contravariance
                var arrayParamType = new XdmSequenceType { ItemType = ItemType.Integer, Occurrence = Occurrence.ExactlyOne };
                if (!IsSequenceTypeSubtypeOf(superType.FunctionParameterTypes[0], arrayParamType, schemaProvider))
                    return false;
                if (superType.FunctionReturnType != null && subType.ArrayMemberType != null)
                {
                    if (!IsSequenceTypeSubtypeOf(subType.ArrayMemberType, superType.FunctionReturnType, schemaProvider))
                        return false;
                }
            }
            else
            {
                if (subType.FunctionParameterTypes == null)
                    return false;
                if (subType.FunctionParameterTypes.Count != superType.FunctionParameterTypes.Count)
                    return false;
                for (int i = 0; i < superType.FunctionParameterTypes.Count; i++)
                {
                    // Contravariant: super's param must be subtype of sub's param
                    if (!IsSequenceTypeSubtypeOf(superType.FunctionParameterTypes[i], subType.FunctionParameterTypes[i], schemaProvider))
                        return false;
                }
                if (superType.FunctionReturnType != null)
                {
                    if (subType.FunctionReturnType == null)
                        return false;
                    if (!IsSequenceTypeSubtypeOf(subType.FunctionReturnType, superType.FunctionReturnType, schemaProvider))
                        return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Checks if occurrence A is a sub-occurrence of B.
    /// ExactlyOne is subtype of ZeroOrOne, OneOrMore, ZeroOrMore, etc.
    /// </summary>
    private static bool IsOccurrenceSubtypeOf(Occurrence sub, Occurrence super)
    {
        if (sub == super) return true;
        return super switch
        {
            Occurrence.ZeroOrMore => true, // everything is subtype of *
            Occurrence.ZeroOrOne => sub == Occurrence.ExactlyOne || sub == Occurrence.Zero,
            Occurrence.OneOrMore => sub == Occurrence.ExactlyOne,
            Occurrence.ExactlyOne => false, // only ExactlyOne itself (handled by == above)
            Occurrence.Zero => false, // only Zero itself
            _ => false
        };
    }

    /// <summary>
    /// Checks if item type A is a subtype of item type B in the XDM type hierarchy.
    /// </summary>
    private static bool IsItemTypeSubtypeOf(ItemType sub, ItemType super)
    {
        if (sub == super) return true;
        if (super == ItemType.Item) return true; // item() is the top type

        return super switch
        {
            // xs:decimal supertypes: xs:integer
            ItemType.Decimal => sub is ItemType.Integer,
            // xs:numeric (union of double/float/decimal) supertypes
            ItemType.Numeric => sub is ItemType.Double or ItemType.Float
                or ItemType.Decimal or ItemType.Integer,
            // xs:double supertypes: (numeric promotion, not strict subtyping)
            // xs:anyAtomicType supertypes: all atomic types
            ItemType.AnyAtomicType => sub is ItemType.String or ItemType.Integer or ItemType.Double
                or ItemType.Float or ItemType.Decimal or ItemType.Boolean or ItemType.Date
                or ItemType.DateTime or ItemType.Time or ItemType.Duration or ItemType.YearMonthDuration
                or ItemType.DayTimeDuration or ItemType.QName or ItemType.AnyUri
                or ItemType.UntypedAtomic or ItemType.GYearMonth or ItemType.GYear
                or ItemType.GMonthDay or ItemType.GDay or ItemType.GMonth
                or ItemType.HexBinary or ItemType.Base64Binary or ItemType.Numeric,
            // xs:duration supertypes: yearMonthDuration, dayTimeDuration
            ItemType.Duration => sub is ItemType.YearMonthDuration or ItemType.DayTimeDuration,
            // node() supertypes: all node types
            ItemType.Node => sub.IsNodeKind(),
            // function() supertypes: map(*), array(*)
            ItemType.Function => sub is ItemType.Map or ItemType.Array,
            // xs:string subtypes: (xs:NCName, xs:token, etc. — not tracked in our type system)
            _ => false
        };
    }

    /// <summary>
    /// Checks if an item's type annotation matches the required type, considering XSD type hierarchy.
    /// For non-schema-aware processors:
    /// Normalizes a value (which may be null, a single item, or a sequence) into a list for type checking.
    /// </summary>
    internal static IReadOnlyList<object?> NormalizeToList(object? value)
    {
        if (value == null) return Array.Empty<object?>();
        if (value is IEnumerable<object?> seq && value is not string && value is not Dictionary<object, object?>
            && value is not List<object?> && value is not PhoenixmlDb.Xdm.Nodes.XdmNode
            && value is not PhoenixmlDb.Xdm.TextNodeItem)
            return seq.ToList();
        return new[] { value };
    }

    /// <summary>
    /// - Elements have type annotation xs:untyped
    /// - Attributes have type annotation xs:untypedAtomic
    /// </summary>
    /// <summary>
    /// The nilled property (XDM 3.1 §6.2.2): true for an element that has been validated and
    /// carries xsi:nil="true". An unvalidated element is never nilled, whatever its attributes.
    /// The xsi namespace is recognised by its URI (<see cref="IsXsiNamespace"/>), never by the
    /// prefix: a prefix xsi bound to another URI names an ordinary attribute.
    /// </summary>
    /// <summary>
    /// The nilled elements of the trees a schema provider has validated, entered as it annotates
    /// them. Much of the engine atomizes with no store in hand, and cannot read the attributes
    /// of an element to find xsi:nil.
    /// </summary>
    internal static readonly System.Runtime.CompilerServices.ConditionalWeakTable<XdmElement, object> NilledElements = new();

    /// <summary>
    /// Whether <paramref name="attr"/> is in the XSI namespace, judged by its URI in its own store
    /// (a store need not give that URI <see cref="NamespaceId.Xsi"/>), never by its prefix: a
    /// prefix xsi bound to another URI names an ordinary attribute.
    /// </summary>
    private static bool IsXsiNamespace(XdmAttribute attr) =>
        attr.Store is { } store
            ? store.GetNamespaceUri(attr.Namespace) == "http://www.w3.org/2001/XMLSchema-instance"
            : attr.Namespace == NamespaceId.Xsi;

    internal static bool IsNilled(XdmElement element, Func<NodeId, XdmNode?>? nodeResolver)
    {
        if (element.TypeAnnotation == Xdm.XdmTypeName.Untyped)
            return false;
        if (NilledElements.TryGetValue(element, out _))
            return true;
        if (nodeResolver is null)
            return false;
        foreach (var attrId in element.Attributes)
        {
            if (nodeResolver(attrId) is XdmAttribute { LocalName: "nil" } attr
                && IsXsiNamespace(attr)
                && attr.Value.Trim() is "true" or "1")
                return true;
        }
        return false;
    }

    internal static bool MatchesTypeAnnotation(object item, Xdm.XdmTypeName requiredType, ISchemaProvider? schemaProvider = null)
    {
        // xs:anyType matches everything (top of type hierarchy)
        if (requiredType == Xdm.XdmTypeName.AnyType)
            return true;

        if (item is Xdm.Nodes.XdmElement elem)
        {
            // xs:untyped for an unvalidated element; a validated one carries its schema type,
            // which matches a required type it is derived from.
            return elem.TypeAnnotation == requiredType
                || schemaProvider?.IsSubtypeOf(elem.TypeAnnotation, requiredType) == true;
        }
        if (item is Xdm.Nodes.XdmAttribute attr)
        {
            // Non-schema-aware: attribute type is xs:untypedAtomic
            // Type hierarchy: xs:untypedAtomic → xs:anyAtomicType → xs:anySimpleType → xs:anyType
            if (attr.TypeAnnotation == requiredType)
                return true;
            // A validated attribute carries its schema type, which matches a required type it
            // is derived from, as for an element. Only the untyped hierarchy was known here, so
            // attribute(*, xs:string) matched no attribute of a type derived from xs:string.
            return IsSubtypeOf(attr.TypeAnnotation, requiredType)
                || schemaProvider?.IsSubtypeOf(attr.TypeAnnotation, requiredType) == true;
        }
        return false;
    }

    /// <summary>
    /// Checks if actualType is a subtype of requiredType in the XSD type hierarchy.
    /// </summary>
    private static bool IsSubtypeOf(Xdm.XdmTypeName actualType, Xdm.XdmTypeName requiredType)
    {
        // xs:untypedAtomic → xs:anyAtomicType → xs:anySimpleType → xs:anyType
        if (actualType == Xdm.XdmTypeName.UntypedAtomic)
        {
            return requiredType == Xdm.XdmTypeName.AnyAtomicType
                || requiredType == Xdm.XdmTypeName.AnySimpleType
                || requiredType == Xdm.XdmTypeName.AnyType;
        }
        // xs:untyped → xs:anyType
        if (actualType == Xdm.XdmTypeName.Untyped)
        {
            return requiredType == Xdm.XdmTypeName.AnyType;
        }
        return false;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<object, object> s_bigDerivedIntegers = new();

    /// <summary>A BigInteger value of a derived integer type, boxed with the type kept beside it.</summary>
    internal static object TagBigDerivedInteger(BigInteger value, string typeName)
    {
        object boxed = value;
        s_bigDerivedIntegers.AddOrUpdate(boxed, typeName);
        return boxed;
    }

    public static bool MatchesDerivedIntegerRange(object? item, string derivedType)
    {
        BigInteger val;
        if (item is long l) val = l;
        else if (item is int i) val = i;
        else if (item is BigInteger bi) val = bi;
        else return false;

        return derivedType switch
        {
            "long" => val >= long.MinValue && val <= long.MaxValue,
            "int" => val >= int.MinValue && val <= int.MaxValue,
            "short" => val >= short.MinValue && val <= short.MaxValue,
            "byte" => val >= sbyte.MinValue && val <= sbyte.MaxValue,
            "unsignedLong" => val >= 0 && val <= ulong.MaxValue,
            "unsignedInt" => val >= 0 && val <= uint.MaxValue,
            "unsignedShort" => val >= 0 && val <= ushort.MaxValue,
            "unsignedByte" => val >= 0 && val <= byte.MaxValue,
            "nonNegativeInteger" => val >= 0,
            "positiveInteger" => val > 0,
            "nonPositiveInteger" => val <= 0,
            "negativeInteger" => val < 0,
            _ => true
        };
    }

    /// <summary>
    /// XQUF 3.0 §2.3.2: whether <paramref name="item"/> meets the updating function assertion of
    /// the function test <paramref name="type"/>. A function test without one matches only simple
    /// functions, so an updating function (<see cref="XQueryFunction.IsUpdating"/>) is not a
    /// <c>function(*)</c>; <c>%updating</c> matches both kinds, <c>%updating("required")</c> only
    /// updating functions. Maps and arrays are simple functions. True for any other type.
    /// </summary>
    internal static bool MatchesUpdatingAssertion(object? item, XdmSequenceType type)
    {
        if (type.ItemType != ItemType.Function)
            return true;
        var updating = item is XQueryFunction { IsUpdating: true };
        return type.Updating switch
        {
            UpdatingAssertion.Allowed => true,
            UpdatingAssertion.Required => updating,
            _ => !updating,
        };
    }

    /// <summary>
    /// XPTY0004 when an item of <paramref name="value"/> is a function that the updating function
    /// assertion of <paramref name="type"/> does not match (<see cref="MatchesUpdatingAssertion"/>):
    /// the function conversion rules cannot make an updating function simple, or the reverse.
    /// <paramref name="target"/> names what the value is given to, for the message.
    /// </summary>
    internal static void RequireUpdatingAssertion(object? value, XdmSequenceType type, string target)
    {
        if (type.ItemType != ItemType.Function)
            return;
        foreach (var item in NormalizeToList(value))
        {
            if (item is not null && !MatchesUpdatingAssertion(item, type))
                throw UpdatingAssertionMismatch(item, type, target);
        }
    }

    private static XQueryRuntimeException UpdatingAssertionMismatch(object item, XdmSequenceType type, string target)
        => new("XPTY0004", item is XQueryFunction { IsUpdating: true }
            ? $"{target} expects {type}, which does not match an updating function: a function test matches one only with "
              + "%updating or %updating(\"required\") (XQuery Update 3.0 §2.3.2)"
            : $"{target} expects {type}, which matches only updating functions");

    public static bool MatchesItemType(object? item, ItemType type)
    {
        if (item == null)
            return false;
        return type switch
        {
            ItemType.Item => true,
            // xs:anyAtomicType excludes all non-atomic items: nodes, functions, maps
            // (any IDictionary, not only the concrete Dictionary — maps are OrderedXdmMap),
            // and arrays (List&lt;object?&gt;). Maps/arrays are function items, never atomic.
            ItemType.AnyAtomicType => item is not PhoenixmlDb.Xdm.Nodes.XdmNode and not PhoenixmlDb.Xdm.TextNodeItem and not XQueryFunction and not IDictionary<object, object?> and not List<object?>,
            // xs:numeric — the union of xs:double, xs:float, xs:decimal and their subtypes (incl. xs:integer).
            ItemType.Numeric => item is double or float or decimal or int or long or BigInteger or Xdm.XsTypedInteger,
            ItemType.String => item is string or Xdm.XsTypedString,
            ItemType.Integer => item is int or long or BigInteger or Xdm.XsTypedInteger,
            ItemType.Double => item is double,
            ItemType.Float => item is float,
            ItemType.Decimal => item is decimal or int or long or BigInteger or Xdm.XsTypedInteger,
            ItemType.Boolean => item is bool,
            ItemType.Date => item is Xdm.XsDate or DateOnly,
            ItemType.DateTime => item is Xdm.XsDateTime or DateTimeOffset,
            ItemType.Time => item is Xdm.XsTime or TimeOnly,
            ItemType.Duration => item is TimeSpan or Xdm.DayTimeDuration or Xdm.YearMonthDuration or Xdm.XsDuration,
            ItemType.YearMonthDuration => item is Xdm.YearMonthDuration,
            ItemType.DayTimeDuration => item is TimeSpan or Xdm.DayTimeDuration,
            ItemType.QName => item is PhoenixmlDb.Core.QName && !IsNotationValue(item),
            ItemType.AnyUri => item is Xdm.XsAnyUri,
            ItemType.UntypedAtomic => item is Xdm.XsUntypedAtomic,
            ItemType.GYearMonth => item is Xdm.XsGYearMonth,
            ItemType.GYear => item is Xdm.XsGYear,
            ItemType.GMonthDay => item is Xdm.XsGMonthDay,
            ItemType.GDay => item is Xdm.XsGDay,
            ItemType.GMonth => item is Xdm.XsGMonth,
            ItemType.HexBinary => item is Xdm.XdmValue v1 && v1.Type == Xdm.XdmType.HexBinary,
            ItemType.Base64Binary => item is Xdm.XdmValue v2 && v2.Type == Xdm.XdmType.Base64Binary,
            ItemType.Node => item is PhoenixmlDb.Xdm.Nodes.XdmNode or PhoenixmlDb.Xdm.TextNodeItem,
            ItemType.Element => item is PhoenixmlDb.Xdm.Nodes.XdmElement,
            ItemType.Attribute => item is PhoenixmlDb.Xdm.Nodes.XdmAttribute,
            ItemType.Text => item is PhoenixmlDb.Xdm.Nodes.XdmText or PhoenixmlDb.Xdm.TextNodeItem,
            ItemType.Comment => item is PhoenixmlDb.Xdm.Nodes.XdmComment,
            ItemType.Document => item is PhoenixmlDb.Xdm.Nodes.XdmDocument,
            ItemType.Namespace => item is PhoenixmlDb.Xdm.Nodes.XdmNamespace,
            ItemType.ProcessingInstruction => item is PhoenixmlDb.Xdm.Nodes.XdmProcessingInstruction,
            ItemType.Function => item is XQueryFunction or IDictionary<object, object?> or List<object?>,
            ItemType.Map => item is Dictionary<object, object?> or IDictionary<object, object?>,
            ItemType.Array => item is List<object?>,
            ItemType.Record => item is Dictionary<object, object?> or IDictionary<object, object?>,
            ItemType.Enum => item is string,
            ItemType.Union => true, // Union matching done in MatchesSequenceItemType with member types
            ItemType.SchemaElement => item is PhoenixmlDb.Xdm.Nodes.XdmElement, // Full matching via ISchemaProvider
            ItemType.SchemaAttribute => item is PhoenixmlDb.Xdm.Nodes.XdmAttribute, // Full matching via ISchemaProvider
            // xs:NOTATION: the typed value of a node whose type is derived from it (XML Schema
            // Part 2 §3.2.19); no value was ever an instance, so `data(@n) instance of
            // xs:NOTATION` was false and such a value passed for an xs:QName.
            ItemType.Notation => IsNotationValue(item),
            ItemType.Error => false, // xs:error — the empty union type; no value is ever an instance
            _ => false
        };
    }

    /// <summary>
    /// schema-element(N) against an element. The provider compares names by URI, so the element's
    /// namespace is resolved through the store first; the id-based overload it replaces looked the
    /// declaration up in no namespace and so matched nothing in a schema with a target namespace.
    /// </summary>
    internal static bool MatchesSchemaElementTest(Xdm.Nodes.XdmElement element, string? declarationNamespace,
        string declarationLocalName, ISchemaProvider schemaProvider, Func<NamespaceId, string?>? namespaceResolver)
    {
        if (namespaceResolver is null)
            return schemaProvider.MatchesSchemaElement(element, declarationNamespace ?? "", declarationLocalName);
        var uri = element.Namespace == NamespaceId.None ? "" : namespaceResolver(element.Namespace) ?? "";
        // A nilled element matches only where the declaration of its name is nillable (XPath
        // 3.1 §2.5.5.3): a local element may be nillable where the global one it substitutes
        // through is not (QT3 substitution-024/025).
        return schemaProvider.MatchesSchemaElement(uri, element.LocalName, element.TypeAnnotation,
                declarationNamespace ?? "", declarationLocalName)
            && (!IsNilled(element, null) || schemaProvider.IsNillableElementDeclaration(uri, element.LocalName));
    }

    /// <summary>schema-attribute(N) against an attribute; see <see cref="MatchesSchemaElementTest"/>.</summary>
    internal static bool MatchesSchemaAttributeTest(Xdm.Nodes.XdmAttribute attribute, string? declarationNamespace,
        string declarationLocalName, ISchemaProvider schemaProvider, Func<NamespaceId, string?>? namespaceResolver)
    {
        if (namespaceResolver is null)
            return schemaProvider.MatchesSchemaAttribute(attribute, declarationNamespace ?? "", declarationLocalName);
        var uri = attribute.Namespace == NamespaceId.None ? "" : namespaceResolver(attribute.Namespace) ?? "";
        return schemaProvider.MatchesSchemaAttribute(uri, attribute.LocalName, attribute.TypeAnnotation,
            declarationNamespace ?? "", declarationLocalName);
    }

    /// <summary>
    /// Checks if an item matches a full sequence type (including named element/document constraints).
    /// When <paramref name="schemaProvider"/> is supplied, schema-element/schema-attribute names
    /// are matched through the provider — covering substitution groups and type-annotation
    /// subsumption. When null, falls back to local-name-only matching (legacy behavior, also
    /// what shows up at most call sites that don't have provider access in scope).
    /// </summary>
    public static bool MatchesSequenceItemType(object? item, XdmSequenceType seqType,
        ISchemaProvider? schemaProvider = null, Func<NamespaceId, string?>? namespaceResolver = null)
    {
        if (!MatchesItemType(item, seqType.ItemType) || !MatchesUpdatingAssertion(item, seqType))
            return false;

        // xs:dateTimeStamp: only a value of that type, not every xs:dateTime with a timezone (see
        // MatchesType). treat as xs:dateTimeStamp took an xs:dateTime.
        if (seqType.ItemType == ItemType.DateTime
            && (seqType.LocalTypeName ?? seqType.UnprefixedTypeName) == "dateTimeStamp"
            && item is not Xdm.XsDateTime { IsDateTimeStamp: true })
            return false;

        if (seqType.SchemaTypeLocalName is { } schemaLocal && item is not null
            && !MatchesSchemaSimpleType(item, seqType.SchemaTypeNamespace, schemaLocal, schemaProvider))
            return false;

        // Named element and attribute constraints: the local name AND the namespace, as MatchesType
        // tests them. Only an element's local name was tested, and no attribute name at all, so
        // treat as, a typed for binding and a declared node result took a node of another name.
        if (seqType.ElementName != null && item is PhoenixmlDb.Xdm.Nodes.XdmElement elem
            && !NameMatches(elem, elem.LocalName, elem.Namespace, seqType.ElementName, seqType.ElementNamespace, namespaceResolver))
            return false;
        if (seqType.AttributeName != null && item is PhoenixmlDb.Xdm.Nodes.XdmAttribute attr
            && !NameMatches(attr, attr.LocalName, attr.Namespace, seqType.AttributeName, seqType.AttributeNamespace, namespaceResolver))
            return false;

        // Check schema-element(name). With a provider, route through MatchesSchemaElement so
        // substitution-group members and elements with schema-derived type annotations match.
        // Without a provider, fall back to local-name comparison (best-effort).
        if (seqType.SchemaElementName != null && item is PhoenixmlDb.Xdm.Nodes.XdmElement schemaElem)
        {
            if (schemaProvider is not null)
            {
                if (!MatchesSchemaElementTest(schemaElem, seqType.SchemaElementNamespace,
                    seqType.SchemaElementName, schemaProvider, namespaceResolver))
                    return false;
            }
            else if (schemaElem.LocalName != seqType.SchemaElementName)
            {
                return false;
            }
        }

        // Check schema-attribute(name).
        if (seqType.SchemaAttributeName != null && item is PhoenixmlDb.Xdm.Nodes.XdmAttribute schemaAttr)
        {
            if (schemaProvider is not null)
            {
                if (!MatchesSchemaAttributeTest(schemaAttr, seqType.SchemaAttributeNamespace,
                    seqType.SchemaAttributeName, schemaProvider, namespaceResolver))
                    return false;
            }
            else if (schemaAttr.LocalName != seqType.SchemaAttributeName)
            {
                return false;
            }
        }

        // Check processing-instruction("name") constraint
        if (seqType.PIName != null && item is PhoenixmlDb.Xdm.Nodes.XdmProcessingInstruction pi)
        {
            if (pi.Target != seqType.PIName)
                return false;
        }

        // Check document-node(element(name)) constraint: a document, and its element passes the
        // inner test (read in the document's own store). Only "a document" was tested.
        if (seqType.DocumentElementName != null)
        {
            if (item is not PhoenixmlDb.Xdm.Nodes.XdmDocument document
                || DocumentElementLocalName(document, null) != seqType.DocumentElementName)
                return false;
            if (seqType.DocumentElementType is { } inner
                && (DocumentElementOf(document, null) is not { } documentElement
                    || !MatchesType([documentElement], inner, schemaProvider, namespaceResolver)))
                return false;
        }

        // map(K, V), array(T) and function(...) as R: the key, value, member and signature types, as
        // MatchesType tests them (a single item meets every occurrence indicator). Only the kind
        // was tested, so treat as and a typed for binding took any map, array or function
        // (XQ-TREAT-FOR-ITEM-TYPES).
        if ((seqType.MapKeyType != null || seqType.MapValueSequenceType != null || seqType.MapValueType != null
                || seqType.ArrayMemberType != null || seqType.FunctionParameterTypes != null || seqType.FunctionReturnType != null)
            && !MatchesType([item], seqType, schemaProvider, namespaceResolver))
            return false;

        // XPath 4.0: Check record field constraints
        if (seqType.RecordFields != null && item is IDictionary<object, object?> recordMap)
        {
            foreach (var (fieldName, fieldDef) in seqType.RecordFields)
            {
                var hasField = recordMap.ContainsKey(fieldName);
                if (!hasField && !fieldDef.Optional)
                    return false; // Required field missing
                if (hasField && fieldDef.Type != null)
                {
                    var fieldValue = recordMap[fieldName];
                    if (!MatchesSequenceItemType(fieldValue, fieldDef.Type, schemaProvider, namespaceResolver))
                        return false; // Field type mismatch
                }
            }
            // If not extensible, check that no extra fields exist
            if (!seqType.RecordExtensible)
            {
                foreach (var key in recordMap.Keys)
                {
                    if (key is string keyStr && !seqType.RecordFields.ContainsKey(keyStr))
                        return false; // Extra field not allowed
                }
            }
        }

        // XPath 4.0: Check union type — item must match at least one member type
        if (seqType.UnionTypes != null)
        {
            return seqType.UnionTypes.Any(memberType => MatchesSequenceItemType(item, memberType, schemaProvider, namespaceResolver));
        }

        // XPath 4.0: Check enum value constraint
        if (seqType.EnumValues != null && item is string strVal)
        {
            if (!seqType.EnumValues.Contains(strVal))
                return false; // Value not in enum
        }

        return true;
    }

    /// <summary>
    /// Validate a single argument against a declared parameter type for dynamic function calls.
    /// Raises XPTY0004 if the argument cannot be coerced to the parameter type.
    /// Function coercion rules (XPath 3.0 §3.1.5.1):
    ///   - untypedAtomic → cast to target type
    ///   - anyURI → string promotion
    ///   - numeric promotion: integer→decimal→float→double
    ///   - subtype substitution
    ///   - otherwise → XPTY0004
    /// </summary>
    public static void ValidateDynamicFunctionArg(object? arg, XdmSequenceType paramType, string funcName, int paramIndex)
    {
        if (paramType.ItemType == ItemType.Item || paramType.ItemType == ItemType.AnyAtomicType)
            return; // item() and xs:anyAtomicType accept anything

        // Handle sequences
        if (arg is object?[] arr)
        {
            if (arr.Length == 0 && paramType.Occurrence is Occurrence.ExactlyOne or Occurrence.OneOrMore)
                throw new XQueryRuntimeException("XPTY0004",
                    $"Function {funcName}(): parameter {paramIndex + 1} requires a value, got empty sequence");
            foreach (var item in arr)
                ValidateDynamicFunctionArgItem(item, paramType, funcName, paramIndex);
            return;
        }

        if (arg == null)
        {
            if (paramType.Occurrence is Occurrence.ExactlyOne or Occurrence.OneOrMore)
                throw new XQueryRuntimeException("XPTY0004",
                    $"Function {funcName}(): parameter {paramIndex + 1} requires a value, got empty sequence");
            return;
        }

        ValidateDynamicFunctionArgItem(arg, paramType, funcName, paramIndex);
    }

    private static void ValidateDynamicFunctionArgItem(object? item, XdmSequenceType paramType, string funcName, int paramIndex)
    {
        if (item == null) return;

        if (!MatchesUpdatingAssertion(item, paramType))
            throw UpdatingAssertionMismatch(item, paramType, $"Function {funcName}(): parameter {paramIndex + 1}");

        // untypedAtomic is cast to an atomic target type (coercion rule). A node, map, array or function
        // type takes no atomic value: name(xs:untypedAtomic('x')) is XPTY0004.
        if (item is Xdm.XsUntypedAtomic or Xdm.XsTypedString { TypeName: "untypedAtomic" }
            && !paramType.ItemType.IsNodeKind()
            && paramType.ItemType is not (ItemType.Map or ItemType.Array or ItemType.Function or ItemType.Record))
            return;

        // Nodes passed to atomic-typed parameters will be atomized by the function call mechanism.
        // The atomized value is untypedAtomic (for untyped elements), which can be coerced to any type.
        // So nodes are always allowed when the target is an atomic type.
        if (item is Xdm.Nodes.XdmNode || item is Xdm.TextNodeItem)
        {
            // If the parameter expects a node or item type, check normally below.
            // If it expects an atomic type, allow it (atomization + untypedAtomic coercion will handle it).
            // A map, array, function or record type is not atomic: a node is never one of those, and is
            // checked below (XPTY0004). transform(<options/>) gave FOXT0001.
            if (!paramType.ItemType.IsNodeKind()
                && paramType.ItemType is not (ItemType.Item or ItemType.Map or ItemType.Array or ItemType.Function or ItemType.Record))
                return;
        }

        // Check if item already matches the declared type
        if (MatchesItemType(item, paramType.ItemType))
            return;

        // Numeric promotion: integer → decimal → float → double
        if (paramType.ItemType == ItemType.Double && (item is int or long or BigInteger or decimal or float))
            return;
        if (paramType.ItemType == ItemType.Float && (item is int or long or BigInteger or decimal))
            return;
        if (paramType.ItemType == ItemType.Decimal && (item is int or long or BigInteger))
            return;

        // anyURI → string promotion
        if (paramType.ItemType == ItemType.String && item is Xdm.XsAnyUri)
            return;
        if (paramType.ItemType == ItemType.String && item is Xdm.XsTypedString uts && uts.TypeName == "anyURI")
            return;

        // Node subtype: element/attribute/text/etc. are subtypes of node
        if (paramType.ItemType == ItemType.Node && item is Xdm.Nodes.XdmNode)
            return;

        // Function types: function items match function(*)
        if (paramType.ItemType == ItemType.Function && item is XQueryFunction)
            return;

        // Map: maps match map(*)
        if (paramType.ItemType == ItemType.Map && item is IDictionary<object, object?>)
            return;

        // Array: arrays match array(*)
        if (paramType.ItemType == ItemType.Array && item is IList<object?>)
            return;

        throw new XQueryRuntimeException("XPTY0004",
            $"Function {funcName}(): argument {paramIndex + 1} of type {item.GetType().Name} does not match required type {paramType}");
    }

    public static bool DeepEquals(object? a, object? b, StringComparison stringComparison = StringComparison.Ordinal,
        INodeProvider? nodeProvider = null)
    {
        // An array member or map value held as a one-item sequence is that item, and an empty
        // one is the empty sequence. Unwrapped further down, after the type checks, the
        // sequence met a number as "not numeric" first: array:for-each(["a"],
        // string-to-codepoints#1), whose member is a built-in's one-item result, was not
        // deep-equal to [97] (QT3 d1e57818).
        while (a is object?[] { Length: 1 } oneA) a = oneA[0];
        while (b is object?[] { Length: 1 } oneB) b = oneB[0];
        if (a is object?[] { Length: 0 }) a = null;
        if (b is object?[] { Length: 0 }) b = null;

        if (a == null && b == null)
            return true;
        if (a == null || b == null)
            return false;

        // Unwrap XsTypedString to plain string for comparison purposes
        if (a is Xdm.XsTypedString tsA) a = tsA.Value;
        if (b is Xdm.XsTypedString tsB) b = tsB.Value;

        // Unwrap derived-integer-typed values (xs:int, xs:long, …) to their CLR long so they
        // compare value-wise against plain integers (deep-equal is type-promoting within the
        // numeric type hierarchy, so xs:int 23 is deep-equal to xs:integer 23).
        if (a is Xdm.XsTypedInteger tiA) a = tiA.Value;
        if (b is Xdm.XsTypedInteger tiB) b = tiB.Value;

        // XDM Node deep-equal: compare by node kind, name, and content per XPath spec §15.3.1
        if (a is XdmNode nodeA && b is XdmNode nodeB)
            return DeepEqualsNodes(nodeA, nodeB, stringComparison, nodeProvider);

        // Node vs non-node: never equal
        if (a is XdmNode || b is XdmNode)
            return false;

        // XPath deep-equal requires same primitive type for atomic values.
        // Numeric types (int, long, decimal, double, float) are all comparable.
        // Strings are only comparable with strings. Different primitive types → false.
        var aIsNumeric = a is int or long or double or float or decimal or BigInteger;
        var bIsNumeric = b is int or long or double or float or decimal or BigInteger;

        if (aIsNumeric && bIsNumeric)
        {
            // BigInteger comparison — avoid double precision loss
            if (a is BigInteger || b is BigInteger)
            {
                if (a is double or float || b is double or float)
                {
                    var x = Convert.ToDouble(a);
                    var y = Convert.ToDouble(b);
                    if (double.IsNaN(x) && double.IsNaN(y)) return true;
                    return x == y;
                }
                var abi = a is BigInteger ba ? ba : (BigInteger)Convert.ToInt64(a);
                var bbi = b is BigInteger bb ? bb : (BigInteger)Convert.ToInt64(b);
                return abi == bbi;
            }
            // Per XPath F&O §15.3.1: if either is float (not double), compare as float.
            // If either is double, compare as double. Otherwise compare as decimal.
            bool aIsFloat = a is float;
            bool bIsFloat = b is float;
            bool aIsDouble = a is double;
            bool bIsDouble = b is double;
            if ((aIsFloat || bIsFloat) && !aIsDouble && !bIsDouble)
            {
                var fa = Convert.ToSingle(a);
                var fb = Convert.ToSingle(b);
                if (float.IsNaN(fa) && float.IsNaN(fb)) return true;
                return fa == fb;
            }
            var da = Convert.ToDouble(a);
            var db = Convert.ToDouble(b);
            // deep-equal considers NaN equal to NaN (unlike value comparison)
            if (double.IsNaN(da) && double.IsNaN(db)) return true;
            return da == db;
        }

        if (aIsNumeric != bIsNumeric)
            return false; // One numeric, other not — different primitive types

        // Both are non-numeric: compare by type then value
        if (a is bool && b is bool)
            return (bool)a == (bool)b;
        if (a is bool || b is bool)
            return false;

        // Namespace nodes: equal if same prefix and same URI
        if (a is XdmNamespace nsA && b is XdmNamespace nsB)
            return string.Equals(nsA.Prefix, nsB.Prefix, StringComparison.Ordinal)
                && string.Equals(nsA.Uri, nsB.Uri, stringComparison);
        if (a is XdmNamespace || b is XdmNamespace)
            return false;

        // Array deep-equal: same size + all members deep-equal
        if (a is List<object?> arrA && b is List<object?> arrB)
        {
            if (arrA.Count != arrB.Count) return false;
            for (int i = 0; i < arrA.Count; i++)
                if (!DeepEquals(arrA[i], arrB[i], stringComparison, nodeProvider)) return false;
            return true;
        }
        if (a is List<object?> || b is List<object?>)
            return false; // array vs non-map

        // Sequence deep-equal: array members can be sequences (object?[], string[], etc.)
        // Compare element-by-element. Note: List<object?> is XDM array (handled above).
        if (a is Array seqA && b is Array seqB)
        {
            if (seqA.Length != seqB.Length) return false;
            for (int i = 0; i < seqA.Length; i++)
                if (!DeepEquals(seqA.GetValue(i), seqB.GetValue(i), stringComparison, nodeProvider)) return false;
            return true;
        }
        // One is a sequence, other is not — not equal (unless single-item sequence matches the item)
        if (a is Array singleSeqA && singleSeqA.Length == 1)
            return DeepEquals(singleSeqA.GetValue(0), b, stringComparison, nodeProvider);
        if (b is Array singleSeqB && singleSeqB.Length == 1)
            return DeepEquals(a, singleSeqB.GetValue(0), stringComparison, nodeProvider);

        // Map deep-equal: same keys + same values for each key
        if (a is IDictionary<object, object?> mapA && b is IDictionary<object, object?> mapB)
        {
            if (mapA.Count != mapB.Count) return false;
            foreach (var kv in mapA)
            {
                if (!mapB.TryGetValue(kv.Key, out var bVal)) return false;
                if (!DeepEquals(kv.Value, bVal, stringComparison, nodeProvider)) return false;
            }
            return true;
        }
        if (a is IDictionary<object, object?> || b is IDictionary<object, object?>)
            return false; // map vs non-map

        // xs:anyURI and xs:string are comparable in deep-equal (XPath spec: anyURI is promotable to string)
        if ((a is Xdm.XsAnyUri || a is string) && (b is Xdm.XsAnyUri || b is string))
            return string.Equals(a.ToString(), b.ToString(), stringComparison);

        // xs:untypedAtomic and xs:string are comparable
        if ((a is Xdm.XsUntypedAtomic || a is string) && (b is Xdm.XsUntypedAtomic || b is string))
            return string.Equals(a.ToString(), b.ToString(), stringComparison);

        // Date/time types: different types are not deep-equal (e.g., xs:date vs xs:string)
        if (a.GetType() != b.GetType())
            return false;

        // Date/time value comparison using eq semantics (handles implicit timezone)
        if (a is Xdm.XsDateTime dtA && b is Xdm.XsDateTime dtB)
            return dtA.CompareTo(dtB) == 0;
        if (a is Xdm.XsDate dateA && b is Xdm.XsDate dateB)
            return dateA.CompareTo(dateB) == 0;
        if (a is Xdm.XsTime timeA && b is Xdm.XsTime timeB)
            return timeA.CompareTo(timeB) == 0;
        // Duration value comparison
        if (a is Xdm.XsDuration durA && b is Xdm.XsDuration durB)
            return durA.TotalMonths == durB.TotalMonths && durA.DayTime == durB.DayTime;
        if (a is Xdm.YearMonthDuration ymdA && b is Xdm.YearMonthDuration ymdB)
            return ymdA.TotalMonths == ymdB.TotalMonths;
        if (a is Xdm.DayTimeDuration dtdA && b is Xdm.DayTimeDuration dtdB)
            return dtdA.TotalSeconds == dtdB.TotalSeconds;

        // Two xs:QName values are equal when their namespace URI and local name match; the
        // prefix is not part of the identity. Without this they fell to the ToString() fallback
        // below and were compared by their DEBUG rendering, so the same name spelled two ways —
        // "Q{uri}local" from one carrying an expanded namespace, "prefix:local" from one
        // carrying only a runtime namespace — compared unequal. This is the same rule the eq
        // operator already applies (see the QName arm of the value-comparison path); deep-equal
        // simply never reached it.
        if (a is QName qnameA && b is QName qnameB)
        {
            if (!string.Equals(qnameA.LocalName, qnameB.LocalName, StringComparison.Ordinal))
                return false;
            var uriA = qnameA.ResolvedNamespace;
            var uriB = qnameB.ResolvedNamespace;
            if (uriA != null && uriB != null)
                return string.Equals(uriA, uriB, StringComparison.Ordinal);
            return qnameA.Namespace == qnameB.Namespace;
        }

        return string.Equals(a.ToString(), b.ToString(), stringComparison);
    }

    private static bool DeepEqualsNodes(XdmNode a, XdmNode b, StringComparison stringComparison,
        INodeProvider? nodeProvider)
    {
        // One call per level of the trees: on deeply nested ones, continue on a fresh stack.
        if (!StackGuard.HasRoom())
            return StackGuard.OnNewStack(() => DeepEqualsNodes(a, b, stringComparison, nodeProvider));
        // Different node kinds → not equal
        if (a.NodeKind != b.NodeKind)
            return false;

        switch (a)
        {
            case XdmElement elemA when b is XdmElement elemB:
                // Elements: same name (namespace + local name)
                if (elemA.LocalName != elemB.LocalName
                    || !SameNamespace(elemA, elemA.Namespace, elemB, elemB.Namespace, nodeProvider))
                    return false;
                // Compare attributes (order-independent): same count, each attribute in A has match in B
                var attrsA = GetAttributeNodes(elemA, nodeProvider);
                var attrsB = GetAttributeNodes(elemB, nodeProvider);
                if (attrsA.Count != attrsB.Count)
                    return false;
                foreach (var attrA in attrsA)
                {
                    var matchB = attrsB.FirstOrDefault(ab => ab.LocalName == attrA.LocalName
                        && SameNamespace(ab, ab.Namespace, attrA, attrA.Namespace, nodeProvider));
                    if (matchB == null || !string.Equals(attrA.Value, matchB.Value, stringComparison))
                        return false;
                }
                // Types of different content varieties are never deep-equal, and two elements of
                // simple content compare their typed values (F&O 3.1 §14.2.1). Their text was
                // compared, so xs:integer 2012 equalled xs:gYear 2012, and an element of a
                // mixed type one of a simple type (QT3 K2-SeqDeepEqualFunc-36..42).
                if (ElementContentVariety(elemA) is { } varietyA && ElementContentVariety(elemB) is { } varietyB)
                {
                    if (varietyA != varietyB)
                        return false;
                    if (varietyA == ContentVariety.Simple)
                    {
                        var typedA = QueryExecutionContext.AtomizeTyped(elemA, nodeProvider);
                        var typedB = QueryExecutionContext.AtomizeTyped(elemB, nodeProvider);
                        var itemsA = typedA as object?[] ?? (typedA is null ? [] : [typedA]);
                        var itemsB = typedB as object?[] ?? (typedB is null ? [] : [typedB]);
                        if (itemsA.Length != itemsB.Length)
                            return false;
                        for (var i = 0; i < itemsA.Length; i++)
                            if (!DeepEquals(itemsA[i], itemsB[i], stringComparison, nodeProvider))
                                return false;
                        return true;
                    }
                }
                // Compare children (order-dependent), skipping PIs and comments per XPath spec
                var childrenA = GetSignificantChildren(elemA, nodeProvider);
                var childrenB = GetSignificantChildren(elemB, nodeProvider);
                if (childrenA.Count != childrenB.Count)
                    return false;
                for (int i = 0; i < childrenA.Count; i++)
                    if (!DeepEqualsNodes(childrenA[i], childrenB[i], stringComparison, nodeProvider))
                        return false;
                return true;

            case XdmDocument docA when b is XdmDocument docB:
                // Documents: compare children, skipping PIs and comments per XPath spec
                var dChildrenA = GetSignificantChildren(docA, nodeProvider);
                var dChildrenB = GetSignificantChildren(docB, nodeProvider);
                if (dChildrenA.Count != dChildrenB.Count)
                    return false;
                for (int i = 0; i < dChildrenA.Count; i++)
                    if (!DeepEqualsNodes(dChildrenA[i], dChildrenB[i], stringComparison, nodeProvider))
                        return false;
                return true;

            case XdmAttribute attrA when b is XdmAttribute attrB:
                // Attributes: same name + same string value
                return attrA.LocalName == attrB.LocalName
                    && SameNamespace(attrA, attrA.Namespace, attrB, attrB.Namespace, nodeProvider)
                    && string.Equals(attrA.Value, attrB.Value, stringComparison);

            case XdmProcessingInstruction piA when b is XdmProcessingInstruction piB:
                // PIs: same target + same value
                return string.Equals(piA.Target, piB.Target, StringComparison.Ordinal)
                    && string.Equals(piA.Value, piB.Value, stringComparison);

            case XdmText textA when b is XdmText textB:
                return string.Equals(textA.Value, textB.Value, stringComparison);

            case XdmComment commentA when b is XdmComment commentB:
                return string.Equals(commentA.Value, commentB.Value, stringComparison);

            default:
                // Same kind, compare string values
                return string.Equals(a.StringValue, b.StringValue, stringComparison);
        }
    }

    /// <summary>
    /// Whether two names are in one namespace. Namespace ids are numbers of a store, so the names
    /// of nodes of stores are compared by URI, each read in its own store; two stores can give one
    /// URI two ids, or two URIs one id, and the ids were compared. Nodes no store holds, and an id
    /// no store knows, compare by id as before.
    /// </summary>
    private static bool SameNamespace(XdmNode a, NamespaceId nsA, XdmNode b, NamespaceId nsB, INodeProvider? nodeProvider)
    {
        if ((a.Store is null && b.Store is null) || (nsA == NamespaceId.None && nsB == NamespaceId.None))
            return nsA == nsB;
        var uriA = NodeNamespaces.UriOf(a, nsA, nodeProvider);
        var uriB = NodeNamespaces.UriOf(b, nsB, nodeProvider);
        return uriA is null || uriB is null ? nsA == nsB : uriA == uriB;
    }

    /// <summary>
    /// The provider to read the children and attributes of <paramref name="node"/> in: its own
    /// store, or, for a node no store holds, <paramref name="nodeProvider"/>. They were read in the
    /// given provider only: a node of another store got the nodes of that provider with the same
    /// ids, and with no provider it had none, so any two such nodes were deep-equal.
    /// </summary>
    private static INodeProvider? TreeReader(XdmNode node, INodeProvider? nodeProvider)
        => node.Store is null ? nodeProvider : NodeNamespaces.StoreOf(node, null);

    private static List<XdmAttribute> GetAttributeNodes(XdmElement elem, INodeProvider? nodeProvider)
    {
        nodeProvider = TreeReader(elem, nodeProvider);
        var attrs = new List<XdmAttribute>();
        foreach (var attrId in elem.Attributes)
        {
            if (nodeProvider?.GetNode(attrId) is XdmAttribute attr)
                attrs.Add(attr);
        }
        return attrs;
    }

    /// <summary>
    /// Returns element/text children only, filtering out PIs and comments
    /// as required by the XPath deep-equal specification.
    /// </summary>
    private static List<XdmNode> GetSignificantChildren(XdmNode node, INodeProvider? nodeProvider)
    {
        var children = GetChildNodes(node, nodeProvider);
        children.RemoveAll(c => c is XdmProcessingInstruction or XdmComment);
        return children;
    }

    private static List<XdmNode> GetChildNodes(XdmNode node, INodeProvider? nodeProvider)
    {
        nodeProvider = TreeReader(node, nodeProvider);
        var children = new List<XdmNode>();
        var childIds = node switch
        {
            XdmElement elem => elem.Children,
            XdmDocument doc => doc.Children,
            _ => System.Collections.Immutable.ImmutableArray<NodeId>.Empty
        };
        foreach (var childId in childIds)
        {
            var child = nodeProvider?.GetNode(childId);
            if (child != null)
                children.Add(child);
        }
        return children;
    }
}

// ═══════════════════════════════════════════════════════════════════════════
// XQuery Update Facility — Physical Operators
//
// Status: LIVE. Update operators collect PUL entries during evaluation.
// The PendingUpdateList on QueryExecutionContext accumulates primitives,
// and TransformOperator applies them via deep-copy + PendingUpdateApplicator.
// ═══════════════════════════════════════════════════════════════════════════
