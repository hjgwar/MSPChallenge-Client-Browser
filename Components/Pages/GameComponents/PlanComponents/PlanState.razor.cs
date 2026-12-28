using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

public partial class PlanState : GameComponentBase
{
    [Parameter] public Plan? Plan { get; set; }
    [Parameter] public IReadOnlyList<PlanRestrictionIssue> SelectedPlanIssues { get; set; } = [];
    [Parameter] public bool SelectedPlanApprovalRequired { get; set; } = false;
    [Parameter] public EventCallback OnSubPanelOpening { get; set; }

    private bool _planStateOpen = false;
    private Models.PlanState? _planStatePending;
    private bool _planStateSending = false;

    private bool CanChangeState()
    {
        if (Plan is null || Plan.PlanId == 0) return false;
        if (GameUIStateService.EditMode) return false;
        return Plan.State != Models.PlanState.IMPLEMENTED
            && (UserSessionService.IsAdmin || Plan.Country == UserSessionService.User.Country.Id);
    }

    /// <summary>Closes this sub-panel. Called by PlanDetails when another panel is opened.</summary>
    public void CloseSubPanel()
    {
        _planStateOpen = false;
        StateHasChanged();
    }

    private async Task TogglePlanStatePanel()
    {
        if (!_planStateOpen)
        {
            await OnSubPanelOpening.InvokeAsync();
            // Seed the pending state so the trigger label and highlighted item are correct.
            _planStatePending = Plan?.State;
        }
        _planStateOpen = !_planStateOpen;
        StateHasChanged();
    }
    
    private async Task SetPlanStateAsync()
    {
        if (_planStateSending || _planStatePending is null || GameUIStateService.SelectedPlanId == 0 || GameUIStateService.SelectedPlanId is null)
            return;
        if (_planStatePending.Equals(Plan?.State))
        {
            _planStateOpen = false;
            return;
        }
        _planStateSending = true;
        StateHasChanged();
        try
        {

            var user = UserSessionService.User;
            await GameSessionService.SetPlanStateAsync(
                GameUIStateService.SelectedPlanId.Value,
                _planStatePending.Value,
                new PlanActor(user.Id, user.Name, user.Country.Id));

            _planStateOpen = false;
        }
        catch { /* Server state will correct on next WS update */ }
        finally
        {
            _planStateSending = false;
            StateHasChanged();
        }
    }

    private void OnPlanStatePendingChanged(Models.PlanState newState)
    {
        _planStatePending = newState;
    }
}