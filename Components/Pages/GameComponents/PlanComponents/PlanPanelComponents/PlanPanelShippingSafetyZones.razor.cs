using System.Globalization;
using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents.PlanPanelComponents;

public partial class PlanPanelShippingSafetyZones : GameComponentBase
{
    [Parameter] public Plan? Plan { get; set; }
    /// <summary>The layers selected for the plan while editing, which may not have been saved yet.</summary>
    [Parameter] public IReadOnlyCollection<string> EditPlanLayerIds { get; set; } = [];
    [Parameter] public ShippingSafetyZoneDraft Draft { get; set; } = new();
    [Parameter] public EventCallback OnDraftChanged { get; set; }
    [Parameter] public EventCallback OnClose { get; set; }

    private List<Layer> Layers => Plan is null
        ? []
        : (GameUIStateService.EditMode ? EditPlanLayerIds : Plan.Layers.Select(l => l.OriginalLayerId))
            .Select(id => GameSessionService.LayerEntries.FirstOrDefault(e => e.LayerId == id))
            .OfType<Layer>()
            .Where(l => !l.IsRaster && l.TypeDefs.Count > 0)
            .ToList();

    private static double ToKilometres(double size) =>
        Math.Round(size * Services.GameSessionService.MaxShippingZoneMetres / 1000, 2);

    private Task OnRestrictionSizeChanged(string layerId, int typeId, int countryId, double kilometres)
    {
        Draft.Set(countryId, layerId, typeId, kilometres * 1000 / Services.GameSessionService.MaxShippingZoneMetres);
        return OnDraftChanged.InvokeAsync();
    }
}

