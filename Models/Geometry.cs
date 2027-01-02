namespace MSPChallenge_Client_Browser.Models;

/// <summary>
/// A geometry's types as the server writes them: a comma-separated list, with several entries only on
/// multi-type layers. Formatted in a fixed order so that equal selections compare as equal.
/// </summary>
public static class GeometryTypes
{
    public static IReadOnlyList<int> Parse(string? types) =>
        (types ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(t => int.TryParse(t, out var index) ? index : 0)
            .ToList();

    public static string Format(IEnumerable<int> types) => string.Join(",", types.Distinct().Order());
}

/// <summary>Parsed geometry from base layer data.</summary>
public sealed record ParsedGeometry(
    string                  FeatureId,
    int                     TypeIndex,
    IReadOnlyList<double[]> Coordinates);

/// <summary>One EEZ polygon with its owning country ID. Points are [lon, lat] pairs.</summary>
public sealed record EezPolygon(int CountryId, IReadOnlyList<double[]> Points);

public sealed record ParsedLayerGeometry(
        string FeatureId,
        int TypeIndex,
        IReadOnlyList<double[]> Coordinates,
        string PersistentId = "",
        int Country = 0,
        IReadOnlyList<int>? TypeIndices = null)
{
    public string Types => GeometryTypes.Format(TypeIndices is { Count: > 0 } ? TypeIndices : [TypeIndex]);
}

/// <summary>Overlay feature data from JavaScript map for plan geometry editing.</summary>
public sealed record OverlayFeatureDto(
    string FeatureId,
    string Types,
    string? WorldStateId,
    double[][]? OriginalCoords,
    double[][] Coords,
    int Country = 0,
    int? OriginalCountry = null);

/// <summary>A geometry item contributed to the map by a finalised plan, spanning one base layer.</summary>
public sealed record PlanProjectionFeature(
    string                  LayerId,
    string                  GeoType,
    string                  Id,
    int                     TypeIndex,
    IReadOnlyList<double[]> Coordinates,
    string                  PersistentId = "",
    int                     Country = 0);

/// <summary>
/// Aggregated world-state projection contributed by every finalised plan before a cutoff month:
/// base-layer feature ids to hide (superseded/deleted) and plan-added features to draw.
/// </summary>
public sealed record PlanProjection(
    IReadOnlyDictionary<string, HashSet<string>> HiddenByLayer,
    IReadOnlyList<PlanProjectionFeature>          AddedFeatures);