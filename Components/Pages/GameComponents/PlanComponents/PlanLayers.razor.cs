using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

public partial class PlanLayers : GameComponentBase, IDisposable
{
    [Parameter] public Plan? Plan { get; set; }
    [Parameter] public bool EditSaving { get; set; }
    [Parameter] public HashSet<string> EditPlanLayerIds { get; set; } = [];
    [Parameter] public EventCallback<HashSet<string>> EditPlanLayerIdsChanged { get; set; }
    [Parameter] public MapViewPort? Map { get; set; }
    [Parameter] public EventCallback OnSubPanelOpening { get; set; }

    // Expose GameSessionService publicly for child components
    public new GameSessionService GameSessionService => base.GameSessionService;

    private bool _layerPickerOpen = false;

    /// <summary>Closes all sub-panels (layer picker + geometry tool). Called by PlanDetails for mutual exclusion.</summary>
    public void CloseSubPanel()
    {
        _layerPickerOpen = false;
        if (_geometryToolLayerId is not null && Map?.MapJSModule is not null)
            _ = Map.MapJSModule.InvokeVoidAsync("stopGeometryEditing");
        _geometryToolLayerId = null;
        StateHasChanged();
    }

    private string? _geometryToolLayerId;
    /// <summary>
    /// Every layer whose geometry tool was opened in this edit session, with the world-state features
    /// deleted on it. Kept until edit mode ends, so that Accept saves the changes on all of them.
    /// </summary>
    private readonly Dictionary<string, HashSet<string>> _geometryEdits = new(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, HashSet<string>> GeometryEdits => _geometryEdits;
    private int? _geometryEditsPlanId;
    public bool _geometryToolCreate;
    public string _geometryToolTypes = "0";
    public List<DrawingAction> _drawingUndoStack = [];
    public List<DrawingAction> _drawingRedoStack = [];
    /// <summary>The open layer's entry in <see cref="_geometryEdits"/>.</summary>
    private HashSet<string> _deletedWorldStateIds = [];

    private DotNetObjectReference<PlanLayers>? _dotNetRef;

    private Plan _detailPlan => Plan ?? new Plan();

    private List<string> _detailLayers
    {
        get
        {
            if (Plan == null) return [];
            return Plan.Layers
                .Select(l => GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == l.OriginalLayerId)?.DisplayName)
                .OfType<string>()
                .Distinct()
                .ToList();
        }
    }

    protected override void OnInitialized()
    {
        base.OnInitialized();
        _dotNetRef = DotNetObjectReference.Create(this);
    }

    protected override void OnParametersSet()
    {
        var planId = GameUIStateService.SelectedPlanId;
        if (!GameUIStateService.EditMode || planId != _geometryEditsPlanId)
            DiscardGeometryEdits();
        _geometryEditsPlanId = planId;
    }

    private void DiscardGeometryEdits()
    {
        if (_geometryToolLayerId is not null && Map?.MapJSModule is not null)
            _ = Map.MapJSModule.InvokeVoidAsync("stopGeometryEditing");
        _geometryToolLayerId = null;
        _geometrySelection = [];
        _geometryEdits.Clear();
        _drawingUndoStack.Clear();
        _drawingRedoStack.Clear();
    }

    private async Task OpenGeometryToolAsync(string layerId)
    {
        if (_geometryToolLayerId == layerId)
        {
            await CloseGeometryToolAsync();
            return;
        }
        // Opening a geometry tool: close all other sub-panels in PlanDetails first.
        await OnSubPanelOpening.InvokeAsync();
        _layerPickerOpen = false;
        if (Map?.MapJSModule is null) return;
        _geometryToolLayerId = layerId;
        _geometryToolTypes = "0";
        _geometryToolCreate = false;
        _geometrySelection = [];
        _drawingUndoStack.Clear();
        _drawingRedoStack.Clear();
        ResetGeometryCountry();

        await Map.MapJSModule.InvokeVoidAsync("startGeometryEdit", layerId, _dotNetRef, EditPlanLayerIds.ToArray());

        var plan = GameSessionService.Plans.FirstOrDefault(p => p.PlanId == GameUIStateService.SelectedPlanId);
        var planLayer = plan?.Layers.FirstOrDefault(l => 
            string.Equals(l.OriginalLayerId, layerId, StringComparison.OrdinalIgnoreCase));
        // Only the first time: reopening a layer must keep this session's deletions and restores.
        if (!_geometryEdits.TryGetValue(layerId, out var deletedIds))
        {
            _geometryEdits[layerId] = deletedIds = new HashSet<string>(planLayer?.DeletedPersistentIds ?? []);
        }
        _deletedWorldStateIds = deletedIds;

        var isNewPlan = GameUIStateService.SelectedPlanId == 0;
        int startDate = isNewPlan 
            ? (GameSessionService.GameStartYear > 0 ? (DateTime.UtcNow.Year - GameSessionService.GameStartYear) * 12 + DateTime.UtcNow.Month - 1 : 0)
            : (plan?.StartDate ?? 0);

        var worldState = GameSessionService.GetProjectedLayerGeometries(layerId, startDate);
        var layerEntry = GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == layerId);
        var geoType = layerEntry?.GeoType ?? "polygon";

        var planOwnIds = plan?.Layers
            .FirstOrDefault(l => string.Equals(l.OriginalLayerId, layerId, StringComparison.OrdinalIgnoreCase))
            ?.Geometry
            .Select(g => g.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase)
            ?? new HashSet<string>();

        var toLoad = worldState
            .Where(g => !planOwnIds.Contains(g.FeatureId) && g.Coordinates.Count > 0)
            .Select(g => new
            {
                id = g.FeatureId,
                layerId,
                geoType,
                types = g.Types,
                coords = g.Coordinates.Select(c => new[] { c[0], c[1] }).ToArray(),
                // As in Unity, geometry without an owner belongs to the EEZ it lies in.
                country = g.Country > 0 ? g.Country : GameSessionService.GetMainEezCountry(layerEntry, g.Coordinates),
            })
            .ToList();

        if (toLoad.Count > 0)
            await Map.MapJSModule.InvokeVoidAsync("loadWorldStateFeatures",
                JsonSerializer.Serialize(toLoad));

        foreach (var deletedId in _deletedWorldStateIds)
        {
            await Map.MapJSModule.InvokeVoidAsync("markFeatureAsDeleted", deletedId);
        }

        if (planLayer is not null)
        {
            foreach (var geo in planLayer.Geometry)
            {
                if (!string.IsNullOrEmpty(geo.PersistentId) && geo.PersistentId != geo.Id)
                {
                    await Map.MapJSModule.InvokeVoidAsync("hideBaseGeometry", layerId, geo.PersistentId);
                }
            }
        }

        StateHasChanged();
    }

    public async Task CloseGeometryToolAsync()
    {
        if (Map?.MapJSModule is not null)
        {
            await Map.MapJSModule.InvokeVoidAsync("stopGeometryEditing");
            if (_geometryToolLayerId is not null)
                await Map.MapJSModule.InvokeVoidAsync("removeUnchangedWorldStateFeatures", _geometryToolLayerId);
        }
        _geometryToolLayerId = null;
        _geometrySelection = [];
        _drawingUndoStack.Clear();
        _drawingRedoStack.Clear();
        StateHasChanged();
    }

    public async Task SetGeometryModeCreateAsync()
    {
        if (Map?.MapJSModule is null || _geometryToolLayerId is null) return;
        _geometryToolCreate = true;
        _geometrySelection = [];
        await StartGeometryCreateAsync(_geometryToolTypes);
        StateHasChanged();
    }

    public async Task SetGeometryModeEditAsync()
    {
        if (Map?.MapJSModule is null || _geometryToolLayerId is null) return;
        _geometryToolCreate = false;
        _geometrySelection = [];
        await Map.MapJSModule.InvokeVoidAsync("startGeometryEdit", _geometryToolLayerId, _dotNetRef, EditPlanLayerIds.ToArray());
        StateHasChanged();
    }

    public Task SetGeometryTypeIndexAsync(int idx) => SetGeometryTypesAsync(GeometryTypes.Format([idx]));

    /// <summary>Checks or unchecks one type on a multi-type layer. Geometry always keeps at least one.</summary>
    public async Task ToggleGeometryTypeAsync(int idx)
    {
        var types = GeometryTypes.Parse(GeometryToolShownTypes).ToHashSet();
        if (!types.Remove(idx))
            types.Add(idx);
        if (types.Count > 0)
            await SetGeometryTypesAsync(GeometryTypes.Format(types));
    }

    private async Task SetGeometryTypesAsync(string types)
    {
        var changes = ChangeableSelection
            .Where(g => g.Types != types)
            .Select(g => (DrawingAction)new TypeChangeAction(g.FeatureId, g.Types, types, g.WorldStateId))
            .ToList();

        _geometryToolTypes = types;
        if (changes.Count > 0)
        {
            await PerformDrawingActionsAsync(changes);
            return;
        }

        if (_geometryToolCreate)
            await StartGeometryCreateAsync(types);
        StateHasChanged();
    }

    public async Task UndoDrawingActionAsync()
    {
        if (_drawingUndoStack.Count == 0 || Map?.MapJSModule is null) return;
        var action = _drawingUndoStack[^1];
        _drawingUndoStack.RemoveAt(_drawingUndoStack.Count - 1);
        _drawingRedoStack.Add(action);
        await ApplyDrawingActionAsync(action, undo: true);
        await RefreshGeometrySelectionAsync();
        StateHasChanged();
    }

    public async Task RedoDrawingActionAsync()
    {
        if (_drawingRedoStack.Count == 0 || Map?.MapJSModule is null) return;
        var action = _drawingRedoStack[^1];
        _drawingRedoStack.RemoveAt(_drawingRedoStack.Count - 1);
        _drawingUndoStack.Add(action);
        await ApplyDrawingActionAsync(action, undo: false);
        await RefreshGeometrySelectionAsync();
        StateHasChanged();
    }

    private async Task ApplyDrawingActionAsync(DrawingAction action, bool undo)
    {
        if (Map?.MapJSModule is null) return;
        switch (action)
        {
            case BatchAction batch:
                foreach (var item in undo ? batch.Actions.Reverse() : batch.Actions)
                    await ApplyDrawingActionAsync(item, undo);
                break;
            case MoveAction m:
                var coords = undo ? m.OldCoords : m.NewCoords;
                await Map.MapJSModule.InvokeVoidAsync("setFeatureCoords", m.FeatureId, coords);
                if (m.WorldStateId is not null && m.LayerId is not null)
                {
                    if (undo)
                    {
                        await Map.MapJSModule.InvokeVoidAsync("checkAndUnhideIfOriginal", m.LayerId, m.FeatureId);
                        var isOriginal = await Map.MapJSModule.InvokeAsync<bool>("isFeatureInOriginalState", m.FeatureId);
                        await UpdateGeometryBadgeAsync(m.FeatureId, isOriginal ? "none" : "edit");
                    }
                    else
                    {
                        await UpdateGeometryBadgeAsync(m.FeatureId, "edit");
                        await Map.MapJSModule.InvokeVoidAsync("hideBaseGeometry", m.LayerId, m.WorldStateId);
                    }
                }
                break;
            case AddAction a:
                if (undo)
                {
                    await UpdateGeometryBadgeAsync(a.TempId, "none");
                    await Map.MapJSModule.InvokeVoidAsync("removeFeatureFromOverlay", a.TempId);
                }
                else
                {
                    await Map.MapJSModule.InvokeVoidAsync("addFeatureToOverlay", JsonSerializer.Serialize(new
                    {
                        featureId = a.TempId, originalLayerId = a.OriginalLayerId,
                        types = a.Types, geoType = a.GeoType, coords = a.Coords, country = a.Country
                    }));
                    await UpdateGeometryBadgeAsync(a.TempId, "plus");
                }
                break;
            case DeleteAction d:
                if (undo)
                {
                    if (d.WorldStateId is not null)
                    {
                        _deletedWorldStateIds.Remove(d.WorldStateId);
                        await Map.MapJSModule.InvokeVoidAsync("unmarkFeatureAsDeleted", d.FeatureId);
                        if (!d.WasModified && d.OriginalLayerId is not null)
                        {
                            await Map.MapJSModule.InvokeVoidAsync("checkAndUnhideIfOriginal", d.OriginalLayerId, d.FeatureId);
                            var isOriginal = await Map.MapJSModule.InvokeAsync<bool>("isFeatureInOriginalState", d.FeatureId);
                            await UpdateGeometryBadgeAsync(d.FeatureId, isOriginal ? "none" : "edit");
                        }
                        else
                        {
                            await UpdateGeometryBadgeAsync(d.FeatureId, "edit");
                        }
                    }
                    else
                    {
                        await Map.MapJSModule.InvokeVoidAsync("addFeatureToOverlay", JsonSerializer.Serialize(new
                        {
                            featureId = d.FeatureId, originalLayerId = d.OriginalLayerId,
                            types = d.Types, geoType = d.GeoType, coords = d.Coords, country = d.Country
                        }));
                        await UpdateGeometryBadgeAsync(d.FeatureId, "plus");
                    }
                }
                else
                {
                    if (d.WorldStateId is not null)
                    {
                        _deletedWorldStateIds.Add(d.WorldStateId);
                        await Map.MapJSModule.InvokeVoidAsync("markFeatureAsDeleted", d.FeatureId);
                    }
                    else
                    {
                        await UpdateGeometryBadgeAsync(d.FeatureId, "none");
                        await Map.MapJSModule.InvokeVoidAsync("removeFeatureFromOverlay", d.FeatureId);
                    }
                }
                break;
            case CountryChangeAction c:
                await ApplyCountryAsync(c, undo ? c.OldCountry : c.NewCountry);
                break;
            case TypeChangeAction t:
                await Map.MapJSModule.InvokeVoidAsync("setFeatureType", t.FeatureId, undo ? t.OldTypes : t.NewTypes);
                if (t.WorldStateId is not null)
                    await SyncWorldStateMarkersAsync(t.FeatureId, t.WorldStateId);
                break;
        }
    }

    [JSInvokable]
    public void OnGeometriesModified(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var moves = new List<MoveAction>();
            foreach (var move in doc.RootElement.EnumerateArray())
            {
                var featureId = move.GetProperty("featureId").GetString() ?? "";
                var worldStateId = move.TryGetProperty("worldStateId", out var wsEl) && wsEl.ValueKind != JsonValueKind.Null
                    ? wsEl.GetString() : null;
                var oldCoords = ParseCoordArray(move.GetProperty("oldCoords"));
                var newCoords = ParseCoordArray(move.GetProperty("newCoords"));
                moves.Add(new MoveAction(featureId, _geometryToolLayerId ?? "", oldCoords, newCoords, worldStateId));
            }
            if (moves.Count == 0) return;

            _drawingUndoStack.Add(moves.Count == 1 ? moves[0] : new BatchAction(moves.ToArray()));
            _drawingRedoStack.Clear();
            InvokeAsync(async () =>
            {
                foreach (var move in moves.Where(m => m.WorldStateId is not null))
                {
                    await UpdateGeometryBadgeAsync(move.FeatureId, "edit");
                    if (_geometryToolLayerId is not null && Map?.MapJSModule is not null)
                        await Map.MapJSModule.InvokeVoidAsync("hideBaseGeometry", _geometryToolLayerId, move.WorldStateId);
                }
                await RefreshGeometrySelectionAsync();
                StateHasChanged();
            });
        }
        catch { }
    }

    [JSInvokable]
    public void OnGeometryCreated(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var tempId = root.GetProperty("tempId").GetString() ?? "";
            var layerId = root.TryGetProperty("originalLayerId", out var lidEl) ? lidEl.GetString() ?? (_geometryToolLayerId ?? "") : (_geometryToolLayerId ?? "");
            var types = root.TryGetProperty("types", out var tsEl) ? tsEl.GetString() ?? _geometryToolTypes : _geometryToolTypes;
            var geoType = root.TryGetProperty("geoType", out var gtEl) ? gtEl.GetString() ?? "polygon" : "polygon";
            var coords = ParseCoordArray(root.GetProperty("coords"));
            var country = root.TryGetProperty("country", out var cEl) ? cEl.GetInt32() : _geometryToolNewCountry;
            _drawingUndoStack.Add(new AddAction(tempId, layerId, types, geoType, coords, country));
            _drawingRedoStack.Clear();
            if (!string.IsNullOrEmpty(tempId))
            {
                InvokeAsync(async () =>
                {
                    await UpdateGeometryBadgeAsync(tempId, "plus");
                    StateHasChanged();
                });
            }
            else
            {
                InvokeAsync(StateHasChanged);
            }
        }
        catch { }
    }

    private static double[][] ParseCoordArray(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Array) return [];
        var result = new List<double[]>();
        foreach (var item in el.EnumerateArray())
            if (item.ValueKind == JsonValueKind.Array)
                result.Add(item.EnumerateArray().Select(v => v.GetDouble()).ToArray());
        return [.. result];
    }

    private async Task UpdateGeometryBadgeAsync(string featureId, string badgeType)
    {
        if (Map?.MapJSModule is null || string.IsNullOrEmpty(featureId)) return;
        try
        {
            await Map.MapJSModule.InvokeVoidAsync("updateFeatureBadge", featureId, badgeType);
        }
        catch { }
    }

    private async Task ToggleLayerPickerAsync()
    {
        if (!_layerPickerOpen)
            await OnSubPanelOpening.InvokeAsync();
        _layerPickerOpen = !_layerPickerOpen;
        if (_layerPickerOpen)
        {
            if (_geometryToolLayerId is not null && Map?.MapJSModule is not null)
                await Map.MapJSModule.InvokeVoidAsync("stopGeometryEditing");
            _geometryToolLayerId = null;
        }
    }

    private async Task ToggleEditLayerAsync(string layerId)
    {
        var wasAdded = !EditPlanLayerIds.Remove(layerId);
        if (wasAdded)
        {
            EditPlanLayerIds.Add(layerId);
            var layerEntry = GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == layerId);
            if (layerEntry is not null && !layerEntry.Visible && Map is not null)
            {
                await Map.ToggleLayerAsync(layerEntry, true);
            }
        }
        await EditPlanLayerIdsChanged.InvokeAsync(EditPlanLayerIds);
    }

    public void Dispose()
    {
        _dotNetRef?.Dispose();
    }

    // Drawing action records
    public abstract record DrawingAction;
    private sealed record MoveAction(
        string FeatureId, string LayerId, double[][] OldCoords, double[][] NewCoords, string? WorldStateId) : DrawingAction;
    private sealed record AddAction(
        string TempId, string OriginalLayerId, string Types, string GeoType, double[][] Coords, int Country) : DrawingAction;
    private sealed record DeleteAction(
        string FeatureId, string OriginalLayerId, string Types, string GeoType, double[][] Coords,
        string? WorldStateId, bool WasModified, int Country) : DrawingAction;
    private sealed record TypeChangeAction(
        string FeatureId, string OldTypes, string NewTypes, string? WorldStateId) : DrawingAction;
}