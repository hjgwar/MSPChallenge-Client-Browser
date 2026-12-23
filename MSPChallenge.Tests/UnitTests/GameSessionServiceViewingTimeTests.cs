using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class GameSessionServiceViewingTimeTests
{
    // No-op HTTP stack so MspApiClient.LogOff() (called by ResetAsync) never hits the network.
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHttpMessageHandler());
    }

    private GameSessionService CreateTestState()
    {
        var ws = new WebSocketService();
        var apiClient = new MspApiClient(
            new StubHttpClientFactory(),
            new ConfigurationManager(),
            new UserSessionService { GameServerAddress = "http://localhost" });
        return new GameSessionService(apiClient, ws, new GameUIStateService(null!, null!));
    }

    [Fact]
    public void GetViewingTimeProjection_IncludesOnlyPlansImplementedByThatMonth()
    {
        var state = CreateTestState();
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "plan": [
                {
                    "id": 1, "name": "Early plan", "state": "IMPLEMENTED", "startdate": 5,
                    "layers": [ { "layerid": "layer_1", "original": "layer_1", "state": "ACTIVE",
                        "geometry": [ { "id": "geoA", "persistent": "geoA", "type": "1", "geometry": [[1,1],[2,2]] } ] } ]
                },
                {
                    "id": 2, "name": "Late plan", "state": "IMPLEMENTED", "startdate": 15,
                    "layers": [ { "layerid": "layer_1", "original": "layer_1", "state": "ACTIVE",
                        "geometry": [ { "id": "geoB", "persistent": "geoB", "type": "1", "geometry": [[3,3],[4,4]] } ] } ]
                }
            ]
        }
        """).RootElement);

        var projection = state.GetViewingTimeProjection(10);

        projection.AddedFeatures.Select(f => f.Id).Should().BeEquivalentTo(["geoA"]);
    }

    [Fact]
    public void GetViewingTimeProjection_IncludesPlanStartingExactlyOnViewingMonth()
    {
        var state = CreateTestState();
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "plan": [
                {
                    "id": 1, "name": "Same month plan", "state": "IMPLEMENTED", "startdate": 10,
                    "layers": [ { "layerid": "layer_1", "original": "layer_1", "state": "ACTIVE",
                        "geometry": [ { "id": "geoA", "persistent": "geoA", "type": "1", "geometry": [[1,1],[2,2]] } ] } ]
                }
            ]
        }
        """).RootElement);

        var projection = state.GetViewingTimeProjection(10);

        projection.AddedFeatures.Select(f => f.Id).Should().BeEquivalentTo(["geoA"]);
    }

    [Fact]
    public void GetViewingTimeProjection_ExcludesApprovedButNotYetImplementedPlans()
    {
        // Unlike GetFinalizedPlansProjection (which counts any "finalised" state — CONSULTATION/
        // APPROVAL/APPROVED/IMPLEMENTED), the viewing-time picker must only show what has actually
        // already happened: an APPROVED-but-not-yet-IMPLEMENTED plan hasn't impacted the world
        // yet, regardless of its start date.
        var state = CreateTestState();
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "plan": [
                {
                    "id": 1, "name": "Approved plan", "state": "APPROVED", "startdate": 5,
                    "layers": [ { "layerid": "layer_1", "original": "layer_1", "state": "ACTIVE",
                        "geometry": [ { "id": "geoA", "persistent": "geoA", "type": "1", "geometry": [[1,1],[2,2]] } ] } ]
                }
            ]
        }
        """).RootElement);

        var projection = state.GetViewingTimeProjection(10);

        projection.AddedFeatures.Should().BeEmpty();
    }
}
