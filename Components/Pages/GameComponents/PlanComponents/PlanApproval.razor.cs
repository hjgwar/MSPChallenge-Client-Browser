using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

public partial class PlanApproval : GameComponentBase, IDisposable
{
    [Parameter] public bool SelectedPlanApprovalRequired { get; set; } = false;
    [Parameter] public EventCallback<bool> SelectedPlanApprovalRequiredChanged { get; set; }
    [Parameter] public EventCallback OnSubPanelOpening { get; set; }

    private IReadOnlyList<PlanApprovalRequirement> _approvalRequired = [];
    private bool _planApprovalOpen = false;

    /// <summary>Closes this sub-panel. Called by PlanDetails when another panel is opened.</summary>
    public void CloseSubPanel()
    {
        _planApprovalOpen = false;
        StateHasChanged();
    }

    /// <summary>Toggle the approval panel open/closed.</summary>
    public async Task ToggleApprovalPanel()
    {
        if (!_planApprovalOpen)
            await OnSubPanelOpening.InvokeAsync();
        _planApprovalOpen = !_planApprovalOpen;
        StateHasChanged();
    }

    protected override void OnInitialized()
    {
        GameSessionService.Changed += OnStateChanged;
        _ = CalculateApproval();
    }

    private void OnStateChanged()
    {
        // Recalculate whenever the server sends updated plan data — covers the
        // initial load as well as updates that arrive after a plan edit is saved.
        _ = InvokeAsync(async () =>
        {
            await CalculateApproval();
            StateHasChanged();
        });
    }

    public void Dispose()
    {
        GameSessionService.Changed -= OnStateChanged;
    }

    private async Task CalculateApproval()
    {
        if (GameSessionService.SelectedPlan is not { } plan) return;

        _approvalRequired = GameSessionService.GetApprovalRequirements(plan);
        SelectedPlanApprovalRequired = _approvalRequired.Count > 0;
        await SelectedPlanApprovalRequiredChanged.InvokeAsync(SelectedPlanApprovalRequired);
    }
}
