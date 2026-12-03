using Warehouse.Web.Domain;

namespace Warehouse.Web.Services;

public sealed record UomConversionCalculationResult(
    decimal ConvertedQuantity,
    int PrecisionScale,
    bool WasRounded,
    bool IsExact,
    string RoundingMode,
    decimal RemainderOrDifference,
    string RemainderUnit);

public interface IUomConversionService
{
    decimal ConvertQuantity(
        decimal quantity,
        string fromUom,
        string toUom,
        string baseUom,
        IEnumerable<ItemUomConversion> conversions);

    UomConversionCalculationResult CalculateConversion(
        decimal quantity,
        string fromUom,
        string toUom,
        string baseUom,
        IEnumerable<ItemUomConversion> conversions);
}
