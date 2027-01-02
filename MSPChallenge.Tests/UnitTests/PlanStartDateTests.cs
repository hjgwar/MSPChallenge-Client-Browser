using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class PlanStartDateTests : BunitContext
{
    [Fact]
    public void TooEarlyDate_IsMovedToTheEarliestPossibleAndThePlayerIsTold()
    {
        var user = new UserSessionService { User = new User(1, "Tester", new Country(3, "C3", "#000000")) };
        var uiState = new GameUIStateService(null!, null!) { EditMode = true };
        var apiClient = new MspApiClient(null!, null!, user);
        var state = new GameSessionService(apiClient, new WebSocketService(), uiState);
        // October 2021 in a game that started in 2018.
        typeof(GameSessionService).GetProperty(nameof(GameSessionService.GameStartYear))!.SetValue(state, 2018);
        typeof(GameSessionService).GetProperty(nameof(GameSessionService.GameEndYear))!.SetValue(state, 2050);
        typeof(GameSessionService).GetProperty(nameof(GameSessionService.GameCurrentMonth))!.SetValue(state, 45);
        Services.AddSingleton(user);
        Services.AddSingleton(uiState);
        Services.AddSingleton(apiClient);
        Services.AddSingleton(state);
        var reported = new List<(int, int)>();

        var picker = Render<PlanStartDate>(p => p
            .Add(s => s.StartYear, 2021)
            .Add(s => s.StartMonth, 11)
            .Add(s => s.ConstructionTime, 36)
            .Add(s => s.StartDateChanged, date => reported.Add(date)));

        reported.Should().Equal((2024, 10));

        picker.Render(p => p.Add(s => s.StartYear, 2024).Add(s => s.StartMonth, 10));

        picker.Markup.Should().Contain("Start date moved to Oct 2024").And.NotContain("is-invalid");
        reported.Should().ContainSingle();
    }
}
