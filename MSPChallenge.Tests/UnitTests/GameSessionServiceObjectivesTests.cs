using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class GameSessionServiceObjectivesTests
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
    public void ApplyGameLatest_AddsObjective_FromObjectivesArray()
    {
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "objectives": [
                { "objective_id": "34", "country_id": "7", "title": "test objective",
                  "description": "hello", "deadline": "288", "active": "1", "complete": "0" }
            ]
        }
        """).RootElement);

        state.Objectives.Should().ContainSingle();
        var objective = state.Objectives.Single();
        objective.ObjectiveId.Should().Be(34);
        objective.CountryId.Should().Be(7);
        objective.Title.Should().Be("test objective");
        objective.Description.Should().Be("hello");
        objective.Deadline.Should().Be(288);
        objective.Complete.Should().BeFalse();
    }

    [Fact]
    public void ApplyGameLatest_IsAppendOnlyDelta_AcrossMultipleMessages()
    {
        // Unlike the full-snapshot "plan" array, "objectives" only ever sends new/changed
        // entries — an objective added in an earlier message must still be present after a
        // later message that doesn't mention it at all.
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse("""
        { "objectives": [ { "objective_id": "1", "country_id": "7", "title": "First",
            "description": "", "deadline": "10", "active": "1", "complete": "0" } ] }
        """).RootElement);

        state.ApplyGameLatest(JsonDocument.Parse("""
        { "objectives": [ { "objective_id": "2", "country_id": "8", "title": "Second",
            "description": "", "deadline": "20", "active": "1", "complete": "0" } ] }
        """).RootElement);

        state.Objectives.Select(o => o.ObjectiveId).Should().BeEquivalentTo([1, 2]);
    }

    [Fact]
    public void ApplyGameLatest_UpsertsByObjectiveId_WhenSameIdSeenAgain()
    {
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse("""
        { "objectives": [ { "objective_id": "5", "country_id": "7", "title": "Original",
            "description": "", "deadline": "10", "active": "1", "complete": "0" } ] }
        """).RootElement);

        state.ApplyGameLatest(JsonDocument.Parse("""
        { "objectives": [ { "objective_id": "5", "country_id": "7", "title": "Original",
            "description": "", "deadline": "10", "active": "1", "complete": "1" } ] }
        """).RootElement);

        state.Objectives.Should().ContainSingle();
        state.Objectives.Single().Complete.Should().BeTrue();
    }

    [Fact]
    public void ApplyGameLatest_RemovesObjective_WhenActiveIsZero()
    {
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse("""
        { "objectives": [ { "objective_id": "9", "country_id": "7", "title": "To delete",
            "description": "", "deadline": "10", "active": "1", "complete": "0" } ] }
        """).RootElement);
        state.Objectives.Should().ContainSingle();

        state.ApplyGameLatest(JsonDocument.Parse("""
        { "objectives": [ { "objective_id": "9", "country_id": "7", "title": "To delete",
            "description": "", "deadline": "10", "active": "0", "complete": "0" } ] }
        """).RootElement);

        state.Objectives.Should().BeEmpty();
    }

    [Fact]
    public async Task ResetAsync_ClearsObjectives()
    {
        var state = CreateTestState();
        state.ApplyGameLatest(JsonDocument.Parse("""
        { "objectives": [ { "objective_id": "1", "country_id": "7", "title": "First",
            "description": "", "deadline": "10", "active": "1", "complete": "0" } ] }
        """).RootElement);

        await state.ResetAsync();

        state.Objectives.Should().BeEmpty();
    }
}
