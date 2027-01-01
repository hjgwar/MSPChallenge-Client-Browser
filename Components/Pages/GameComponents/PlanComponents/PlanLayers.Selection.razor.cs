using System.Text.Json;
using Microsoft.JSInterop;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

/// <summary>
/// The geometry selected in the geometry tool. The map owns the selection; this copy is replaced
/// whenever the map reports it and re-read after every change made to it.
/// </summary>
public partial class PlanLayers
{
    private IReadOnlyList<SelectedGeometry> _geometrySelection = [];

    public int GeometrySelectionCount => _geometryToolCreate ? 0 : _geometrySelection.Count;

    public bool CanDeleteSelection => ChangeableSelection.Any();

    public bool CanRestoreSelection => !_geometryToolCreate && _geometrySelection.Any(IsMarkedForDeletion);

    /// <summary>The types to show as chosen; empty when the selected geometry differs, as in Unity.</summary>
    public string GeometryToolShownTypes =>
        GeometrySelectionCount > 0 && _geometrySelection.Any(g => g.Types != _geometrySelection[0].Types)
            ? ""
            : _geometryToolTypes;

    /// <summary>Geometry marked for deletion can only be restored, so other changes skip it.</summary>
    private IEnumerable<SelectedGeometry> ChangeableSelection =>
        _geometryToolCreate ? [] : _geometrySelection.Where(g => !IsMarkedForDeletion(g));

    private bool IsMarkedForDeletion(SelectedGeometry geometry) =>
        geometry.WorldStateId is not null && _deletedWorldStateIds.Contains(geometry.WorldStateId);

    [JSInvokable]
    public void OnGeometrySelected(string json)
    {
        SetGeometrySelection(JsonSerializer.Deserialize<List<SelectedGeometry>>(json, JsonSerializerOptions.Web));
        InvokeAsync(StateHasChanged);
    }

    private void SetGeometrySelection(IReadOnlyList<SelectedGeometry>? selection)
    {
        _geometrySelection = selection ?? [];
        if (_geometrySelection.Count > 0 && GeometryToolShownTypes != "")
            _geometryToolTypes = _geometrySelection[0].Types;
    }

    private async Task RefreshGeometrySelectionAsync()
    {
        if (Map?.MapJSModule is null) return;
        SetGeometrySelection(await Map.MapJSModule.InvokeAsync<List<SelectedGeometry>>("getGeometrySelection"));
    }

    /// <summary>Applies changes to the selection as a single step on the undo stack.</summary>
    private async Task PerformDrawingActionsAsync(IReadOnlyList<DrawingAction> actions)
    {
        if (actions.Count == 0) return;
        var action = actions.Count == 1 ? actions[0] : new BatchAction(actions);
        _drawingUndoStack.Add(action);
        _drawingRedoStack.Clear();
        await ApplyDrawingActionAsync(action, undo: false);
        await RefreshGeometrySelectionAsync();
        StateHasChanged();
    }

    public async Task DeleteSelectedGeometryAsync()
    {
        if (_geometryToolLayerId is null || Map?.MapJSModule is null) return;
        var geoType = GameSessionService.LayerEntries
            .FirstOrDefault(e => e.LayerId == _geometryToolLayerId)?.GeoType ?? "polygon";

        var actions = new List<DrawingAction>();
        foreach (var geometry in ChangeableSelection.ToList())
        {
            var wasModified = geometry.WorldStateId is not null
                && !await Map.MapJSModule.InvokeAsync<bool>("isFeatureInOriginalState", geometry.FeatureId);
            actions.Add(new DeleteAction(
                geometry.FeatureId, _geometryToolLayerId, geometry.Types, geoType,
                geometry.Coords, geometry.WorldStateId, wasModified, geometry.Country));
        }
        if (actions.Count == 0) return;

        await PerformDrawingActionsAsync(actions);
        await Map.MapJSModule.InvokeVoidAsync("clearGeometrySelection");
        _geometrySelection = [];
        StateHasChanged();
    }

    public async Task RestoreSelectedGeometryAsync()
    {
        if (_geometryToolLayerId is null || Map?.MapJSModule is null || !CanRestoreSelection) return;

        foreach (var geometry in _geometrySelection.Where(IsMarkedForDeletion).ToList())
        {
            _deletedWorldStateIds.Remove(geometry.WorldStateId!);
            await Map.MapJSModule.InvokeVoidAsync("unmarkFeatureAsDeleted", geometry.FeatureId);
            await SyncWorldStateMarkersAsync(geometry.FeatureId, geometry.WorldStateId!);
        }
        await RefreshGeometrySelectionAsync();
        StateHasChanged();
    }

    /// <summary>Shows existing geometry as edited or untouched, depending on whether it still differs.</summary>
    private async Task SyncWorldStateMarkersAsync(string featureId, string worldStateId)
    {
        if (Map?.MapJSModule is null || _geometryToolLayerId is null) return;
        var isOriginal = await Map.MapJSModule.InvokeAsync<bool>("isFeatureInOriginalState", featureId);
        await UpdateGeometryBadgeAsync(featureId, isOriginal ? "none" : "edit");
        await Map.MapJSModule.InvokeVoidAsync(
            isOriginal ? "unhideBaseGeometry" : "hideBaseGeometry", _geometryToolLayerId, worldStateId);
    }

    public sealed record SelectedGeometry(
        string FeatureId, string Types, int Country, double[][] Coords, string? WorldStateId);

    private sealed record BatchAction(IReadOnlyList<DrawingAction> Actions) : DrawingAction;
}
