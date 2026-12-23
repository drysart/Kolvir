namespace Kolvir;

/// <summary>
/// Specifies the order in which a generated virtual-DOM node assigns a property, relative to the
/// node's other properties and to its children.
/// </summary>
/// <remarks>
/// <para>
/// Assignments run in ascending <see cref="Order"/>. Ties keep the property's declaration order, so
/// the attribute only has to be put on the property that needs to move. The default is
/// <see cref="Default"/> (0).
/// </para>
/// <para>
/// The control's children are reconciled between order 0 and order 1: a property with an order of 0
/// or less is assigned before the children, and a property with a positive order after them. A
/// default property therefore keeps the original behaviour of running before the children, while a
/// property that depends on the children existing - <see cref="TabControl.SelectedIndex"/>, which
/// cannot select a page that has not been added yet - asks for a positive order.
/// </para>
/// <para>
/// The attribute carries no behaviour and no state. It is metadata for consumers such as the
/// virtual-DOM source generator, which uses it to order the assignments it emits.
/// </para>
/// </remarks>
[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class PropertyAssignmentOrderAttribute : Attribute
{
    /// <summary>The order a property is assigned in when the attribute is not present.</summary>
    public const int Default = 0;

    /// <summary>Creates the attribute with the assignment order to give the property.</summary>
    /// <param name="order">The order the property is assigned in; lower values are assigned first.</param>
    public PropertyAssignmentOrderAttribute(int order) => Order = order;

    /// <summary>The order the property is assigned in; lower values are assigned first.</summary>
    public int Order { get; }
}
