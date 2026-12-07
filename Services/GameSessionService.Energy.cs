using System.Text.Json;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Partial class file containing Energy/CEL domain parsing: per-plan grid definitions (from the
/// "energy" policy's grids[]), the merged registry of currently-implemented grids, the CEL
/// simulation output time series (per grid, per country), the per-geometry source output
/// ("policy_updates" with policy_type "energy" — output[]), and the derived "Energy Output",
/// "Energy Production" and "Energy Wasted" KPI categories fed into the generic KPI Dashboard.
/// <para>
/// Energy intentionally has its own pipeline, separate from the generic catalog-driven one in
/// GameSessionService.Kpi.cs (which explicitly skips "CEL"): unlike Ecology/Shipping/Other, there
/// is no static catalog of named KPI values for Energy in Game/PolicySimSettings — a "grid" is a
/// player-created entity (declared by plans), so the set of things we can chart only grows as
/// plans get implemented. <see cref="KpiCategoryState.GetOrAddValue"/> exists specifically to let
/// this dynamic catalog still use the same generic widget/chart code as the static ones.
/// </para>
/// <para>
/// Like the Unity client, source output (output[]) is applied before the CEL rows of the same
/// message are processed, and every month in that message uses that latest snapshot — output[]
/// itself carries no month. Production is the sum of each source's maxcapacity, Wasted the sum of
/// (maxcapacity - capacity), both credited to the country of the source geometry.
/// </para>
/// <para>
/// Reserved for later: per-geometry network topology ("policy_updates" connections[]), to support
/// showing live capacity on the map. Not yet parsed or stored.
/// </para>
/// </summary>
public sealed partial class GameSessionService
{
    private const string EnergyOutputCategoryName     = "energy_output";
    private const string EnergyProductionCategoryName = "energy_production";
    private const string EnergyWastedCategoryName     = "energy_wasted";

    public IReadOnlyList<KpiCategoryState> EnergyKpiCategories { get; private set; } = [];

    /// <summary>Currently-implemented grids, keyed by persistent grid id (later plans win for the same id).</summary>
    private readonly Dictionary<int, EnergyGridDefinition> _energyGridRegistry = new();

    /// <summary>Raw simulated output per grid (keyed by persistent grid id), as reported by the CEL stream.</summary>
    private readonly Dictionary<int, MonthlyCountrySeries> _energyGridOutput = new();

    /// <summary>Latest reported output per energy geometry (keyed by geometry id), from policy_updates output[].</summary>
    private readonly Dictionary<string, EnergyGeometryOutput> _energyGeometryOutput = new();

    /// <summary>Increments whenever <see cref="_energyGeometryOutput"/> changes, so consumers (the map labels) only refresh when needed.</summary>
    public int EnergyOutputVersion { get; private set; }

    /// <summary>A point-in-time copy of the per-geometry source output, safe to enumerate off the WebSocket thread.</summary>
    public KeyValuePair<string, EnergyGeometryOutput>[] GetEnergyOutputSnapshot() => _energyGeometryOutput.ToArray();

    /// <summary>Owning country per geometry id, taken from plan layer geometry (falling back to the plan's country).</summary>
    private readonly Dictionary<string, int> _energyGeometryCountry = new();

    /// <summary>(month, persistent grid id) pairs the CEL stream has reported; only these grids count towards that month's production.</summary>
    private readonly HashSet<(int Month, int GridId)> _energyGridMonthsReported = new();

    /// <summary>
    /// Parses one plan policy entry's "grids" array (only meaningful when its policy_type is
    /// "energy"). Called from the plan-parsing loop in GameSessionService.cs alongside the existing
    /// PolicyNames/PolicyTypes parsing.
    /// </summary>
    private static List<EnergyGridDefinition> ParseEnergyGrids(JsonElement policyEl)
    {
        var grids = new List<EnergyGridDefinition>();
        if (!policyEl.TryGetProperty("grids", out var gridsEl) || gridsEl.ValueKind != JsonValueKind.Array)
            return grids;

        foreach (var g in gridsEl.EnumerateArray())
        {
            var id = ConversionUtils.GetIntProp(g, "id");
            var persistentId = ConversionUtils.GetNullableIntProp(g, "persistent") ?? id;

            var countries = new List<EnergyGridCountryShare>();
            if (g.TryGetProperty("energy", out var energyEl) && energyEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in energyEl.EnumerateArray())
                {
                    var countryId = ConversionUtils.GetIntProp(e, "country_id");
                    if (countryId <= 0) continue;
                    countries.Add(new EnergyGridCountryShare(countryId, ConversionUtils.GetDoubleProp(e, "expected")));
                }
            }

            grids.Add(new EnergyGridDefinition(
                Id: id,
                PersistentId: persistentId,
                Name: ConversionUtils.GetStringProp(g, "name") ?? $"Grid {id}",
                Active: (ConversionUtils.GetStringProp(g, "active") ?? "1") != "0",
                DistributionOnly: (ConversionUtils.GetStringProp(g, "distribution_only") ?? "0") == "1",
                Countries: countries,
                SourceGeometryIds: ParseEnergyGeometryIds(g, "sources"),
                SocketGeometryIds: ParseEnergyGeometryIds(g, "sockets")));
        }
        return grids;
    }

    private static List<string> ParseEnergyGeometryIds(JsonElement gridEl, string propertyName)
    {
        var ids = new List<string>();
        if (!gridEl.TryGetProperty(propertyName, out var arrEl) || arrEl.ValueKind != JsonValueKind.Array)
            return ids;

        foreach (var item in arrEl.EnumerateArray())
        {
            var geometryId = ConversionUtils.GetStringProp(item, "geometry_id");
            if (!string.IsNullOrEmpty(geometryId)) ids.Add(geometryId);
        }
        return ids;
    }

    /// <summary>
    /// Rebuilds <see cref="_energyGridRegistry"/> from every currently-implemented plan's grids
    /// (later plans win for the same persistent grid id — same precedence rule used for geometry),
    /// and ensures a placeholder value series exists for every country now holding a grid. Call
    /// whenever plan data changes (see ClearGeometryCaches).
    /// </summary>
    private void RebuildEnergyGridRegistry()
    {
        RebuildEnergyGeometryCountries();

        _energyGridRegistry.Clear();
        foreach (var plan in _plans
                     .Where(p => p.State == PlanState.IMPLEMENTED)
                     .OrderBy(p => p.StartDate).ThenBy(p => p.PlanId))
        {
            foreach (var grid in plan.EnergyGrids)
            {
                if (!grid.Active)
                {
                    _energyGridRegistry.Remove(grid.PersistentId);
                    continue;
                }
                _energyGridRegistry[grid.PersistentId] = grid;
            }
        }

        if (_energyGridRegistry.Count == 0) return;

        EnsureEnergyCategories();
        // Production/Wasted are credited to source countries, which can differ from the countries
        // a grid delivers to, so every CEL category gets the union as its set of series. Filtered to
        // OwningSimulationType == CEL rather than "every category in EnergyKpiCategories": that list
        // also holds the client-computed layer-metric categories (point/line/polygon counts — see
        // GameSessionService.LayerMetrics.cs), whose series are one-per-layer, not one-per-country,
        // and must not get a bogus "country" series injected here.
        var countryIds = _energyGridRegistry.Values
            .SelectMany(g => g.Countries.Select(c => c.CountryId)
                .Concat(g.SourceGeometryIds.Where(_energyGeometryCountry.ContainsKey).Select(id => _energyGeometryCountry[id])))
            .Distinct();
        var celCategories = EnergyKpiCategories.Where(c => c.OwningSimulationType == CelSimulationType).ToList();
        foreach (var countryId in countryIds)
            foreach (var category in celCategories)
                category.GetOrAddValue(BuildEnergyCountryValueDefinition(countryId));
    }

    /// <summary>
    /// Maps every geometry id in the plan layers to its owning country: the geometry's own country,
    /// or the owning plan's country when the geometry carries none. Grid sources are referenced by
    /// geometry id (not persistent id).
    /// </summary>
    private void RebuildEnergyGeometryCountries()
    {
        _energyGeometryCountry.Clear();
        foreach (var plan in _plans)
        foreach (var layer in plan.Layers)
        foreach (var geometry in layer.Geometry)
        {
            if (string.IsNullOrEmpty(geometry.Id)) continue;
            var country = geometry.Country > 0 ? geometry.Country : plan.Country;
            if (country > 0) _energyGeometryCountry[geometry.Id] = country;
        }
    }

    /// <summary>
    /// Merges "policy_updates" output[] entries (policy_type "energy") into the per-geometry output
    /// store: capacity is what the geometry currently delivers, maxcapacity what it could produce.
    /// Must run before <see cref="ApplyEnergySimulationUpdates"/> within the same message. Updates
    /// may carry only changed geometries, so existing entries are kept.
    /// </summary>
    private void ApplyEnergyOutputUpdates(JsonElement payload)
    {
        if (!payload.TryGetProperty("policy_updates", out var updatesEl) || updatesEl.ValueKind != JsonValueKind.Array)
            return;

        foreach (var policy in updatesEl.EnumerateArray())
        {
            if (policy.ValueKind != JsonValueKind.Object) continue;
            if (!string.Equals(ConversionUtils.GetStringProp(policy, "policy_type"), "energy", StringComparison.OrdinalIgnoreCase)) continue;
            if (!policy.TryGetProperty("output", out var outputEl) || outputEl.ValueKind != JsonValueKind.Array) continue;

            foreach (var entry in outputEl.EnumerateArray())
            {
                var geometryId = ConversionUtils.GetStringProp(entry, "id");
                if (string.IsNullOrEmpty(geometryId)) continue;

                if ((ConversionUtils.GetStringProp(entry, "active") ?? "1") == "0")
                {
                    if (_energyGeometryOutput.Remove(geometryId)) EnergyOutputVersion++;
                    continue;
                }

                var output = new EnergyGeometryOutput(
                    ConversionUtils.GetDoubleProp(entry, "capacity"),
                    ConversionUtils.GetDoubleProp(entry, "maxcapacity"));
                if (_energyGeometryOutput.TryGetValue(geometryId, out var existing) && existing == output) continue;

                _energyGeometryOutput[geometryId] = output;
                EnergyOutputVersion++;
            }
        }
    }

    /// <summary>
    /// Parses "simulation_updates" rows where simulation_type is "CEL" into the raw per-grid output
    /// store, then recomputes the per-country "Energy Output" totals for every (month, country) pair
    /// touched by this batch — summing across every grid currently in <see cref="_energyGridRegistry"/>
    /// that lists that country, since a shared/interconnector grid reports one row per country and a
    /// country can own multiple grids. Production and Wasted are then recomputed for every touched
    /// month. Independent of "plan" being present, like ApplyKpiSimulationUpdates.
    /// </summary>
    private void ApplyEnergySimulationUpdates(JsonElement payload)
    {
        if (!payload.TryGetProperty("simulation_updates", out var simUpdatesEl) ||
            simUpdatesEl.ValueKind != JsonValueKind.Array)
            return;

        var touched = new HashSet<(int Month, int Country)>();

        foreach (var simUpdate in simUpdatesEl.EnumerateArray())
        {
            var simType = ConversionUtils.GetStringProp(simUpdate, "simulation_type");
            if (!string.Equals(simType, CelSimulationType, StringComparison.OrdinalIgnoreCase)) continue;
            if (!simUpdate.TryGetProperty("kpi", out var kpiArrEl) || kpiArrEl.ValueKind != JsonValueKind.Array) continue;

            foreach (var row in kpiArrEl.EnumerateArray())
            {
                var gridId = ConversionUtils.GetIntProp(row, "grid");
                if (gridId <= 0) continue;
                var countryId = ConversionUtils.GetIntProp(row, "country");
                if (countryId <= 0) continue;
                var month = ConversionUtils.GetIntProp(row, "month");
                var actual = ConversionUtils.GetDoubleProp(row, "actual");

                if (!_energyGridOutput.TryGetValue(gridId, out var series))
                    _energyGridOutput[gridId] = series = new MonthlyCountrySeries();
                series.SetValue(month, countryId, actual);

                touched.Add((month, countryId));
                _energyGridMonthsReported.Add((month, gridId));
            }
        }

        if (touched.Count == 0) return;

        EnsureEnergyCategories();
        var category = GetEnergyCategory(EnergyOutputCategoryName);
        foreach (var (month, countryId) in touched)
        {
            var total = _energyGridRegistry.Values
                .Where(g => g.Countries.Any(c => c.CountryId == countryId))
                .Sum(g => _energyGridOutput.TryGetValue(g.PersistentId, out var s) ? s.GetValue(month, countryId) ?? 0 : 0);

            // Stored under the global (-1) key rather than countryId: this category's series are
            // already one-per-country (unlike catalog categories, whose series are one-per-metric,
            // filtered down to whichever country the dashboard tab is currently viewing), so every
            // series must resolve the same way regardless of the tab's (here: absent) country filter.
            category.GetOrAddValue(BuildEnergyCountryValueDefinition(countryId)).SetValue(month, -1, total);
        }

        ApplyEnergyProductionAndWaste(touched.Select(t => t.Month).Distinct());
    }

    /// <summary>
    /// Recomputes the "Energy Production" (sum of source maxcapacity) and "Energy Wasted" (sum of
    /// maxcapacity - capacity) totals per source country for each given month, from the latest
    /// source output snapshot. Only grids the CEL stream reported for that month are counted.
    /// Sources without a known output entry or country are skipped. Every existing series gets a
    /// value (0 when it has no sources) so charts have no gaps.
    /// </summary>
    private void ApplyEnergyProductionAndWaste(IEnumerable<int> months)
    {
        var productionCategory = GetEnergyCategory(EnergyProductionCategoryName);
        var wastedCategory = GetEnergyCategory(EnergyWastedCategoryName);

        foreach (var month in months)
        {
            var production = new Dictionary<int, double>();
            var wasted = new Dictionary<int, double>();

            foreach (var grid in _energyGridRegistry.Values)
            {
                if (!_energyGridMonthsReported.Contains((month, grid.PersistentId))) continue;

                foreach (var geometryId in grid.SourceGeometryIds)
                {
                    if (!_energyGeometryOutput.TryGetValue(geometryId, out var output)) continue;
                    if (!_energyGeometryCountry.TryGetValue(geometryId, out var countryId)) continue;

                    production[countryId] = production.GetValueOrDefault(countryId) + output.MaxCapacity;
                    wasted[countryId] = wasted.GetValueOrDefault(countryId) + Math.Max(0, output.MaxCapacity - output.Capacity);
                }
            }

            foreach (var countryId in production.Keys)
            {
                productionCategory.GetOrAddValue(BuildEnergyCountryValueDefinition(countryId));
                wastedCategory.GetOrAddValue(BuildEnergyCountryValueDefinition(countryId));
            }

            // Global (-1) key for the same reason as Energy Output.
            foreach (var value in productionCategory.Values)
                value.SetValue(month, -1, production.GetValueOrDefault(value.Definition.ValueDependentCountry));
            foreach (var value in wastedCategory.Values)
                value.SetValue(month, -1, wasted.GetValueOrDefault(value.Definition.ValueDependentCountry));
        }
    }

    /// <summary>
    /// Creates the three Energy categories together, so the dashboard's Energy tab (which only
    /// auto-populates its widgets once) sees all of them at the same time.
    /// </summary>
    private void EnsureEnergyCategories()
    {
        if (EnergyKpiCategories.Count > 0) return;

        EnergyKpiCategories =
        [
            CreateEnergyCategory(EnergyOutputCategoryName, "Energy Output", "#f0ad4e"),
            CreateEnergyCategory(EnergyProductionCategoryName, "Energy Production", "#5cb85c"),
            CreateEnergyCategory(EnergyWastedCategoryName, "Energy Wasted", "#d9534f"),
        ];
    }

    private static KpiCategoryState CreateEnergyCategory(string categoryName, string displayName, string color) =>
        new(new KpiCategoryDefinition(
                CategoryName: categoryName,
                CategoryDisplayName: displayName,
                CategoryColor: color,
                CategoryValueType: "Sum",
                Unit: "W",
                UseSiUnitScaling: true),
            CelSimulationType);

    private KpiCategoryState GetEnergyCategory(string categoryName) =>
        EnergyKpiCategories.First(c => c.Definition.CategoryName == categoryName);

    private void ResetEnergyState()
    {
        _energyGridRegistry.Clear();
        _energyGridOutput.Clear();
        _energyGeometryOutput.Clear();
        EnergyOutputVersion++;
        _energyGeometryCountry.Clear();
        _energyGridMonthsReported.Clear();
        EnergyKpiCategories = [];
    }

    private KpiValueDefinition BuildEnergyCountryValueDefinition(int countryId)
    {
        var country = Countries.FirstOrDefault(c => c.Id == countryId);
        return new KpiValueDefinition(
            ValueName: countryId.ToString(),
            ValueDisplayName: country?.Name ?? $"Country {countryId}",
            ValueColor: country?.Color ?? "#3388ff",
            Unit: "W",
            ValueDependentCountry: countryId);
    }
}
