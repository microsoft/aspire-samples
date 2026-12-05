using System.ComponentModel.DataAnnotations;

namespace AspireShop.BasketService.Models;

public class BasketItem : IValidatableObject
{
    public const int MaxQuantity = 99;

    public string? Id { get; set; }
    public int ProductId { get; set; }
    public decimal UnitPrice { get; set; }
    public decimal OldUnitPrice { get; set; }
    public int Quantity { get; set; }

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        List<ValidationResult>? results = null;

        if (Quantity is < 1 or > MaxQuantity)
        {
            results = [ new("Invalid number of units", [ "Quantity" ]) ];
        }

        return results ?? Enumerable.Empty<ValidationResult>();
    }
}
