using System.Reflection;
using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class PlanIssuesTests : BunitContext
{
    [Fact]
    public void RestrictionByType_MatchesAnyTypeOfMultiTypeGeometry()
    {
        var user = new UserSessionService { User = new User(1, "Tester", new Country(3, "C3", "#000000")) };
        var uiState = new GameUIStateService(null!, null!) { SelectedPlanId = 7 };
        var apiClient = new MspApiClient(null!, null!, user);
        var state = new GameSessionService(apiClient, new WebSocketService(), uiState);
        Services.AddSingleton(user);
        Services.AddSingleton(uiState);
        Services.AddSingleton(apiClient);
        Services.AddSingleton(state);

        foreach (var id in new[] { "1", "2" })
            state.LayerEntries.Add(new Layer { LayerId = id, DisplayName = $"Layer {id}", GeoType = "polygon" });
        state.MapLayerSnapshots.Add(new MapLayerSnapshot
        {
            LayerId = "2",
            GeoType = "polygon",
            VectorGeometriesJson = """[ { "id": 5, "type": "0,1", "geometry": [[0,0],[10,0],[10,10],[0,10]] } ]"""
        });

        // Both ends of the rule name the second type of their geometry.
        Add(state, "_restrictions", new RestrictionRule("Clash", "ERROR", "1", "3", "2", "1", "INCLUSION"));
        var geometry = new PlanGeometryItem([[2, 2], [4, 2], [4, 4], [2, 4]], Id: "a", TypeIndex: 2, TypeIndices: [2, 3]);
        Add(state, "_plans", new Plan(PlanId: 7, StartDate: 10, Layers: [new("8", "1", "ACTIVE", [geometry], [])]));

        var issues = Render<PlanIssues>();

        issues.Instance.SelectedPlanIssues.Should().ContainSingle().Which.Message.Should().Be("Clash");
    }

    private static void Add<T>(GameSessionService state, string field, T item) =>
        ((List<T>)typeof(GameSessionService)
            .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(state)!).Add(item);
}
