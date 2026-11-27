namespace Aggregator;

/// <summary>
/// Marker type so tests can host this app with WebApplicationFactory. (Since .NET 10 the generated
/// Program class is public in every web project, so the tests can't use "Program" unambiguously
/// while they also reference Mock Provider B.)
/// </summary>
public sealed class AggregatorMarker;
