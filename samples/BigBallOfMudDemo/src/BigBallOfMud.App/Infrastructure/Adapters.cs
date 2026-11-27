using System.Net.Http;
using BigBallOfMud.Contracts;
using BigBallOfMud.Orders;

namespace BigBallOfMud.Infrastructure;

/// <summary>
/// Infrastructure adapters implementing inverted Port interfaces defined in BigBallOfMud.Orders.
/// External I/O (System.IO, System.Net.Http) is strictly isolated here.
/// </summary>
public sealed class SqlInvoiceStore : IOrderStorePort
{
    public void SaveInvoice(OrderReceipt receipt) =>
        File.AppendAllText("/tmp/invoices.log", $"{receipt.OrderId}:{receipt.Total}\n");

    public int CountSavedInvoices() => File.Exists("/tmp/invoices.log") ? 1 : 0;

    public void WriteAuditEntry(string message) =>
        File.AppendAllText("/tmp/audit.log", message + "\n");
}

public sealed class EmailNotifier : INotificationPort
{
    private readonly HttpClient _http = new();

    public string BuildWebhookUrl(Guid customerId) =>
        _http.BaseAddress?.ToString() ?? $"https://notify.local/{customerId}";
}
