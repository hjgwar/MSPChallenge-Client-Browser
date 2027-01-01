using FluentAssertions;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils.PlanCalculations;
using Xunit;
using PlanState = MSPChallenge_Client_Browser.Models.PlanState;

namespace MSPChallenge.Tests.UnitTests;

/// <summary>Tests for which states a plan can be moved to (PlanStates.GetAvailablePlanStates).</summary>
public class PlanStateTransitionTests
{
    [Theory]
    [InlineData(PlanState.DESIGN)]
    [InlineData(PlanState.CONSULTATION)]
    [InlineData(PlanState.APPROVAL)]
    public void GetAvailablePlanStates_OpenPlan_OffersApprovedOnlyWhenNoApprovalIsRequired(PlanState current)
    {
        PlanStates.GetAvailablePlanStates(current, requiresApproval: false, hasErrors: false)
            .Should().Equal(PlanState.DESIGN, PlanState.CONSULTATION, PlanState.APPROVED, PlanState.DELETED);
        PlanStates.GetAvailablePlanStates(current, requiresApproval: true, hasErrors: false)
            .Should().Equal(PlanState.DESIGN, PlanState.CONSULTATION, PlanState.APPROVAL, PlanState.DELETED);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public void GetAvailablePlanStates_InApproval_OffersApprovedOnlyWithAllApprovals(bool allApproved, bool offered)
    {
        PlanStates.GetAvailablePlanStates(PlanState.APPROVAL, requiresApproval: true, hasErrors: false, allApproved)
            .Contains(PlanState.APPROVED).Should().Be(offered);
    }

    [Fact]
    public void GetAvailablePlanStates_PlanWithErrors_CanOnlyBeDesignOrArchived()
    {
        PlanStates.GetAvailablePlanStates(PlanState.CONSULTATION, requiresApproval: false, hasErrors: true)
            .Should().Equal(PlanState.DESIGN, PlanState.DELETED);
    }

    [Fact]
    public void GetAvailablePlanStates_Approved_CanOnlyBeReopenedOrArchived()
    {
        PlanStates.GetAvailablePlanStates(PlanState.APPROVED, requiresApproval: true, hasErrors: true)
            .Should().Equal(PlanState.DESIGN, PlanState.APPROVED, PlanState.DELETED);
    }

    [Fact]
    public void GetAvailablePlanStates_ImplementedOrArchived_IsLimited()
    {
        PlanStates.GetAvailablePlanStates(PlanState.IMPLEMENTED, requiresApproval: false, hasErrors: false)
            .Should().BeEmpty();
        PlanStates.GetAvailablePlanStates(PlanState.DELETED, requiresApproval: false, hasErrors: false)
            .Should().Equal(PlanState.DESIGN);
    }
}
