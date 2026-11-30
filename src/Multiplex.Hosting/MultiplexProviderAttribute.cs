namespace Multiplex.Hosting;

/// <summary>
/// Names a provider in its assembly: <c>[assembly: MultiplexProvider(typeof(MyProvider))]</c>. Multiplex creates the
/// type with its parameterless constructor; it must implement <see cref="IMultiplexProvider"/>. An assembly may name
/// more than one.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
public sealed class MultiplexProviderAttribute(Type providerType) : Attribute
{
    public Type ProviderType { get; } = providerType;
}
