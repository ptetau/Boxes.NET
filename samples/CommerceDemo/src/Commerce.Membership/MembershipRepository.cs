namespace Commerce.Membership;

public sealed class MembershipRepository
{
    public decimal GetDiscountRate(Guid memberId) =>
        memberId == Guid.Empty ? 0.00m : 0.15m;
}
