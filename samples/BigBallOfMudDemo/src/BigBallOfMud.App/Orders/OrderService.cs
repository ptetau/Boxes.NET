using BigBallOfMud.Contracts;
using BigBallOfMud.Pricing;

namespace BigBallOfMud.Orders;

/// <summary>
/// Pure DomainCore order orchestrator — depends only on Pricing, Contracts, and its own Port interfaces.
/// Zero System.IO, zero System.Net.Http, zero concrete Infrastructure references.
/// </summary>
public sealed class OrderService(
    PricingService pricing,
    IOrderStorePort store,
    INotificationPort notifier)
{
    public decimal GetLoyaltyMultiplier(Guid customerId) =>
        customerId == Guid.Empty ? 1.0m : 0.9m;

    public int GetInvoiceCount() => store.CountSavedInvoices();

    public OrderReceipt PlaceOrder(OrderRequest request)
    {
        var multiplier = GetLoyaltyMultiplier(request.CustomerId);
        var total = pricing.CalculateDiscountedTotal(request, multiplier);

        store.WriteAuditEntry($"order:{request.CustomerId}");
        var receipt = new OrderReceipt(Guid.NewGuid(), request.CustomerId, total, "Placed");
        store.SaveInvoice(receipt);
        _ = notifier.BuildWebhookUrl(request.CustomerId);
        return receipt;
    }
}
