using Verifiable.Contracts;
using Boxes.Core.Domain;

namespace Boxes.Core.Engines;

public static class TelemetryMath
{
    /// <summary>
    /// Computes Martin's Instability metric I = Ce / (Ca + Ce) in [0.0, 1.0].
    /// Isolated components (Ca == 0 and Ce == 0) have instability 0.0.
    /// </summary>
    [CheckedArithmetic]
    public static UnitInterval ComputeInstability(
        NonNegativeCount afferentCoupling,
        NonNegativeCount efferentCoupling)
    {
        Spec.Ensures<UnitInterval>(
            result => result.Value >= 0m && result.Value <= 1m,
            "Martin's Instability I = Ce / (Ca + Ce) always lies in [0.0, 1.0].");
        Spec.Ensures<UnitInterval>(
            result => efferentCoupling.Value != 0 || result.Value == 0m,
            "A component with zero outgoing dependencies has instability 0.0 (maximally stable).");
        Spec.Ensures<UnitInterval>(
            result => afferentCoupling.Value != 0 || efferentCoupling.Value == 0 || result.Value == 1m,
            "A component with outgoing dependencies and no incoming dependents has instability 1.0.");

        if (efferentCoupling.Value == 0)
        {
            return UnitInterval.From(0m);
        }

        if (afferentCoupling.Value == 0)
        {
            return UnitInterval.From(1m);
        }

        int total = afferentCoupling.Value + efferentCoupling.Value;
        decimal raw = (decimal)efferentCoupling.Value / (decimal)total;
        decimal rounded = decimal.Round(raw, 4, MidpointRounding.AwayFromZero);
        if (rounded < 0m)
        {
            return UnitInterval.From(0m);
        }

        if (rounded > 1m)
        {
            return UnitInterval.From(1m);
        }

        return UnitInterval.From(rounded);
    }

    /// <summary>
    /// Constructs CouplingMetrics satisfying the instability boundary laws.
    /// </summary>
    public static CouplingMetrics CreateCouplingMetrics(
        ComponentId componentId,
        NonNegativeCount afferentCoupling,
        NonNegativeCount efferentCoupling)
    {
        var instability = ComputeInstability(afferentCoupling, efferentCoupling);
        return new CouplingMetrics(componentId, afferentCoupling, efferentCoupling, instability);
    }

    /// <summary>
    /// Joins two connascence classifications by selecting the highest coupling severity.
    /// </summary>
    public static ConnascenceLevel MaxConnascence(ConnascenceLevel left, ConnascenceLevel right)
    {
        Spec.Ensures<ConnascenceLevel>(
            result => result >= left && result >= right && (result == left || result == right),
            "Edge connascence is the lattice supremum (maximum severity) across observed call sites.");

        return left >= right ? left : right;
    }

    /// <summary>
    /// Computes normalized Git co-change volatility ratio in [0.0, 1.0].
    /// </summary>
    public static UnitInterval ComputeCoChangeScore(
        NonNegativeCount sharedCommits,
        NonNegativeCount totalRelevantCommits)
    {
        Spec.Ensures<UnitInterval>(
            result => result.Value >= 0m && result.Value <= 1m,
            "Git temporal co-change score is always normalized to [0.0, 1.0].");
        Spec.Ensures<UnitInterval>(
            result => sharedCommits.Value != 0 || result.Value == 0m,
            "Zero shared commits yields a 0.0 co-change score.");

        if (sharedCommits.Value == 0 || totalRelevantCommits.Value == 0)
        {
            return UnitInterval.From(0m);
        }

        if (sharedCommits.Value >= totalRelevantCommits.Value)
        {
            return UnitInterval.From(1m);
        }

        decimal raw = (decimal)sharedCommits.Value / (decimal)totalRelevantCommits.Value;
        decimal rounded = decimal.Round(raw, 4, MidpointRounding.AwayFromZero);
        if (rounded < 0m)
        {
            return UnitInterval.From(0m);
        }

        if (rounded > 1m)
        {
            return UnitInterval.From(1m);
        }

        return UnitInterval.From(rounded);
    }

    /// <summary>
    /// Implements the deterministic Operation Classification Matrix from Specification Section 3.3.
    /// </summary>
    public static ExecutionMode ClassifyExecutionMode(DiffOperationKind kind)
    {
        Spec.Ensures<ExecutionMode>(
            result => kind != DiffOperationKind.SeverRelationship || result == ExecutionMode.NonDeterministic,
            "Severing an active architectural relationship is always NonDeterministic and requires human-agent prompt compilation.");
        Spec.Ensures<ExecutionMode>(
            result => (kind != DiffOperationKind.RenameComponent
                       && kind != DiffOperationKind.MoveComponentToContainer
                       && kind != DiffOperationKind.AddRelationship)
                      || result == ExecutionMode.Deterministic,
            "Renaming, moving across containers, and adding relationships execute deterministically via Roslyn/MSBuild.");
        Spec.Ensures<ExecutionMode>(
            result => (kind != DiffOperationKind.SplitComponent && kind != DiffOperationKind.InvertDependency)
                      || result == ExecutionMode.Hybrid,
            "Splitting components and inverting dependencies are Hybrid operations combining deterministic scaffolding with semantic rewiring.");

        return kind switch
        {
            DiffOperationKind.RenameComponent => ExecutionMode.Deterministic,
            DiffOperationKind.MoveComponentToContainer => ExecutionMode.Deterministic,
            DiffOperationKind.AddRelationship => ExecutionMode.Deterministic,
            DiffOperationKind.SplitComponent => ExecutionMode.Hybrid,
            DiffOperationKind.SeverRelationship => ExecutionMode.NonDeterministic,
            DiffOperationKind.InvertDependency => ExecutionMode.Hybrid,
            _ => ExecutionMode.NonDeterministic
        };
    }

    /// <summary>
    /// Safely adds two bounded non-negative counts with saturation at 10,000,000.
    /// </summary>
    [CheckedArithmetic]
    public static NonNegativeCount AddBounded(NonNegativeCount a, NonNegativeCount b)
    {
        Spec.Ensures<NonNegativeCount>(
            result => result.Value >= a.Value && result.Value >= b.Value && result.Value <= 10_000_000,
            "Bounded count addition is monotonic and never overflows.");

        if (a.Value > 10_000_000 - b.Value)
        {
            return NonNegativeCount.From(10_000_000);
        }

        return NonNegativeCount.From(a.Value + b.Value);
    }

    /// <summary>
    /// Safely increments a bounded non-negative count by 1 with saturation.
    /// </summary>
    [CheckedArithmetic]
    public static NonNegativeCount IncrementBounded(NonNegativeCount current)
    {
        Spec.Ensures<NonNegativeCount>(
            result => result.Value >= current.Value && result.Value <= 10_000_000,
            "Bounded increment never decreases the count and never overflows.");

        return current.Value >= 10_000_000
            ? NonNegativeCount.From(10_000_000)
            : NonNegativeCount.From(current.Value + 1);
    }
}
