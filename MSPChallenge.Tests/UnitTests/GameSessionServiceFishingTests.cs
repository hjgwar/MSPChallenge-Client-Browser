using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

/// <summary>Tests for fishing effort values accumulated from plans (GameSessionService.Fishing.cs).</summary>
public class GameSessionServiceFishingTests
{
    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }

    private static GameSessionService CreateState()
    {
        var apiClient = new MspApiClient(
            new StubHttpClientFactory(),
            new ConfigurationManager(),
            new UserSessionService { GameServerAddress = "http://localhost" });
        var state = new GameSessionService(apiClient, new WebSocketService(), new GameUIStateService(null!, null!));

        // FishingFleets has a private setter: it is normally filled from Game/PolicySimSettings.
        typeof(GameSessionService).GetProperty(nameof(GameSessionService.FishingFleets))!.SetValue(state,
            new List<FishingFleetInfo>
            {
                new(0, "Trawl", -1, [3, 4])
            });

        // Ids are deliberately not in start date order.
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "plan": [
                { "id": 5, "state": "IMPLEMENTED", "startdate": -1, "policies": [ { "policy_type": "fishing", "fishing": [
                    { "country_id": 3, "gear_type": 0, "effort_weight": 0.3 },
                    { "country_id": "4", "gear_type": "0", "effort_weight": "0.2" } ] } ] },
                { "id": 2, "state": "DESIGN", "startdate": 10, "policies": [ { "policy_type": "fishing", "fishing": [
                    { "country_id": 3, "gear_type": 0, "effort_weight": 0.9 } ] } ] },
                { "id": 3, "state": "DELETED", "startdate": 1, "policies": [ { "policy_type": "fishing", "fishing": [
                    { "country_id": 4, "gear_type": 0, "effort_weight": 0.7 } ] } ] }
            ]
        }
        """).RootElement);

        return state;
    }

    [Fact]
    public void GetFishingEfforts_BaselineComesFromEarlierPlans_PlannedAddsOwnValuesCappedAt100Percent()
    {
        var state = CreateState();

        var efforts = state.GetFishingEfforts(state.Plans.Single(p => p.PlanId == 2));

        efforts.Baseline[0].Should().Equal(new Dictionary<int, double> { [3] = 0.3, [4] = 0.2 });
        efforts.Planned[0][3].Should().BeApproximately(0.9 / 1.1, 1e-9);
        efforts.Planned[0][4].Should().BeApproximately(0.2 / 1.1, 1e-9);
    }

    [Fact]
    public void BuildFishingValues_EditedGear_SendsOnlyValuesDifferingFromBaseline()
    {
        var state = CreateState();
        var draft = new FishingEffortDraft();
        draft.Changes[0] = new Dictionary<int, double> { [3] = 0.3, [4] = 0.6 };

        var values = state.BuildFishingValues(state.Plans.Single(p => p.PlanId == 2), draft);

        values.Should().Equal(new PlanFishingEffort(0, 4, 0.6));
    }

    [Fact]
    public void BuildFishingValues_UneditedGear_KeepsSavedValuesUnlessPolicyWasRemoved()
    {
        var state = CreateState();
        var plan = state.Plans.Single(p => p.PlanId == 2);
        var draft = new FishingEffortDraft();

        state.BuildFishingValues(plan, draft).Should().Equal(new PlanFishingEffort(0, 3, 0.9));

        draft.Discard();
        state.BuildFishingValues(plan, draft).Should().BeEmpty();
    }

    [Fact]
    public void GetFishingEfforts_UnsavedPlan_IncludesPlansStartingInTheSameMonth()
    {
        var state = CreateState();

        var efforts = state.GetFishingEfforts(new Plan(StartDate: 10));

        efforts.Baseline[0][3].Should().Be(0.9);
    }
}
