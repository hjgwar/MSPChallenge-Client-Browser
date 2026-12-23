using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

public partial class PlanPolicies : GameComponentBase
{
    [Parameter] public Plan? Plan { get; set; }
    [Parameter] public bool EditSaving { get; set; }
    [Parameter] public HashSet<string> EditPolicyTypes { get; set; } = [];
    [Parameter] public EventCallback<HashSet<string>> EditPolicyTypesChanged { get; set; }
    [Parameter] public EventCallback OnSubPanelOpening { get; set; }

    private Plan _detailPlan => Plan ?? new Plan();

    private HashSet<string> _editPolicyTypes => EditPolicyTypes;
    private bool _policyPickerOpen = false;

    /// <summary>Currently active policy's type, if its (not yet implemented) tool panel is open.
    /// Mirrors PlanLayers' _geometryToolLayerId so a future PlanPanelPolicyTool component can
    /// slot in using the same state/open/close pattern as the geometry tool.</summary>
    private string? _policyToolPolicyType;

    /// <summary>Closes this sub-panel. Called by PlanDetails when another panel is opened.</summary>
    public void CloseSubPanel()
    {
        _policyPickerOpen = false;
        _policyToolPolicyType = null;
        StateHasChanged();
    }

    private async Task TogglePolicyPicker()
    {
        if (!_policyPickerOpen)
            await OnSubPanelOpening.InvokeAsync();
        _policyPickerOpen = !_policyPickerOpen;
        if (_policyPickerOpen)
            _policyToolPolicyType = null;
        StateHasChanged();
    }

    /// <summary>Opens the (not yet implemented) policy tool panel for the given policy type.</summary>
    private async Task OpenPolicyToolAsync(string policyType)
    {
        if (_policyToolPolicyType == policyType)
        {
            _policyToolPolicyType = null;
            StateHasChanged();
            return;
        }
        // Opening the policy tool: close all other sub-panels in PlanDetails first.
        await OnSubPanelOpening.InvokeAsync();
        _policyPickerOpen = false;
        _policyToolPolicyType = policyType;
        StateHasChanged();
    }

    private async Task OnTogglePolicyType(string policyType)
    {
        if (!_editPolicyTypes.Remove(policyType))
            _editPolicyTypes.Add(policyType);
        
        if (EditPolicyTypesChanged.HasDelegate)
            await EditPolicyTypesChanged.InvokeAsync(_editPolicyTypes);
        
        StateHasChanged();
    }
}