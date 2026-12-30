using System.Globalization;
using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents.PlanPanelComponents;

public partial class PlanPanelShippingSafetyZones : GameComponentBase
{
    [Parameter] public Plan? Plan { get; set; }
    [Parameter] public ShippingSafetyZoneDraft Draft { get; set; } = new();
    [Parameter] public EventCallback OnClose { get; set; }

    private ShippingSafetyZones GetShippingSafetyZones() =>
        GameSessionService.GetShippingSafetyZones(Plan, GameUIStateService.EditMode ? Draft : null);

    private void OnRestrictionSizeChanged(string layerId, int typeId, int countryId, double newSize)
    {
        Draft.Changes[countryId][layerId][typeId] = newSize;
        StateHasChanged();
    }
}
