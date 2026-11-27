using System;

namespace Boxes.Attributes;

/// <summary>
/// Explicitly maps an assembly, type, or module to a canonical C4 Component ID.
/// Takes highest precedence over namespace-prefix matching during C4 extraction and compile-time analysis.
/// </summary>
[AttributeUsage(
    AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Struct | AttributeTargets.Interface | AttributeTargets.Enum | AttributeTargets.Delegate,
    AllowMultiple = false,
    Inherited = false)]
public sealed class ComponentAttribute : Attribute
{
    public ComponentAttribute(string componentId)
    {
        ComponentId = componentId ?? throw new ArgumentNullException(nameof(componentId));
    }

    /// <summary>
    /// Canonical C4 Component ID (for example, <c>cmp-invoicing</c>).
    /// </summary>
    public string ComponentId { get; }
}
