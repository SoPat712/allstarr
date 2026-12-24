namespace allstarr.Filters;

/// <summary>
/// Opens a dashboard address, or every address of a controller, to listeners who aren't administrators. The action answers
/// only with what belongs to the signed-in person, or refuses the rest itself. Without it an address is an
/// administrator's.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ListenerAccessAttribute : Attribute;
