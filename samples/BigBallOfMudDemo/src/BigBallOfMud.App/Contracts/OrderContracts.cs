namespace BigBallOfMud.Contracts;

public sealed record OrderRequest(Guid CustomerId, string Sku, int Quantity, decimal UnitPrice);

public sealed record OrderReceipt(Guid OrderId, Guid CustomerId, decimal Total, string Status);
