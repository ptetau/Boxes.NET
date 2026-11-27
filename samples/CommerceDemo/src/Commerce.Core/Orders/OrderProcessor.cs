using Commerce.Contracts;
using Commerce.Core.Ledger;

namespace Commerce.Core.Orders;

public sealed class OrderLookupService
{
    public OrderSummary GetOrder(Guid orderId, Guid memberId, decimal subtotal) =>
        new(orderId, memberId, subtotal);
}

public sealed class OrderProcessor
{
    private readonly InvoiceGenerator _ledger = new();

    public InvoiceSummary SubmitOrder(Guid orderId, Guid memberId, decimal subtotal, MemberTierChangedEvent tierSnapshot)
    {
        var summary = new OrderSummary(orderId, memberId, subtotal);
        return _ledger.GenerateForOrder(summary, tierSnapshot);
    }
}
