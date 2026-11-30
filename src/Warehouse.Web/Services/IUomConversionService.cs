using Warehouse.Web.Domain;

namespace Warehouse.Web.Services;

public interface IUomConversionService
{
    decimal ConvertQuantity(
        decimal quantity,
        string fromUom,
        string toUom,
        string baseUom,
        IEnumerable<ItemUomConversion> conversions);
}
