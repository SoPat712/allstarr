namespace allstarr.Filters;

/// <summary>
/// Opens a dashboard address to listeners who aren't administrators. The action answers only with what is theirs.
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class ListenerAccessAttribute : Attribute;
