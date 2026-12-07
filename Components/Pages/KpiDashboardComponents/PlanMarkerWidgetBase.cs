using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Services;

namespace MSPChallenge_Client_Browser.Components.Pages.KpiDashboardComponents;

/// <summary>
/// Shared plan-implementation marker click handling for dashboard widgets that draw map-pin
/// markers (see kpi-dashboard.js's appendPlanPin): currently <see cref="KpiWidget"/> (per-month
/// chart markers) and <see cref="PlanTimelineWidget"/> (per-row markers). A single plan navigates
/// straight to the Game page; several plans sharing a marker show a small pick list first (see
/// <see cref="PlanMarkerPopup"/>).
/// </summary>
public abstract class PlanMarkerWidgetBase : ComponentBase
{
    [Inject] protected GameSessionService GameSessionService { get; set; } = null!;
    [Inject] protected GameUIStateService GameUIStateService { get; set; } = null!;
    [Inject] protected NavigationManager NavigationManager { get; set; } = null!;

    // Positioned at the raw click point rather than via an element-id lookup, since the marker is
    // a dynamically-drawn SVG shape with no stable element id to look up.
    protected bool PlanMarkerPopupOpen;
    protected List<(int PlanId, string Name, string Color)> PlanMarkerPlans = [];
    private double _planMarkerLeft;
    private double _planMarkerTop;

    protected string PlanMarkerPopupStyle => FormattableString.Invariant(
        $"left:{_planMarkerLeft}px; top:{_planMarkerTop}px;");

    /// <summary>Called from JS when the player clicks a plan-implementation marker.</summary>
    [JSInvokable]
    public void OnPlanMarkersClicked(int[] planIds, double clientX, double clientY, double viewportWidth)
    {
        if (planIds.Length == 1)
        {
            SelectPlanFromMarker(planIds[0]);
            return;
        }

        PlanMarkerPlans = GameSessionService.Plans
            .Where(p => planIds.Contains(p.PlanId))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => (p.PlanId, p.Name, GameSessionService.GetPlanCountryColor(p.Country)))
            .ToList();
        if (PlanMarkerPlans.Count == 0) return;

        const double popupWidth = 220;
        _planMarkerLeft = Math.Max(8, Math.Min(clientX, viewportWidth - popupWidth - 8));
        _planMarkerTop = clientY + 8;
        PlanMarkerPopupOpen = true;
        StateHasChanged();
    }

    protected void ClosePlanMarkerPopup() => PlanMarkerPopupOpen = false;

    /// <summary>Selects the plan on the Game page's Active Plan panel, then navigates there.</summary>
    protected void SelectPlanFromMarker(int planId)
    {
        PlanMarkerPopupOpen = false;
        GameUIStateService.SelectedPlanId = planId;
        GameUIStateService.EditMode = false;
        NavigationManager.NavigateTo("/game");
    }
}
