namespace Commerce.Contracts;

public sealed record OrderSummary(Guid OrderId, Guid MemberId, decimal Subtotal);

public sealed record InvoiceSummary(
    Guid OrderId,
    Guid MemberId,
    decimal Subtotal,
    decimal DiscountRate,
    decimal Total);
