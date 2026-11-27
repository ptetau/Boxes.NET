using BigBallOfMud.Contracts;
using BigBallOfMud.Orders;

namespace BigBallOfMud.Api;

/// <summary>
/// Presentation boundary — talks only to Orders and Contracts, never directly to Infrastructure.
/// </summary>
public sealed class CheckoutController(OrderService orders)
{
    public OrderReceipt PostCheckout(OrderRequest request)
    {
        _ = orders.GetInvoiceCount();
        return orders.PlaceOrder(request);
    }
}
