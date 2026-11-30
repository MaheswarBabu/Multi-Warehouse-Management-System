using Warehouse.Web.Domain;

namespace Warehouse.Web.Services;

public sealed class UomConversionService : IUomConversionService
{
    public decimal ConvertQuantity(
        decimal quantity,
        string fromUom,
        string toUom,
        string baseUom,
        IEnumerable<ItemUomConversion> conversions)
    {
        if (string.Equals(fromUom, toUom, StringComparison.OrdinalIgnoreCase))
        {
            return quantity;
        }

        var activeConversions = conversions.Where(c => c.IsActive).ToList();

        // 1. Check direct conversion: fromUom -> toUom
        var direct = activeConversions.FirstOrDefault(c =>
            string.Equals(c.FromUom, fromUom, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.ToUom, toUom, StringComparison.OrdinalIgnoreCase));

        if (direct != null)
        {
            return quantity * direct.Multiplier;
        }

        // 2. Check inverse direct conversion: toUom -> fromUom
        var inverse = activeConversions.FirstOrDefault(c =>
            string.Equals(c.FromUom, toUom, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.ToUom, fromUom, StringComparison.OrdinalIgnoreCase));

        if (inverse != null)
        {
            if (inverse.Multiplier == 0m)
            {
                throw new InvalidOperationException($"Invalid zero multiplier for UOM conversion from '{toUom}' to '{fromUom}'.");
            }
            return decimal.Round(quantity / inverse.Multiplier, 6, MidpointRounding.AwayFromZero);
        }

        // 3. Convert via baseUom: fromUom -> baseUom -> toUom
        decimal toBaseQty;
        if (string.Equals(fromUom, baseUom, StringComparison.OrdinalIgnoreCase))
        {
            toBaseQty = quantity;
        }
        else
        {
            var fromToBase = activeConversions.FirstOrDefault(c =>
                string.Equals(c.FromUom, fromUom, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(c.ToUom, baseUom, StringComparison.OrdinalIgnoreCase));

            if (fromToBase != null)
            {
                toBaseQty = quantity * fromToBase.Multiplier;
            }
            else
            {
                var baseToFrom = activeConversions.FirstOrDefault(c =>
                    string.Equals(c.FromUom, baseUom, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(c.ToUom, fromUom, StringComparison.OrdinalIgnoreCase));

                if (baseToFrom != null && baseToFrom.Multiplier != 0m)
                {
                    toBaseQty = decimal.Round(quantity / baseToFrom.Multiplier, 6, MidpointRounding.AwayFromZero);
                }
                else
                {
                    throw new InvalidOperationException($"No UOM conversion path found between '{fromUom}' and base UOM '{baseUom}'.");
                }
            }
        }

        if (string.Equals(toUom, baseUom, StringComparison.OrdinalIgnoreCase))
        {
            return toBaseQty;
        }

        // Now from baseUom -> toUom
        var baseToTarget = activeConversions.FirstOrDefault(c =>
            string.Equals(c.FromUom, baseUom, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.ToUom, toUom, StringComparison.OrdinalIgnoreCase));

        if (baseToTarget != null)
        {
            return toBaseQty * baseToTarget.Multiplier;
        }

        var targetToBase = activeConversions.FirstOrDefault(c =>
            string.Equals(c.FromUom, toUom, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(c.ToUom, baseUom, StringComparison.OrdinalIgnoreCase));

        if (targetToBase != null && targetToBase.Multiplier != 0m)
        {
            return decimal.Round(toBaseQty / targetToBase.Multiplier, 6, MidpointRounding.AwayFromZero);
        }

        throw new InvalidOperationException($"No UOM conversion path found between '{fromUom}' and '{toUom}'.");
    }
}
