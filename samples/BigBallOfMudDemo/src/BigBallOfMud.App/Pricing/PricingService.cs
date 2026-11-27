using BigBallOfMud.Contracts;

namespace BigBallOfMud.Pricing;

/// <summary>
/// Pure DomainCore pricing calculator — zero dependency back to Orders, zero external I/O.
/// </summary>
public sealed class PricingService
{
    public decimal CalculateDiscountedTotal(OrderRequest request, decimal loyaltyMultiplier) =>
        request.Quantity * request.UnitPrice * loyaltyMultiplier;
}
