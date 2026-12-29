using System.Globalization;
using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents.PlanPanelComponents;

public partial class PlanPanelShippingSafetyZones : GameComponentBase
{
    [Parameter] public Plan? Plan { get; set; }
    [Parameter] public EventCallback OnClose { get; set; }

    private void OnEffortPercentChanged()
    {
        StateHasChanged();
    }
}
