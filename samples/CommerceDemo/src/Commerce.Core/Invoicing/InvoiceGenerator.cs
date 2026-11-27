using Commerce.Contracts;

namespace Commerce.Core.Ledger;

public sealed class InvoiceGenerator
{
    public InvoiceSummary GenerateForOrder(OrderSummary order, MemberTierChangedEvent tierSnapshot)
    {
        var total = order.Subtotal * (1m - tierSnapshot.DiscountRate);
        return new InvoiceSummary(order.OrderId, order.MemberId, order.Subtotal, tierSnapshot.DiscountRate, total);
    }
}
