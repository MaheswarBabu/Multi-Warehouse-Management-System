using System.Numerics;
using Warehouse.Web.Domain;

namespace Warehouse.Web.Services;

/// <summary>
/// Performs UOM conversions using exact base-10 scaled BigInteger intermediates
/// for multiplication and path combination, then normalizes results to .NET
/// decimal with scale 6 (MidpointRounding.AwayFromZero) and explicit remainder
/// metadata. Outputs are subject to .NET decimal range limits (~7.92e28) and
/// persisted conversion factors are constrained to PostgreSQL numeric(18,6).
/// </summary>
public sealed class UomConversionService : IUomConversionService
{
    public const int OutputPrecisionScale = 6;
    public const decimal MaxStoredNumeric18Scale6 = 999999999999.999999m;
    private static readonly BigInteger MaxDecimalMantissa = (BigInteger.One << 96) - 1;
    private static readonly BigInteger OutputScaleFactor = BigInteger.Pow(10, OutputPrecisionScale);

    public decimal ConvertQuantity(
        decimal quantity,
        string fromUom,
        string toUom,
        string baseUom,
        IEnumerable<ItemUomConversion> conversions)
    {
        return CalculateConversion(quantity, fromUom, toUom, baseUom, conversions).ConvertedQuantity;
    }

    public UomConversionCalculationResult CalculateConversion(
        decimal quantity,
        string fromUom,
        string toUom,
        string baseUom,
        IEnumerable<ItemUomConversion> conversions)
    {
        if (quantity < 0m)
        {
            throw new InvalidOperationException("Quantity cannot be negative.");
        }

        if (string.IsNullOrWhiteSpace(fromUom) || string.IsNullOrWhiteSpace(toUom))
        {
            throw new InvalidOperationException("FromUom and ToUom are required.");
        }

        var trimmedFrom = fromUom.Trim();
        var trimmedTo = toUom.Trim();
        var trimmedBase = baseUom.Trim();

        if (string.Equals(trimmedFrom, trimmedTo, StringComparison.OrdinalIgnoreCase))
        {
            return new UomConversionCalculationResult(
                ConvertedQuantity: quantity,
                PrecisionScale: OutputPrecisionScale,
                WasRounded: false,
                IsExact: true,
                RoundingMode: "Exact",
                RemainderOrDifference: 0m,
                RemainderUnit: trimmedFrom);
        }

        var activeConversions = conversions.Where(c => c.IsActive).ToList();

        // Resolve conversion legs as decimal numerator/denominator pairs, then evaluate
        // the combined path using BigInteger scaled arithmetic so large valid
        // numeric(18,6) multipliers never suffer silent 28-digit decimal truncation
        // before final rounding or range checking.
        var (leg1Num, leg1Den, leg2Num, leg2Den, isTwoHop) = ResolveConversionPath(
            trimmedFrom, trimmedTo, trimmedBase, activeConversions);

        var (qInt, qScale) = DecomposeDecimal(quantity);
        var (n1Int, n1Scale) = DecomposeDecimal(leg1Num);
        var (d1Int, d1Scale) = DecomposeDecimal(leg1Den);
        var (n2Int, n2Scale) = DecomposeDecimal(leg2Num);
        var (d2Int, d2Scale) = DecomposeDecimal(leg2Den);

        // Total exact target ratio: (q * n1 * n2 * 10^(sd1 + sd2)) / (d1 * d2 * 10^(sq + s1 + s2))
        BigInteger totalFactorNum = n1Int * n2Int * BigInteger.Pow(10, d1Scale + d2Scale);
        BigInteger totalFactorDen = d1Int * d2Int * BigInteger.Pow(10, n1Scale + n2Scale);

        BigInteger exactTargetNum = qInt * totalFactorNum;
        BigInteger exactTargetDen = BigInteger.Pow(10, qScale) * totalFactorDen;

        // Reduce fraction before scaling to avoid unnecessary bit growth.
        BigInteger common = BigInteger.GreatestCommonDivisor(exactTargetNum, exactTargetDen);
        exactTargetNum /= common;
        exactTargetDen /= common;

        // Round at scale 6 using MidpointRounding.AwayFromZero over exact integers.
        BigInteger scaledTargetNum = exactTargetNum * OutputScaleFactor;
        var (roundedUnscaled, rem) = BigInteger.DivRem(scaledTargetNum, exactTargetDen);

        bool wasRounded = rem != BigInteger.Zero;
        if (wasRounded && (rem * 2) >= exactTargetDen)
        {
            roundedUnscaled += BigInteger.One;
        }

        if (!TryConvertToDecimal(roundedUnscaled, OutputPrecisionScale, out decimal roundedResult))
        {
            throw new InvalidOperationException(
                "Conversion result exceeds supported .NET decimal numeric range.");
        }

        if (!wasRounded)
        {
            return new UomConversionCalculationResult(
                ConvertedQuantity: roundedResult,
                PrecisionScale: OutputPrecisionScale,
                WasRounded: false,
                IsExact: true,
                RoundingMode: "Exact",
                RemainderOrDifference: 0m,
                RemainderUnit: trimmedFrom);
        }

        // Exact signed error in target unit: (exactTargetNum / exactTargetDen) - (roundedUnscaled / 10^6)
        BigInteger deltaTargetNum = exactTargetNum * OutputScaleFactor - roundedUnscaled * exactTargetDen;
        BigInteger deltaTargetDen = exactTargetDen * OutputScaleFactor;

        string remainderUnit;
        decimal remainderValue;

        // Prefer reporting the exact residual in source unit when representable as a finite decimal.
        BigInteger deltaSourceNum = deltaTargetNum * totalFactorDen;
        BigInteger deltaSourceDen = deltaTargetDen * totalFactorNum;
        if (TryConvertExactFractionToDecimal(deltaSourceNum, deltaSourceDen, out decimal sourceDelta))
        {
            remainderValue = sourceDelta;
            remainderUnit = trimmedFrom;
        }
        else if (isTwoHop)
        {
            // Next prefer exact intermediate base unit for two-hop conversions.
            BigInteger leg2FactorNum = n2Int * BigInteger.Pow(10, d2Scale);
            BigInteger leg2FactorDen = d2Int * BigInteger.Pow(10, n2Scale);
            BigInteger deltaBaseNum = deltaTargetNum * leg2FactorDen;
            BigInteger deltaBaseDen = deltaTargetDen * leg2FactorNum;

            if (TryConvertExactFractionToDecimal(deltaBaseNum, deltaBaseDen, out decimal baseDelta))
            {
                remainderValue = baseDelta;
                remainderUnit = trimmedBase;
            }
            else
            {
                remainderValue = RoundFractionToDecimal(deltaTargetNum, deltaTargetDen, scale: 18);
                remainderUnit = trimmedTo;
            }
        }
        else
        {
            remainderValue = RoundFractionToDecimal(deltaTargetNum, deltaTargetDen, scale: 18);
            remainderUnit = trimmedTo;
        }

        return new UomConversionCalculationResult(
            ConvertedQuantity: roundedResult,
            PrecisionScale: OutputPrecisionScale,
            WasRounded: true,
            IsExact: false,
            RoundingMode: "AwayFromZero",
            RemainderOrDifference: remainderValue,
            RemainderUnit: remainderUnit);
    }

    private static (decimal leg1Num, decimal leg1Den, decimal leg2Num, decimal leg2Den, bool isTwoHop) ResolveConversionPath(
        string fromUom,
        string toUom,
        string baseUom,
        List<ItemUomConversion> activeConversions)
    {
        // 1. Direct conversion: fromUom -> toUom
        var direct = activeConversions.FirstOrDefault(c =>
            string.Equals(c.FromUom, fromUom, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.ToUom, toUom, StringComparison.OrdinalIgnoreCase));

        if (direct != null)
        {
            if (direct.Multiplier <= 0m)
            {
                throw new InvalidOperationException($"Invalid non-positive multiplier for UOM conversion from '{fromUom}' to '{toUom}'.");
            }
            return (direct.Multiplier, 1m, 1m, 1m, false);
        }

        // 2. Inverse direct conversion: toUom -> fromUom
        var inverse = activeConversions.FirstOrDefault(c =>
            string.Equals(c.FromUom, toUom, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.ToUom, fromUom, StringComparison.OrdinalIgnoreCase));

        if (inverse != null)
        {
            if (inverse.Multiplier <= 0m)
            {
                throw new InvalidOperationException($"Invalid non-positive multiplier for UOM conversion from '{toUom}' to '{fromUom}'.");
            }
            return (1m, inverse.Multiplier, 1m, 1m, false);
        }

        // 3. Two-hop via baseUom: fromUom -> baseUom -> toUom
        decimal leg1Num = 1m, leg1Den = 1m;
        if (!string.Equals(fromUom, baseUom, StringComparison.OrdinalIgnoreCase))
        {
            var fromToBase = activeConversions.FirstOrDefault(c =>
                string.Equals(c.FromUom, fromUom, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.ToUom, baseUom, StringComparison.OrdinalIgnoreCase));

            if (fromToBase != null)
            {
                if (fromToBase.Multiplier <= 0m)
                {
                    throw new InvalidOperationException($"Invalid non-positive multiplier for UOM conversion from '{fromUom}' to '{baseUom}'.");
                }
                leg1Num = fromToBase.Multiplier;
            }
            else
            {
                var baseToFrom = activeConversions.FirstOrDefault(c =>
                    string.Equals(c.FromUom, baseUom, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.ToUom, fromUom, StringComparison.OrdinalIgnoreCase));

                if (baseToFrom != null)
                {
                    if (baseToFrom.Multiplier <= 0m)
                    {
                        throw new InvalidOperationException($"Invalid non-positive multiplier for UOM conversion from '{baseUom}' to '{fromUom}'.");
                    }
                    leg1Den = baseToFrom.Multiplier;
                }
                else
                {
                    throw new InvalidOperationException($"No UOM conversion path found between '{fromUom}' and base UOM '{baseUom}'.");
                }
            }
        }

        decimal leg2Num = 1m, leg2Den = 1m;
        if (!string.Equals(toUom, baseUom, StringComparison.OrdinalIgnoreCase))
        {
            var baseToTarget = activeConversions.FirstOrDefault(c =>
                string.Equals(c.FromUom, baseUom, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.ToUom, toUom, StringComparison.OrdinalIgnoreCase));

            if (baseToTarget != null)
            {
                if (baseToTarget.Multiplier <= 0m)
                {
                    throw new InvalidOperationException($"Invalid non-positive multiplier for UOM conversion from '{baseUom}' to '{toUom}'.");
                }
                leg2Num = baseToTarget.Multiplier;
            }
            else
            {
                var targetToBase = activeConversions.FirstOrDefault(c =>
                    string.Equals(c.FromUom, toUom, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.ToUom, baseUom, StringComparison.OrdinalIgnoreCase));

                if (targetToBase != null)
                {
                    if (targetToBase.Multiplier <= 0m)
                    {
                        throw new InvalidOperationException($"Invalid non-positive multiplier for UOM conversion from '{toUom}' to '{baseUom}'.");
                    }
                    leg2Den = targetToBase.Multiplier;
                }
                else
                {
                    throw new InvalidOperationException($"No UOM conversion path found between '{fromUom}' and '{toUom}'.");
                }
            }
        }

        return (leg1Num, leg1Den, leg2Num, leg2Den, true);
    }

    private static (BigInteger mantissa, int scale) DecomposeDecimal(decimal value)
    {
        int[] bits = decimal.GetBits(value);
        int scale = (bits[3] >> 16) & 0x7F;
        BigInteger low = (uint)bits[0];
        BigInteger mid = (uint)bits[1];
        BigInteger high = (uint)bits[2];
        BigInteger mantissa = low | (mid << 32) | (high << 64);
        if ((bits[3] & unchecked((int)0x80000000)) != 0)
        {
            mantissa = -mantissa;
        }
        return (mantissa, scale);
    }

    private static bool TryConvertExactFractionToDecimal(BigInteger num, BigInteger den, out decimal result)
    {
        result = 0m;
        if (num.IsZero)
        {
            return true;
        }

        BigInteger gcd = BigInteger.GreatestCommonDivisor(BigInteger.Abs(num), den);
        num /= gcd;
        den /= gcd;

        // A reduced fraction terminates in base-10 iff den is of the form 2^p2 * 5^p5.
        int p2 = 0;
        while ((den & 1) == 0)
        {
            den >>= 1;
            p2++;
        }

        int p5 = 0;
        while (den % 5 == 0)
        {
            den /= 5;
            p5++;
        }

        if (den != BigInteger.One)
        {
            return false;
        }

        int scale = Math.Max(p2, p5);
        if (scale > 28)
        {
            return false;
        }

        BigInteger factor2 = p2 < scale ? BigInteger.Pow(2, scale - p2) : BigInteger.One;
        BigInteger factor5 = p5 < scale ? BigInteger.Pow(5, scale - p5) : BigInteger.One;
        BigInteger unscaled = num * factor2 * factor5;

        return TryConvertToDecimal(unscaled, scale, out result);
    }

    private static decimal RoundFractionToDecimal(BigInteger num, BigInteger den, int scale)
    {
        bool negative = num.Sign < 0;
        BigInteger absNum = BigInteger.Abs(num);
        BigInteger scaled = absNum * BigInteger.Pow(10, scale);
        var (q, rem) = BigInteger.DivRem(scaled, den);
        if ((rem * 2) >= den)
        {
            q += BigInteger.One;
        }

        // If rounding at scale 18 drops below decimal resolution, progressively reduce scale if needed.
        while (!TryConvertToDecimal(negative ? -q : q, scale, out decimal value))
        {
            if (scale == 0)
            {
                throw new InvalidOperationException(
                    "Conversion remainder exceeds supported .NET decimal numeric range.");
            }
            q /= 10;
            scale--;
        }

        TryConvertToDecimal(negative ? -q : q, scale, out decimal finalValue);
        return finalValue;
    }

    private static bool TryConvertToDecimal(BigInteger unscaled, int scale, out decimal result)
    {
        result = 0m;
        bool isNegative = unscaled.Sign < 0;
        BigInteger absVal = BigInteger.Abs(unscaled);

        // Trim redundant trailing zeros so scale fits cleanly within [0, 28].
        while (scale > 0 && absVal % 10 == 0)
        {
            absVal /= 10;
            scale--;
        }

        if (scale > 28 || absVal > MaxDecimalMantissa)
        {
            return false;
        }

        int lo = (int)(uint)(absVal & uint.MaxValue);
        int mid = (int)(uint)((absVal >> 32) & uint.MaxValue);
        int hi = (int)(uint)((absVal >> 64) & uint.MaxValue);
        result = new decimal(lo, mid, hi, isNegative, (byte)scale);
        return true;
    }
}
