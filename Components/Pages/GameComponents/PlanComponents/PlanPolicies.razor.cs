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
    /// <summary>Owned by PlanDetails so it can be saved; kept until leaving Edit Mode or switching plans.</summary>
    [Parameter] public FishingEffortDraft FishingDraft { get; set; } = new();
    [Parameter] public ShippingSafetyZoneDraft ShippingDraft { get; set; } = new();
    [Parameter] public EventCallback OnShippingDraftChanged { get; set; }
    [Parameter] public HashSet<string> EditPlanLayerIds { get; set; } = [];
    [Parameter] public int EditStartDate { get; set; }

    private Plan _detailPlan => Plan ?? new Plan();

    // While editing, policy baselines follow the start date being chosen.
    private Plan _datedPlan => GameUIStateService.EditMode
        ? _detailPlan with { StartDate = EditStartDate }
        : _detailPlan;

    private HashSet<string> _editPolicyTypes => EditPolicyTypes;
    private bool _policyPickerOpen = false;

    /// <summary>Currently active policy's type, if its tool panel is open.</summary>
    private string? _policyToolPolicyType;

    private int? _lastPlanId;
    private bool _wasEditing;

    protected override void OnParametersSet()
    {
        var currentPlanId = Plan?.PlanId;
        var isEditing = GameUIStateService.EditMode;
        if (currentPlanId != _lastPlanId || (_wasEditing && !isEditing))
        {
            FishingDraft.Clear();
            ShippingDraft.Clear();
            _policyToolPolicyType = null;
            _policyPickerOpen = false;
        }
        _lastPlanId = currentPlanId;
        _wasEditing = isEditing;

        if (isEditing)
        {
            // Zones belong to the plan's layers, so removing a layer drops them, as in Unity.
            var removed = ShippingDraft.Changes.Values.SelectMany(layers => layers.Keys)
                .Concat(_detailPlan.Layers.Select(l => l.OriginalLayerId))
                .Where(id => !EditPlanLayerIds.Contains(id))
                .Distinct()
                .ToList();
            foreach (var layerId in removed)
                ShippingDraft.DiscardLayer(layerId);
        }
    }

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
        {
            _editPolicyTypes.Add(policyType);
        }
        else if (policyType == "fishing")
        {
            FishingDraft.Discard();
            if (_policyToolPolicyType == "fishing")
                _policyToolPolicyType = null;
        }
        else if (policyType == "shipping")
        {
            ShippingDraft.Discard();
            if (_policyToolPolicyType == "shipping")
                _policyToolPolicyType = null;
        }
        
        if (EditPolicyTypesChanged.HasDelegate)
            await EditPolicyTypesChanged.InvokeAsync(_editPolicyTypes);
        
        StateHasChanged();
    }
}