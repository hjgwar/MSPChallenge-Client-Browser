using System.Text.Json;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Partial class file for shipping safety zones. The values come solely from the "shipping" policies of plans.
/// Sizes are fractions of <see cref="MaxShippingZoneMetres"/> and depend on the layer, the geometry type
/// and the country owning the geometry.
/// </summary>
public partial class GameSessionService
{
    public const double MaxShippingZoneMetres = 10_000;

    /// <summary>The countries a plan can set zones for: as in Unity, all of them on Admin and Region Manager plans.</summary>
    public IEnumerable<Country> GetShippingZoneCountries(Plan plan) =>
        Countries.Where(c => c.Id > 2 && (plan.Country <= 2 || c.Id == plan.Country));

    /// <summary>
    /// The zone sizes of every country for the types of <paramref name="layerIds"/> (default: the plan's
    /// layers): as set by the plans before this one, and including its own saved and unsaved values.
    /// </summary>
    public ShippingSafetyZones GetShippingSafetyZones(
        Plan plan, ShippingSafetyZoneDraft? draft, IEnumerable<string>? layerIds = null)
    {
        var (baseline, planned) = GetShippingZoneSizes(plan, draft);
        var layers = (layerIds ?? plan.Layers.Select(l => l.OriginalLayerId))
            .Select(id => LayerEntries.FirstOrDefault(e => e.LayerId == id))
            .OfType<Layer>()
            .ToList();

        Dictionary<int, Dictionary<string, Dictionary<int, double>>> Nest(
            Dictionary<(int CountryId, string LayerId, int TypeId), double> sizes) =>
            Countries.Where(c => c.Id > 2).ToDictionary(c => c.Id, c => layers.ToDictionary(
                l => l.LayerId,
                l => Enumerable.Range(0, l.TypeDefs.Count)
                    .ToDictionary(type => type, type => sizes.GetValueOrDefault((c.Id, l.LayerId, type)))));

        return new ShippingSafetyZones(Nest(baseline), Nest(planned));
    }

    /// <summary>
    /// The complete set of zones to save for a plan (Plan/SetRestrictionAreas replaces them all): its saved
    /// values for the layers it still has, with the edited ones kept only where they differ from the baseline.
    /// </summary>
    public IReadOnlyList<PlanShippingSafetyZone> BuildShippingZoneSettings(
        Plan plan, ShippingSafetyZoneDraft draft, IReadOnlyCollection<string> layerIds)
    {
        var (baseline, _) = GetShippingZoneSizes(plan, draft);
        var result = new Dictionary<(int, string, int), double>();
        if (!draft.DiscardsPlanValues)
        {
            foreach (var zone in plan.ShippingSafetyZones.Where(z => !draft.DiscardedLayers.Contains(z.LayerId)))
                result[(zone.CountryId, zone.LayerId, zone.TypeId)] = zone.RestrictionSize;
        }

        foreach (var (countryId, layers) in draft.Changes)
        foreach (var (layerId, types) in layers)
        foreach (var (typeId, size) in types)
        {
            var key = (countryId, layerId, typeId);
            // The tolerance absorbs the precision lost in the server's float column.
            if (Math.Abs(size - baseline.GetValueOrDefault(key)) > 1e-4)
                result[key] = size;
            else
                result.Remove(key);
        }

        return result
            .Where(kv => layerIds.Contains(kv.Key.Item2))
            .Select(kv => new PlanShippingSafetyZone(kv.Key.Item1, kv.Key.Item2, kv.Key.Item3, kv.Value))
            .ToList();
    }

    /// <summary>
    /// What the map needs to draw zones, as JSON. With a <paramref name="plan"/> these are the sizes that
    /// plan sees; without one, those of implemented plans (up to <paramref name="viewingMonth"/> if given).
    /// </summary>
    public string BuildShippingZoneOverlay(Plan? plan, ShippingSafetyZoneDraft? draft, int? viewingMonth = null)
    {
        Dictionary<(int CountryId, string LayerId, int TypeId), double> sizes;
        if (plan is not null)
        {
            sizes = GetShippingZoneSizes(plan, draft).Planned;
        }
        else
        {
            sizes = [];
            ApplyShippingZones(sizes, _plans.ToArray()
                .Where(p => p.State == PlanState.IMPLEMENTED && (viewingMonth is null || p.StartDate <= viewingMonth))
                .OrderBy(p => p.StartDate)
                .ThenBy(p => p.PlanId)
                .SelectMany(p => p.ShippingSafetyZones));
        }

        var layers = sizes.Where(kv => kv.Value > 0)
            .GroupBy(kv => kv.Key.LayerId)
            .ToDictionary(g => g.Key, g => g.ToDictionary(
                kv => $"{kv.Key.CountryId}:{kv.Key.TypeId}", kv => kv.Value * MaxShippingZoneMetres));

        // Geometry without an owner belongs to the EEZ it lies in; the map can't work that out itself.
        var owners = new Dictionary<string, int>();
        foreach (var layerId in layers.Keys)
        {
            var layer = LayerEntries.FirstOrDefault(e => e.LayerId == layerId);
            var geometries = GetParsedLayerGeometries(layerId)
                .Select(g => (Id: g.FeatureId, g.Country, g.Coordinates))
                .Concat(_plans.ToArray().SelectMany(p => p.Layers)
                    .Where(l => l.OriginalLayerId == layerId)
                    .SelectMany(l => l.Geometry)
                    .Select(g => (g.Id, g.Country, g.Coordinates)));
            foreach (var geometry in geometries.Where(g => g.Country <= 0))
            {
                if (!_zoneOwnerCache.TryGetValue(geometry.Id, out var owner))
                {
                    owner = GetMainEezCountry(layer, geometry.Coordinates);
                    if (owner > 0) _zoneOwnerCache[geometry.Id] = owner;
                }
                owners[geometry.Id] = owner;
            }
        }

        return JsonSerializer.Serialize(new { layers, owners });
    }

    // Working out owners is costly and the overlay is rebuilt on every server update.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _zoneOwnerCache = new();

    private (Dictionary<(int CountryId, string LayerId, int TypeId), double> Baseline,
             Dictionary<(int CountryId, string LayerId, int TypeId), double> Planned)
        GetShippingZoneSizes(Plan plan, ShippingSafetyZoneDraft? draft)
    {
        var baseline = new Dictionary<(int CountryId, string LayerId, int TypeId), double>();
        ApplyShippingZones(baseline,
            GetFinalisedPlansBefore(plan.StartDate, plan.PlanId).SelectMany(p => p.ShippingSafetyZones));

        var planned = new Dictionary<(int CountryId, string LayerId, int TypeId), double>(baseline);
        if (draft?.DiscardsPlanValues != true)
        {
            ApplyShippingZones(planned,
                plan.ShippingSafetyZones.Where(z => draft?.DiscardedLayers.Contains(z.LayerId) != true));
        }

        foreach (var (countryId, layers) in draft?.Changes ?? [])
        foreach (var (layerId, types) in layers)
        foreach (var (typeId, size) in types)
            planned[(countryId, layerId, typeId)] = size;

        return (baseline, planned);
    }

    private static void ApplyShippingZones(
        Dictionary<(int CountryId, string LayerId, int TypeId), double> sizes,
        IEnumerable<PlanShippingSafetyZone> zones)
    {
        foreach (var zone in zones)
            sizes[(zone.CountryId, zone.LayerId, zone.TypeId)] = zone.RestrictionSize;
    }
    
    private static IEnumerable<PlanShippingSafetyZone> ParsePlanShippingSafetyZones(JsonElement policy)
    {
        if (!policy.TryGetProperty("restriction_settings", out var shippingEl) || shippingEl.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var el in shippingEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;

            var layerId = ConversionUtils.GetStringProp(el, "layer_id");
            var typeId = ConversionUtils.GetIntProp(el, "entity_type_id");
            var countryId = ConversionUtils.GetIntProp(el, "team_id");
            if (string.IsNullOrEmpty(layerId) || countryId == 0 || !el.TryGetProperty("restriction_size", out var sizeEl))
                continue;
            
            double size;
            if (sizeEl.ValueKind == JsonValueKind.Number)
                size = sizeEl.GetDouble();
            else if (sizeEl.ValueKind != JsonValueKind.String ||
                     !double.TryParse(sizeEl.GetString(), System.Globalization.NumberStyles.Any,
                         System.Globalization.CultureInfo.InvariantCulture, out size))
                continue;

            yield return new PlanShippingSafetyZone(countryId, layerId, typeId, Math.Max(0, size));
        }
    }
}
