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

    public bool CanPickCountry => UserSessionService.User.Country.Id == AdminId;

    /// <summary>The Admin team can't own geometry on energy layers.</summary>
    public bool CanOwnGeometry =>
        GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == _geometryToolLayerId)?.EditingType
            is not ("cable" or "transformer" or "socket" or "sourcepoint" or "sourcepolygon"
                or "sourcepolygonpoint" or "multitypesourcepolygon");

    /// <summary>-1, which no country has, when the selected geometry differs in owner.</summary>
    public int GeometryToolShownCountry =>
        GeometrySelectionCount == 0 ? _geometryToolNewCountry
        : _geometrySelection.All(g => g.Country == _geometrySelection[0].Country) ? _geometrySelection[0].Country
        : -1;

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

        if (GeometrySelectionCount > 0)
        {
            await PerformDrawingActionsAsync(ChangeableSelection
                .Where(g => g.Country != countryId)
                .Select(g => (DrawingAction)new CountryChangeAction(g.FeatureId, g.Country, countryId, g.WorldStateId))
                .ToList());
        }
        else
        {
            _geometryToolNewCountry = countryId;
            if (_geometryToolCreate)
                await StartGeometryCreateAsync(_geometryToolTypes);
        }

        StateHasChanged();
    }

    private async Task ApplyCountryAsync(CountryChangeAction action, int countryId)
    {
        if (Map?.MapJSModule is null) return;

        await Map.MapJSModule.InvokeVoidAsync("setFeatureCountry", action.FeatureId, countryId);
        if (action.WorldStateId is not null)
            await SyncWorldStateMarkersAsync(action.FeatureId, action.WorldStateId);
    }

    private async Task StartGeometryCreateAsync(string types)
    {
        if (Map?.MapJSModule is null || _geometryToolLayerId is null) return;
        var layerEntry = GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == _geometryToolLayerId);
        await Map.MapJSModule.InvokeVoidAsync("startGeometryCreate",
            _geometryToolLayerId, layerEntry?.GeoType ?? "polygon", types, _dotNetRef, _geometryToolNewCountry,
            EditPlanLayerIds.ToArray());
    }

    private sealed record CountryChangeAction(
        string FeatureId, int OldCountry, int NewCountry, string? WorldStateId) : DrawingAction;
}
