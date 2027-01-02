using System.Text.Json;
using Bunit;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Components.Pages.GameComponents;
using MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class PlanLayersSelectionTests : BunitContext
{
    /// <summary>Holds the types of two selected features, as the map would.</summary>
    private sealed class FakeMap : IJSObjectReference
    {
        public Dictionary<string, string> Types { get; } = new() { ["a"] = "0", ["b"] = "1" };

        public string Selection => JsonSerializer.Serialize(
            Types.Select(t => new { featureId = t.Key, types = t.Value, coords = Array.Empty<double[]>() }));

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
        {
            if (identifier == "setFeatureType")
                Types[(string)args![0]!] = (string)args[1]!;
            return ValueTask.FromResult(identifier == "getGeometrySelection"
                ? JsonSerializer.Deserialize<TValue>(Selection, JsonSerializerOptions.Web)!
                : default!);
        }

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken ct, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task TypeChange_AppliesToEverySelectedFeature_AndUndoesAsOneStep()
    {
        var user = new UserSessionService { User = new User(1, "Tester", new Country(3, "C3", "#000000")) };
        var uiState = new GameUIStateService(null!, null!);
        var apiClient = new MspApiClient(null!, null!, user);
        Services.AddSingleton(user);
        Services.AddSingleton(apiClient);
        Services.AddSingleton(uiState);
        Services.AddSingleton(new GameSessionService(apiClient, new WebSocketService(), uiState));
        var map = new FakeMap();
        var layers = Render<PlanLayers>(p => p.Add(l => l.Map, new MapViewPort { MapJSModule = map }));
        var tool = layers.Instance;

        await layers.InvokeAsync(() => tool.OnGeometrySelected(map.Selection));
        tool.GeometrySelectionCount.Should().Be(2);
        tool.GeometryToolShownTypes.Should().BeEmpty("the selected types differ");

        // As in Unity, a box checked on a mixed selection gives everything exactly that type.
        await layers.InvokeAsync(() => tool.ToggleGeometryTypeAsync(2));
        map.Types.Values.Should().Equal("2", "2");

        await layers.InvokeAsync(() => tool.ToggleGeometryTypeAsync(0));
        map.Types.Values.Should().Equal("0,2", "0,2");

        await layers.InvokeAsync(() => tool.UndoDrawingActionAsync());
        await layers.InvokeAsync(() => tool.UndoDrawingActionAsync());
        map.Types.Values.Should().Equal("0", "1");
        tool._drawingUndoStack.Should().BeEmpty();
    }
}
