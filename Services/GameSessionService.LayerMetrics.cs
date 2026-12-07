using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Partial class file for the "layer metric" KPI categories: client-computed point count / line
/// length (km) / polygon area (km²) widgets, one trio per dashboard tab (Ecology/Shipping/Energy/
/// Other), each series tracking one layer's total currently-existing geometry over time — its
/// baseline (pre-existing, loaded at session start) geometry plus whatever implemented plans have
/// since added, modified or removed.
/// <para>
/// Unlike the catalog-driven categories (GameSessionService.Kpi.cs) or Energy/CEL's simulation
/// stream (GameSessionService.Energy.cs), there is no server-pushed per-month value here: every
/// number is derived purely from the layer's own baseline geometry plus already-implemented plans'
/// geometry, the same data the map itself projects (see GetImplementedPlansProjection/
/// BuildPlanProjection/GetParsedLayerGeometries in GameSessionService.cs).
/// </para>
/// <para>
/// The dashboard's country selector works here too, but with a different meaning than "all
/// countries combined" vs "baseline": viewing "all countries" shows the full total (baseline plus
/// every country's own contribution, exactly as before this was added); viewing one specific
/// country shows only *that* country's own plan-contributed amount, excluding baseline and every
/// other country's geometry — baseline has no owning country, so it simply never appears in any
/// single country's own total (see <see cref="ComputeLayerMetricSeries"/>).
/// </para>
/// <para>
/// See <see cref="ClassifyLayerTab"/> for the layer→tab assignment rules (confirmed with the
/// player) and <see cref="RecomputeLayerMetricsIfNeeded"/> for how the per-month totals are derived.
/// </para>
/// </summary>
public sealed partial class GameSessionService
{
    private const string EnergyTab   = "energy";
    private const string ShippingTab = "shipping";
    private const string EcologyTab  = "ecology";
    private const string OtherTab    = "other";

    private const string PointGeoType   = "point";
    private const string LineGeoType    = "line";
    private const string PolygonGeoType = "polygon";

    // Sentinel OwningSimulationType for these synthetic, client-computed categories — never a real
    // simulation_type reported by the server (same idea as the Plan Timeline's "PLANS" sentinel).
    private const string LayerMetricsSimulationType = "LAYER_METRICS";

    private bool _layerMetricCategoriesBuilt;
    private int  _layerMetricsRenderedImplementedPlanCount = -1;
    private int  _layerMetricsRenderedMonth = int.MinValue;

    /// <summary>CategoryName -> geotype ("point"/"line"/"polygon"), so recompute knows which metric to apply.</summary>
    private readonly Dictionary<string, string> _layerMetricGeoTypeByCategoryName =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Classifies a layer into the dashboard tab its implemented-plan-geometry metrics belong on:
    /// a green-energy layer (e.g. a cable filed under a different subcategory) always goes to
    /// Energy; otherwise subcategory "energy"/"shipping" map directly to those tabs; category
    /// "ecology" maps to Ecology; everything else falls through to Other. Raster layers have no
    /// point/line/polygon metric and return null.
    /// </summary>
    private static string? ClassifyLayerTab(Layer layer)
    {
        if (string.Equals(layer.GeoType, "raster", StringComparison.OrdinalIgnoreCase)) return null;
        if (layer.IsGreenEnergy) return EnergyTab;
        if (string.Equals(layer.Subcategory, EnergyTab, StringComparison.OrdinalIgnoreCase)) return EnergyTab;
        if (string.Equals(layer.Subcategory, ShippingTab, StringComparison.OrdinalIgnoreCase)) return ShippingTab;
        if (string.Equals(layer.Category, EcologyTab, StringComparison.OrdinalIgnoreCase)) return EcologyTab;
        return OtherTab;
    }

    /// <summary>
    /// Builds the (up to) 12 synthetic "layer metric" categories — one per (tab, geotype) combination
    /// that has at least one qualifying layer in this session — and appends them to the relevant
    /// tab's existing KPI category list. A combination with no qualifying layers is intentionally
    /// skipped rather than registering an empty widget. Only layers the player could actually add to
    /// a plan (<see cref="Layer.Editable"/>, from "layer_editable") qualify — a layer players never
    /// edit has no "amount built through plans" story worth showing. Idempotent; call once layers
    /// and the base KPI catalog are both loaded (see GameSessionService.Loader.cs).
    /// </summary>
    private void EnsureLayerMetricCategories()
    {
        if (_layerMetricCategoriesBuilt) return;
        if (LayerEntries.Count == 0) return; // layers not loaded yet — try again once they are
        _layerMetricCategoriesBuilt = true;

        var groups = LayerEntries
            .Select(l => (Layer: l, Tab: ClassifyLayerTab(l), GeoType: l.GeoType.Trim().ToLowerInvariant()))
            .Where(x => x.Layer.Editable && x.Tab is not null && x.GeoType is PointGeoType or LineGeoType or PolygonGeoType)
            .GroupBy(x => (x.Tab!, x.GeoType));

        foreach (var group in groups)
        {
            var (tab, geoType) = group.Key;
            var layers = group.Select(x => x.Layer).ToList();
            if (layers.Count == 0) continue;

            var category = BuildLayerMetricCategory(tab, geoType, layers);
            _layerMetricGeoTypeByCategoryName[category.Definition.CategoryName] = geoType;

            switch (tab)
            {
                case EnergyTab:
                    // Guarantees the real Output/Production/Wasted categories exist first,
                    // regardless of whether this or RebuildEnergyGridRegistry runs first.
                    EnsureEnergyCategories();
                    EnergyKpiCategories = EnergyKpiCategories.Append(category).ToList();
                    break;
                case ShippingTab:
                    ShippingKpiCategories = ShippingKpiCategories.Append(category).ToList();
                    break;
                case EcologyTab:
                    EcologyKpiCategories = EcologyKpiCategories.Append(category).ToList();
                    break;
                default:
                    OtherKpiCategories = OtherKpiCategories.Append(category).ToList();
                    break;
            }
        }
    }

    private static KpiCategoryState BuildLayerMetricCategory(string tab, string geoType, List<Layer> layers)
    {
        var (unit, suffix) = geoType switch
        {
            PointGeoType => ("points", "Points"),
            LineGeoType  => ("km", "Lines (km)"),
            _            => ("km2", "Area (km²)"), // "km2" so the chart's own km2->km² prettifier applies
        };
        var tabDisplayName = tab switch
        {
            EnergyTab   => "Energy",
            ShippingTab => "Shipping",
            EcologyTab  => "Ecology",
            _           => "Other",
        };

        // One bar per layer, coloured with that layer's own map/legend colour (MapLegend.razor uses
        // the same TypeDefs[0].Color for its swatch) so the widget visually ties back to the map.
        var valueDefinitions = layers
            .OrderBy(l => l.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(l => new KpiValueDefinition(
                ValueName: l.LayerId,
                ValueDisplayName: l.DisplayName,
                ValueColor: l.TypeDefs.FirstOrDefault()?.Color ?? "#3388ff",
                Unit: unit))
            .ToList();

        return new KpiCategoryState(
            new KpiCategoryDefinition(
                CategoryName: $"layer_metrics_{tab}_{geoType}",
                CategoryDisplayName: $"{tabDisplayName} \u2013 {suffix}",
                CategoryValueType: "Sum",
                Unit: unit,
                ValueDefinitions: valueDefinitions),
            LayerMetricsSimulationType);
    }

    /// <summary>
    /// Recomputes every layer-metric value series across its full month range whenever the set of
    /// implemented plans or the current month has changed since the last call (cheap no-op
    /// otherwise). Call on every Game/Latest tick (see ApplyGameLatest in GameSessionService.cs).
    /// There's no incremental per-tick server stream to drive this (unlike Energy/CEL), so each
    /// trigger recomputes from scratch — still cheap: it walks the (already small) implemented-plan
    /// list once per layer and reuses the exact same hide/add bookkeeping the map projection uses.
    /// Sets both the all-countries aggregate (country -1 — baseline plus every country's own
    /// contribution) and, per real country, that country's own contribution alone (excluding
    /// baseline and every other country's geometry) — see <see cref="ComputeLayerMetricSeries"/>.
    /// </summary>
    private void RecomputeLayerMetricsIfNeeded()
    {
        EnsureLayerMetricCategories();
        if (_layerMetricGeoTypeByCategoryName.Count == 0) return;

        var implementedPlanCount = _plans.Count(p => p.State == PlanState.IMPLEMENTED);
        if (_layerMetricsRenderedImplementedPlanCount == implementedPlanCount &&
            _layerMetricsRenderedMonth == GameCurrentMonth)
            return;
        _layerMetricsRenderedImplementedPlanCount = implementedPlanCount;
        _layerMetricsRenderedMonth = GameCurrentMonth;

        var allCategories = EnergyKpiCategories
            .Concat(ShippingKpiCategories)
            .Concat(EcologyKpiCategories)
            .Concat(OtherKpiCategories)
            .Where(c => c.OwningSimulationType == LayerMetricsSimulationType);

        var implementedPlans = ImplementedPlans.ToList(); // already ordered by StartDate, then PlanId
        var maxMonth = Math.Max(0, GameCurrentMonth);

        foreach (var category in allCategories)
        {
            if (!_layerMetricGeoTypeByCategoryName.TryGetValue(category.Definition.CategoryName, out var geoType))
                continue;

            foreach (var value in category.Values)
            {
                var layerId = value.Definition.ValueName; // set to the layer's LayerId when built
                var (aggregate, perCountry) = ComputeLayerMetricSeries(layerId, geoType, implementedPlans, maxMonth);

                foreach (var (month, total) in aggregate)
                    value.SetValue(month, -1, total);

                foreach (var (countryId, series) in perCountry)
                foreach (var (month, total) in series)
                    value.SetValue(month, countryId, total);
            }
        }
    }

    /// <summary>
    /// Walks every implemented plan touching <paramref name="layerId"/> in StartDate order,
    /// maintaining the running set of currently-active geometry for that layer — seeded with the
    /// layer's own baseline geometry (as loaded at session start, see
    /// <see cref="GetParsedLayerGeometries"/>), then additions, deletions via DeletedPersistentIds,
    /// and modifications via a differing PersistentId (identical bookkeeping to BuildPlanProjection
    /// — a plan can modify/delete a baseline feature the exact same way it modifies/deletes a
    /// previously plan-added one, since they share the same persistent-id space).
    /// <para>
    /// Each currently-active feature is also tagged with its owning country — the geometry's own
    /// country, or its plan's country when the geometry carries none (the exact same resolution
    /// rule <see cref="RebuildEnergyGeometryCountries"/> uses) — re-tagged to the modifying plan's
    /// country whenever a later plan modifies it, since that plan now defines the feature's current
    /// form. Baseline features have no owning country (nothing "contributed" them): there's no
    /// reasonable way to attribute pre-existing, session-seeded geometry to a single country, so it
    /// deliberately isn't — it counts only toward the all-countries aggregate, never toward any
    /// individual country's own total.
    /// </para>
    /// Snapshots the aggregated metric, and each touched country's own metric, once per distinct
    /// StartDate, then forward-fills every month up to <paramref name="maxMonth"/> so the chart
    /// (which reads a value for every month in range) never shows a gap. Every real country in
    /// <see cref="Countries"/> gets an explicit (possibly all-zero) series even if it never
    /// contributed anything, so viewing that country correctly shows 0 rather than falling back to
    /// the all-countries aggregate (see <see cref="KpiValueState.GetValue"/>'s fallback behaviour).
    /// Admin-seeded starting plans (StartDate == -1) are intentionally included in the aggregate
    /// (unlike the plan markers) — see the ImplementedPlans doc comment in GameSessionService.cs —
    /// and simply fall into their own (never-selectable) country bucket for the per-country split,
    /// since the dashboard's country selector never offers Admin/Region Manager as a choice anyway.
    /// </summary>
    private (List<(int Month, double Total)> Aggregate, Dictionary<int, List<(int Month, double Total)>> PerCountry)
        ComputeLayerMetricSeries(string layerId, string geoType, List<Plan> implementedPlansByStartDate, int maxMonth)
    {
        var baseline = GetParsedLayerGeometries(layerId);
        // featureId -> (geometry, owning country; 0 = baseline/unattributed).
        var activeFeatures = new Dictionary<string, (ParsedLayerGeometry Feature, int OwnerCountry)>(StringComparer.OrdinalIgnoreCase);
        foreach (var feature in baseline)
            activeFeatures[feature.FeatureId] = (feature, 0);

        var aggregateChangePoints = new List<(int Month, double Value)>();
        var countryChangePoints = new Dictionary<int, List<(int Month, double Value)>>();

        foreach (var group in implementedPlansByStartDate.GroupBy(p => p.StartDate))
        {
            var touchedThisMonth = false;
            var touchedCountries = new HashSet<int>();

            foreach (var plan in group)
            {
                var planLayer = plan.Layers.FirstOrDefault(l =>
                    string.Equals(l.OriginalLayerId, layerId, StringComparison.OrdinalIgnoreCase));
                if (planLayer is null) continue;

                foreach (var deletedId in planLayer.DeletedPersistentIds)
                {
                    if (!activeFeatures.TryGetValue(deletedId, out var removed)) continue;
                    activeFeatures.Remove(deletedId);
                    touchedThisMonth = true;
                    if (removed.OwnerCountry > 0) touchedCountries.Add(removed.OwnerCountry);
                }

                foreach (var geo in planLayer.Geometry)
                {
                    var isModification = !string.IsNullOrEmpty(geo.PersistentId) && geo.PersistentId != geo.Id;
                    if (isModification && activeFeatures.TryGetValue(geo.PersistentId, out var previous))
                    {
                        activeFeatures.Remove(geo.PersistentId);
                        if (previous.OwnerCountry > 0) touchedCountries.Add(previous.OwnerCountry);
                    }
                    if (geo.Coordinates.Count == 0) continue;

                    var ownerCountry = geo.Country > 0 ? geo.Country : plan.Country;
                    activeFeatures[geo.Id] = (new ParsedLayerGeometry(geo.Id, geo.TypeIndex, geo.Coordinates), ownerCountry);
                    touchedThisMonth = true;
                    if (ownerCountry > 0) touchedCountries.Add(ownerCountry);
                }
            }

            if (!touchedThisMonth) continue;

            aggregateChangePoints.Add((group.Key, ComputeMetric(geoType, activeFeatures.Values.Select(f => f.Feature))));

            foreach (var countryId in touchedCountries)
            {
                var countryFeatures = activeFeatures.Values
                    .Where(f => f.OwnerCountry == countryId)
                    .Select(f => f.Feature);
                if (!countryChangePoints.TryGetValue(countryId, out var list))
                    countryChangePoints[countryId] = list = [];
                list.Add((group.Key, ComputeMetric(geoType, countryFeatures)));
            }
        }

        // Before any plan runs, the aggregate is whatever the baseline itself already contributes —
        // not zero — so months before the first change point (or every month, if no plan ever
        // touches this layer) still reflect the pre-existing geometry. A country's own total always
        // starts at 0 — it owns nothing until its first plan touches this layer.
        var aggregate = ForwardFill(aggregateChangePoints, ComputeMetric(geoType, baseline), maxMonth);

        var perCountry = new Dictionary<int, List<(int Month, double Total)>>();
        foreach (var countryId in countryChangePoints.Keys)
            perCountry[countryId] = ForwardFill(countryChangePoints[countryId], 0d, maxMonth);
        // Every real country gets an explicit all-zero series even if it never touched this layer,
        // so selecting it shows 0 rather than silently falling back to the all-countries aggregate.
        foreach (var country in Countries)
            perCountry.TryAdd(country.Id, ForwardFill([], 0d, maxMonth));

        return (aggregate, perCountry);
    }

    private static List<(int Month, double Total)> ForwardFill(
        List<(int Month, double Value)> changePoints, double initial, int maxMonth)
    {
        var result = new List<(int Month, double Total)>(maxMonth + 1);
        var current = initial;
        var changeIndex = 0;
        for (var month = 0; month <= maxMonth; month++)
        {
            while (changeIndex < changePoints.Count && changePoints[changeIndex].Month <= month)
            {
                current = changePoints[changeIndex].Value;
                changeIndex++;
            }
            result.Add((month, current));
        }
        return result;
    }

    private static double ComputeMetric(string geoType, IEnumerable<ParsedLayerGeometry> features) =>
        geoType switch
        {
            PointGeoType   => features.Count(),
            LineGeoType    => features.Sum(f => GeometryUtils.CalculatePolylineLength(f.Coordinates)) / 1_000.0,
            PolygonGeoType => features.Sum(f => GeometryUtils.CalculatePolygonArea(f.Coordinates)) / 1_000_000.0,
            _              => 0,
        };

    private void ResetLayerMetricsState()
    {
        _layerMetricCategoriesBuilt = false;
        _layerMetricsRenderedImplementedPlanCount = -1;
        _layerMetricsRenderedMonth = int.MinValue;
        _layerMetricGeoTypeByCategoryName.Clear();
    }
}
