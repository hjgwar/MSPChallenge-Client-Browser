using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents.PlanPanelComponents;

public partial class PlanPanelApproval
{
    [Parameter] public IReadOnlyList<PlanApprovalRequirement> RequiredApprovals { get; set; } = [];
    [Parameter] public EventCallback OnClose { get; set; }

    private bool _sendingVote = false;
    private HashSet<int> _approvalReasonsExpanded = [];

    private async Task VoteOnPlanAsync(int? planId, int countryId, int vote)
    {
        if (_sendingVote || planId == null || UserSessionService.User?.Country.Id == null) return;
        _sendingVote = true;
        StateHasChanged();
        try
        {
            var user = UserSessionService.User;
            await GameSessionService.VoteOnPlanAsync(planId.Value, countryId, vote,
                new PlanActor(user.Id, user.Name, user.Country.Id));
        }
        catch { /* Server will correct state on next update */ }
        finally
        {
            _sendingVote = false;
            StateHasChanged();
        }
    }

    private void ToggleApprovalReasonExpanded(int countryId)
    {
        if (!_approvalReasonsExpanded.Remove(countryId))
            _approvalReasonsExpanded.Add(countryId);
    }
}