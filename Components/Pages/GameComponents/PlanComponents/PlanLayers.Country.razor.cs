using Microsoft.JSInterop;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

/// <summary>
/// Which country owns the geometry drawn or selected in the geometry tool. As in the Unity client, only
/// Admins choose it; everyone else's new geometry belongs to the plan's country.
/// </summary>
public partial class PlanLayers
{
    private const int AdminId = 1;

    private int _geometryToolNewCountry;
    private int _geometryToolSelectedCountry;

    public bool CanPickCountry => UserSessionService.User.Country.Id == AdminId;

    /// <summary>The Admin team can't own geometry on energy layers.</summary>
    public bool CanOwnGeometry =>
        GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == _geometryToolLayerId)?.EditingType
            is not ("cable" or "transformer" or "socket" or "sourcepoint" or "sourcepolygon"
                or "sourcepolygonpoint" or "multitypesourcepolygon");

    public int GeometryToolShownCountry =>
        _geometryToolSelectedFeatureId is not null && !_geometryToolCreate
            ? _geometryToolSelectedCountry
            : _geometryToolNewCountry;

    /// <summary>CountrySelector uses null for the viewer's own team.</summary>
    public int? ToSelectorValue(int countryId) =>
        countryId == UserSessionService.User.Country.Id ? null : countryId;

    private void ResetGeometryCountry() =>
        _geometryToolNewCountry = CanPickCountry
            ? GameSessionService.Countries.FirstOrDefault(c => c.Id > 2)?.Id ?? AdminId
            : GameSessionService.SelectedPlan?.Country ?? UserSessionService.User.Country.Id;

    public async Task SetGeometryCountryAsync(int? selectorValue)
    {
        var countryId = selectorValue ?? UserSessionService.User.Country.Id;
        if (Map?.MapJSModule is null || _geometryToolLayerId is null) return;

        if (_geometryToolSelectedFeatureId is not null && !_geometryToolCreate)
        {
            if (countryId == _geometryToolSelectedCountry || _geometryToolSelectedIsMarkedForDeletion) return;

            var action = new CountryChangeAction(
                _geometryToolSelectedFeatureId, _geometryToolSelectedCountry, countryId, _geometryToolSelectedWorldStateId);
            _drawingUndoStack.Add(action);
            _drawingRedoStack.Clear();
            await ApplyCountryAsync(action, countryId);
        }
        else
        {
            _geometryToolNewCountry = countryId;
            if (_geometryToolCreate)
                await StartGeometryCreateAsync(_geometryToolTypeIndex);
        }

        StateHasChanged();
    }

    private async Task ApplyCountryAsync(CountryChangeAction action, int countryId)
    {
        if (Map?.MapJSModule is null || _geometryToolLayerId is null) return;

        await Map.MapJSModule.InvokeVoidAsync("setFeatureCountry", action.FeatureId, countryId);
        if (action.FeatureId == _geometryToolSelectedFeatureId)
            _geometryToolSelectedCountry = countryId;

        if (action.WorldStateId is null) return;

        var isOriginal = await Map.MapJSModule.InvokeAsync<bool>("isFeatureInOriginalState", action.FeatureId);
        await UpdateGeometryBadgeAsync(action.FeatureId, isOriginal ? "none" : "edit");
        await Map.MapJSModule.InvokeVoidAsync(
            isOriginal ? "unhideBaseGeometry" : "hideBaseGeometry", _geometryToolLayerId, action.WorldStateId);
    }

    private async Task StartGeometryCreateAsync(int typeIndex)
    {
        if (Map?.MapJSModule is null || _geometryToolLayerId is null) return;
        var layerEntry = GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == _geometryToolLayerId);
        await Map.MapJSModule.InvokeVoidAsync("startGeometryCreate",
            _geometryToolLayerId, layerEntry?.GeoType ?? "polygon", typeIndex, _dotNetRef, _geometryToolNewCountry);
    }

    private sealed record CountryChangeAction(
        string FeatureId, int OldCountry, int NewCountry, string? WorldStateId) : DrawingAction;
}
