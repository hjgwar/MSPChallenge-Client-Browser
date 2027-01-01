using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents.PlanPanelComponents;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class PlanPanelShippingSafetyZonesTests : BunitContext
{
    [Fact]
    public void Slider_SetsTheZoneOfItsOwnTypeAndCountry_ForLayersNotSavedYet()
    {
        var user = new UserSessionService { User = new User(1, "Tester", new Country(1, "Admin", "#000000")) };
        var uiState = new GameUIStateService(null!, null!) { EditMode = true };
        var apiClient = new MspApiClient(null!, null!, user);
        var state = new GameSessionService(apiClient, new WebSocketService(), uiState)
        {
            Countries = [new(1, "Admin", "#000000"), new(3, "C3", "#000000"), new(4, "C4", "#000000")]
        };
        state.LayerEntries.Add(new Layer
        {
            LayerId = "1", DisplayName = "Wind Farms", GeoType = "polygon", TypeDefs = [new("A", "#000000"), new("B", "#000000")]
        });
        Services.AddSingleton(user);
        Services.AddSingleton(uiState);
        Services.AddSingleton(apiClient);
        Services.AddSingleton(state);
        var draft = new ShippingSafetyZoneDraft();

        var panel = Render<PlanPanelShippingSafetyZones>(p => p
            .Add(s => s.Plan, new Plan(Country: 1))
            .Add(s => s.EditPlanLayerIds, new[] { "1" })
            .Add(s => s.Draft, draft));

        // Two types for two countries; the third slider is type B's for country 3.
        var sliders = panel.FindAll("input[type=range]");
        sliders.Should().HaveCount(4);
        sliders[2].Input("2.5");

        draft.Changes.Should().ContainSingle().Which.Key.Should().Be(3);
        draft.Changes[3]["1"].Should().Equal(new Dictionary<int, double> { [1] = 0.25 });
    }
}
