using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents;

public partial class MapViewPort : IDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = default!;

    public IJSObjectReference? MapJSModule;

    // Version of the energy output last sent to the map labels (see GameSessionService.EnergyOutputVersion).
    private int _sentEnergyOutputVersion = -1;

    // Layers whose full geometry has already been parsed and added to OpenLayers this
    // session; re-showing them only needs a visibility toggle, not a full rebuild.
    private readonly HashSet<string> _materializedLayerIds = new(StringComparer.OrdinalIgnoreCase);

    private readonly TaskCompletionSource _readyTcs = new();
    /// <summary>Resolves once <see cref="MapJSModule"/> has been imported and is ready to use.</summary>
    public Task WhenReady => _readyTcs.Task;

    protected override void OnInitialized() => GameSessionService.Changed += OnGameStateChanged;

    public void Dispose() => GameSessionService.Changed -= OnGameStateChanged;protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender)
            return;
        MapJSModule = await JS.InvokeAsync<IJSObjectReference>("import", "/js/map.js");
        _readyTcs.SetResult();
        await SendEnergyOutputLabelsAsync();
    }

    private void OnGameStateChanged()
    {
        if (MapJSModule is null) return;
        // Server updates raise this on a background thread; build the zones on the component's own.
        _ = InvokeAsync(() => SendShippingZonesAsync(BuildShippingZonePayload()));

        if (_sentEnergyOutputVersion == GameSessionService.EnergyOutputVersion) return;
        // Snapshot on the calling thread (the one that applied the update) so the dictionary
        // can't change underneath us, then hop to the component's context to talk to JS.
        var (version, payload) = BuildEnergyOutputPayload();
        _ = InvokeAsync(() => SendEnergyOutputLabelsAsync(version, payload));
    }

    private (int Version, string Payload) BuildEnergyOutputPayload()
    {
        var version = GameSessionService.EnergyOutputVersion;
        var payload = JsonSerializer.Serialize(GameSessionService.GetEnergyOutputSnapshot()
            .Select(kvp => new { id = kvp.Key, capacity = kvp.Value.Capacity, maxCapacity = kvp.Value.MaxCapacity }));
        return (version, payload);
    }

    private async Task SendEnergyOutputLabelsAsync()
    {
        var (version, payload) = BuildEnergyOutputPayload();
        await SendEnergyOutputLabelsAsync(version, payload);
    }

    /// <summary>
    /// Pushes the latest per-geometry energy output to the map, which draws "capacity / maxcapacity"
    /// labels on matching features when zoomed in. Skips versions that were already sent.
    /// </summary>
    private async Task SendEnergyOutputLabelsAsync(int version, string payload)
    {
        if (MapJSModule is null || version <= _sentEnergyOutputVersion) return;

        try
        {
            await MapJSModule.InvokeVoidAsync("setEnergyOutputLabels", payload);
            _sentEnergyOutputVersion = version;
        }
        catch (JSDisconnectedException) { /* circuit already gone */ }
    }

    private Plan? _zonePlan;
    private ShippingSafetyZoneDraft? _zoneDraft;
    private string? _sentShippingZones;

    /// <summary>The plan being viewed or edited, as provided by PlanDetails, whose zones the map shows.</summary>
    public Task SetShippingZonePlanAsync(Plan plan, ShippingSafetyZoneDraft? draft)
    {
        (_zonePlan, _zoneDraft) = (plan, draft);
        return SendShippingZonesAsync(BuildShippingZonePayload());
    }

    private string BuildShippingZonePayload()
    {
        var viewingPlan = GameUIStateService.SelectedPlanId.HasValue || GameUIStateService.EditMode;
        if (!viewingPlan || _zonePlan is null)
            return GameSessionService.BuildShippingZoneOverlay(null, null, GameUIStateService.ViewingTimeMonth);

        // "Original" shows the situation before the plan's own changes.
        return GameUIStateService.PlanViewMode == PlanViewMode.Original && !GameUIStateService.EditMode
            ? GameSessionService.BuildShippingZoneOverlay(_zonePlan with { ShippingSafetyZones = [] }, null)
            : GameSessionService.BuildShippingZoneOverlay(_zonePlan, _zoneDraft);
    }

    private async Task SendShippingZonesAsync(string payload)
    {
        if (MapJSModule is null || payload == _sentShippingZones) return;

        try
        {
            await MapJSModule.InvokeVoidAsync("setShippingZones", payload);
            _sentShippingZones = payload;
        }
        catch (JSDisconnectedException) { /* circuit already gone */ }
    }

    // Public method for UI components
    public Task ToggleLayerAsync(Layer entry, bool visible) 
        => ToggleLayerInternalAsync(entry, visible, skipProjection: false);
    
    // Internal method with skipProjection parameter for bulk operations
    internal async Task ToggleLayerInternalAsync(Layer entry, bool visible, bool skipProjection)
    {
        entry.Visible = visible;

        if (visible)
        {
            // Hidden layers are not materialized on warm return until user enables them.
            await EnsureLayerRenderedAsync(entry.LayerId, visible: true);

            // If a plan is currently selected, immediately project prior-plan changes onto
            // this layer so the user sees the correct world state without re-selecting the plan.
            // Otherwise (default view), project every already-implemented plan instead, so the
            // layer shows the current "now" world state without requiring a plan to be selected.
            if (!skipProjection)
            {
                var viewedPlan = GameUIStateService.SelectedPlanId is > 0
                    ? GameSessionService.Plans.FirstOrDefault(p => p.PlanId == GameUIStateService.SelectedPlanId)
                    : null;

                if (viewedPlan is not null)
                    await ApplyPlanProjectionAsync(viewedPlan, entry.LayerId);
                else if (GameUIStateService.ViewingTimeMonth is int viewingMonth)
                    await ApplyViewingTimeProjectionAsync(viewingMonth, entry.LayerId);
                else
                    await ApplyDefaultWorldProjectionAsync(entry.LayerId);
            }
        }
        else if (MapJSModule is not null)
        {
            await MapJSModule.InvokeVoidAsync("setLayerVisible", entry.LayerId, false);
        }

        if (visible && !entry.IsBaseLayer && !GameUIStateService.LegendOrderLayerIds.Contains(entry.LayerId))
            GameUIStateService.LegendOrderLayerIds.Add(entry.LayerId);
        else if (!visible)
            GameUIStateService.LegendOrderLayerIds.Remove(entry.LayerId);

        await SyncZIndicesAsync();
        GameSessionService.NotifyChanged();
    }

    // Internal so Game.razor.cs can reuse this for the initial cold-start layer load
    // instead of duplicating the materialization logic.
    internal async Task EnsureLayerRenderedAsync(string layerId, bool visible)
    {
        if (MapJSModule is null) return;

        var entry = GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == layerId);

        if (entry?.IsRaster == true)
        {
            // While a past "viewing time" is active (mutually exclusive with plan selection — see
            // GameTimeView.OnStateChanged), always re-fetch/re-add so a newly-shown raster reflects
            // the selected month rather than "now". Otherwise fall back to the normal
            // "materialize once per session" shortcut used by every other layer.
            var viewingMonth = GameUIStateService.SelectedPlanId is not > 0
                ? GameUIStateService.ViewingTimeMonth
                : null;

            if (viewingMonth is not null)
            {
                await ApplyRasterForViewingTimeAsync(layerId, viewingMonth, visible);
                return;
            }

            if (_materializedLayerIds.Contains(layerId))
            {
                await MapJSModule.InvokeVoidAsync("setLayerVisible", layerId, visible);
                return;
            }

            await ApplyRasterForViewingTimeAsync(layerId, null, visible);
            return;
        }

        if (_materializedLayerIds.Contains(layerId))
        {
            // Already parsed/added once this session — just toggle visibility instead of
            // re-parsing and rebuilding every feature from scratch again.
            await MapJSModule.InvokeVoidAsync("setLayerVisible", layerId, visible);
            return;
        }

        var snapshot = GameSessionService.MapLayerSnapshots.FirstOrDefault(s => s.LayerId == layerId);
        if (snapshot is null) return;

        // Always materialize vector layers, even when the base dataset has zero features (e.g. an
        // "Energy Cables" layer that only ever contains plan-added geometry) — the (empty) OpenLayers
        // vector layer still needs to exist so ApplyDefaultWorldProjectionAsync/ApplyPlanProjectionAsync
        // can add implemented/viewed plans' geometry onto it afterwards.
        await MapJSModule.InvokeVoidAsync(
            "addVectorLayer",
            snapshot.LayerId,
            snapshot.VectorGeometriesJson ?? "[]",
            snapshot.GeoType,
            snapshot.TypeColors,
            visible,
            snapshot.LabelKey);
        _materializedLayerIds.Add(layerId);
    }

    /// <summary>
    /// Computes and sends the world-state projection to the map for all finalised plans before
    /// <paramref name="plan"/>, and hides the base geometry that the plan itself modifies.
    /// Pass <paramref name="singleLayerId"/> to restrict processing to one layer — used when
    /// the user activates a layer from the panel while a plan is already selected.
    /// </summary>
    public async Task ApplyPlanProjectionAsync(Plan plan, string? singleLayerId = null)
    {
        // Prior finalised plans' hide/add contributions are cached in GameSessionService
        // (invalidated whenever plan data changes), so switching between already-viewed plans
        // during a long session no longer re-walks the full plan history each time.
        var projection = GameSessionService.GetFinalizedPlansProjection(plan.StartDate, plan.PlanId);
        await SendProjectionToMapAsync(projection, singleLayerId, plan);
    }

    /// <summary>
    /// Computes and sends the "now" world-state projection — every already-implemented plan's
    /// geometry — to the map. Used for the default view (no plan selected), so plans that have
    /// already been implemented (including starting plans implemented at the end of the Setup
    /// phase) are visible without the player needing to select them, mirroring how
    /// <see cref="ApplyPlanProjectionAsync"/> already does this for a specific plan's time context.
    /// Pass <paramref name="singleLayerId"/> to restrict processing to one layer — used when the
    /// user activates a layer from the panel while no plan is selected.
    /// </summary>
    public async Task ApplyDefaultWorldProjectionAsync(string? singleLayerId = null)
    {
        var projection = GameSessionService.GetImplementedPlansProjection();
        await SendProjectionToMapAsync(projection, singleLayerId);
        await SendShippingZonesAsync(BuildShippingZonePayload());
    }

    /// <summary>
    /// Computes and sends the "viewing time" world-state projection — every plan actually
    /// implemented by <paramref name="viewingMonth"/> — to the map. Used when the player has
    /// rewound the default view (no plan selected) to a past month via GameTimeView's clock
    /// picker. Pass <paramref name="singleLayerId"/> to restrict processing to one layer — used
    /// when the user activates a layer from the panel while a viewing time is active.
    /// </summary>
    public async Task ApplyViewingTimeProjectionAsync(int viewingMonth, string? singleLayerId = null)
    {
        var projection = GameSessionService.GetViewingTimeProjection(viewingMonth);
        await SendProjectionToMapAsync(projection, singleLayerId);
    }

    /// <summary>
    /// Swaps a raster layer's displayed image: the "now" snapshot already cached on
    /// MapLayerSnapshots when <paramref name="viewingTimeMonth"/> is null, or a historical fetch
    /// for that month otherwise. Reuses the already-idempotent "addRasterLayer" JS call (it
    /// removes then re-adds), so this is safe to call whether or not the layer was materialized
    /// before. If the historical fetch returns nothing, whatever is already shown is left alone.
    /// </summary>
    private async Task ApplyRasterForViewingTimeAsync(string layerId, int? viewingTimeMonth, bool visible)
    {
        if (MapJSModule is null) return;

        var snapshot = GameSessionService.MapLayerSnapshots.FirstOrDefault(s => s.LayerId == layerId);
        if (snapshot is null) return;

        string? imageData = snapshot.RasterImageData;
        double[][]? bounds = snapshot.RasterProjBounds;

        if (viewingTimeMonth is int month)
        {
            var historical = await GameSessionService.GetRasterAtMonthAsync(layerId, month);
            if (historical is null) return;
            (imageData, bounds) = historical.Value;
        }

        if (imageData is null || bounds is null) return;

        await MapJSModule.InvokeVoidAsync(
            "addRasterLayer",
            layerId,
            imageData,
            bounds,
            0.9,
            visible,
            snapshot.RasterColorMap.Count > 0 ? snapshot.RasterColorMap : null,
            snapshot.RasterMinCutoffNorm,
            snapshot.RasterInterpolate);
        _materializedLayerIds.Add(layerId);
    }

    /// <summary>
    /// Re-applies the correct raster image (historical or "now") to every currently-visible raster
    /// layer when the viewing time changes. Only visible layers are touched — a typical session
    /// only ever has one or two raster layers active at once, so there's no need to pre-fetch
    /// hidden ones.
    /// </summary>
    public async Task RefreshVisibleRastersForViewingTimeAsync(int? viewingTimeMonth)
    {
        foreach (var entry in GameSessionService.LayerEntries.Where(e => e.IsRaster && e.Visible))
            await ApplyRasterForViewingTimeAsync(entry.LayerId, viewingTimeMonth, visible: true);

        await SyncZIndicesAsync();
    }

    /// <summary>
    /// Shared by <see cref="ApplyPlanProjectionAsync"/> and <see cref="ApplyDefaultWorldProjectionAsync"/>:
    /// filters a <see cref="PlanProjection"/> down to <paramref name="singleLayerId"/> (if given),
    /// optionally folds in <paramref name="currentPlan"/>'s own deletions/modifications, and pushes
    /// the result to the map via the (idempotent) JS "applyPlanProjection" call.
    /// </summary>
    private async Task SendProjectionToMapAsync(PlanProjection projection, string? singleLayerId, Plan? currentPlan = null)
    {
        if (MapJSModule is null) return;

        var hiddenFeatures = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var addedFeatures  = new List<object>();

        foreach (var (layerId, ids) in projection.HiddenByLayer)
        {
            if (singleLayerId is not null &&
                !string.Equals(layerId, singleLayerId, StringComparison.OrdinalIgnoreCase))
                continue;
            hiddenFeatures[layerId] = new HashSet<string>(ids, StringComparer.OrdinalIgnoreCase);
        }

        foreach (var feature in projection.AddedFeatures)
        {
            if (singleLayerId is not null &&
                !string.Equals(feature.LayerId, singleLayerId, StringComparison.OrdinalIgnoreCase))
                continue;

            addedFeatures.Add(new {
                layerId   = feature.LayerId,
                geoType   = feature.GeoType,
                id        = feature.Id,
                typeIndex = feature.TypeIndex,
                country   = feature.Country,
                coords    = feature.Coordinates.ToArray()
            });
        }

        // Process current plan if provided (hide base-layer features it modifies)
        if (currentPlan is not null)
        {
            foreach (var planLayer in currentPlan.Layers)
            {
                if (string.IsNullOrEmpty(planLayer.OriginalLayerId)) continue;
                if (singleLayerId is not null &&
                    !string.Equals(planLayer.OriginalLayerId, singleLayerId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!hiddenFeatures.TryGetValue(planLayer.OriginalLayerId, out var ids))
                    hiddenFeatures[planLayer.OriginalLayerId] = ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var deletedId in planLayer.DeletedPersistentIds)
                    ids.Add(deletedId);

                foreach (var geo in planLayer.Geometry)
                {
                    if (!string.IsNullOrEmpty(geo.PersistentId) && geo.PersistentId != geo.Id)
                        ids.Add(geo.PersistentId);
                }
            }
        }

        if (hiddenFeatures.Count > 0 || addedFeatures.Count > 0)
            await MapJSModule.InvokeVoidAsync("applyPlanProjection",
                JsonSerializer.Serialize(new {
                    hidden = hiddenFeatures.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.ToArray()),
                    added  = addedFeatures
                }));
    }

    /// <summary>Assigns z-indices so that GameSessionService.LegendOrder[0] = bottom, last = top.</summary>
    public async Task SyncZIndicesAsync()
    {
        if (MapJSModule is null) return;

        // Snapshot the list before iterating: the await inside the loop yields control,
        // which allows concurrent plan-activation/deactivation tasks to Add or Remove
        // entries from LegendOrderLayerIds mid-iteration, causing an
        // InvalidOperationException.  A snapshot keeps the iteration stable while
        // the live list remains free to be updated by other operations.
        var snapshot = GameUIStateService.LegendOrderLayerIds.ToList();

        int i = 0;
        foreach (string layerId in snapshot)
        {
            await MapJSModule.InvokeVoidAsync("setLayerZIndex", layerId, i + 1);
            i++;
        }
    }
}