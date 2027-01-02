using System.Net;
using System.Text.Json;
using System.Web;
using Bunit;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

public class PlanDetailsSaveTests : BunitContext
{
    /// <summary>Records the batch and fails it, so that saving doesn't wait for WebSocket messages.</summary>
    private sealed class FailingHandler : HttpMessageHandler
    {
        public string? Batch { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Batch = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct))["requests"];
            return new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("{}") };
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }

    private sealed class Production : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "";
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    /// <summary>Returns one newly drawn point per layer, at x = layer id.</summary>
    private sealed class FakeMap : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args) =>
            ValueTask.FromResult((TValue)(object)$$"""
                [ { "featureId": "new_{{args![0]}}", "types": "0,2", "coords": [[{{args[0]}}, 0]] } ]
                """);

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken ct, object?[]? args) =>
            InvokeAsync<TValue>(identifier, args);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task SavePlanAsync_SavesGeometryOfEveryEditedLayerStillInThePlan()
    {
        var http = new FailingHandler();
        var user = new UserSessionService
        {
            GameServerAddress = "http://localhost",
            User = new User(1, "Tester", new Country(3, "C3", "#000000"))
        };
        var apiClient = new MspApiClient(new StubHttpClientFactory(http), new ConfigurationManager(), user);
        var uiState = new GameUIStateService(null!, null!) { SelectedPlanId = 0 };
        Services.AddSingleton(user);
        Services.AddSingleton(apiClient);
        Services.AddSingleton(uiState);
        Services.AddSingleton(new WebSocketService());
        Services.AddSingleton(new GameSessionService(apiClient, new WebSocketService(), uiState));
        Services.AddSingleton<IWebHostEnvironment>(new Production());
        var draft = new ShippingSafetyZoneDraft();
        draft.Set(3, "2", 1, 0.25);
        var save = Render<PlanDetailsSave>(p => p
            .Add(s => s.EditPlanLayerIds, new HashSet<string> { "1", "2" })
            .Add(s => s.EditPolicyTypes, new HashSet<string> { "shipping" })
            .Add(s => s.ShippingDraft, draft));
        save.Instance.SetMapModule(new FakeMap());
        // Layer 5 was edited, then removed from the plan again.
        save.Instance.SetGeometryEdits(new Dictionary<string, HashSet<string>> { ["1"] = [], ["2"] = ["77"], ["5"] = [] });

        await save.InvokeAsync(() => save.Instance.SavePlanAsync());

        var requests = JsonDocument.Parse(http.Batch!).RootElement.EnumerateArray()
            .Select(r => (Endpoint: r.GetProperty("endpoint").GetString(), Data: r.GetProperty("endpoint_data").GetString()!))
            .ToList();
        requests.Where(r => r.Endpoint == "api/Geometry/Post")
            .Select(r => JsonDocument.Parse(r.Data).RootElement.GetProperty("geometry").GetString())
            .Should().Equal("[[1,0]]", "[[2,0]]");
        requests.Where(r => r.Endpoint == "api/Geometry/Data")
            .Select(r => JsonDocument.Parse(r.Data).RootElement.GetProperty("type").GetString())
            .Should().Equal("0,2", "0,2");
        requests.Should().ContainSingle(r => r.Endpoint == "api/Geometry/MarkForDelete")
            .Which.Data.Should().Contain("\"id\":77");
        requests.Should().ContainSingle(r => r.Endpoint == "api/Plan/SetGeneralPolicyData")
            .Which.Data.Should().Contain("shipping");
        requests.Should().ContainSingle(r => r.Endpoint == "api/Plan/SetRestrictionAreas")
            .Which.Data.Should().Contain(
                "\"settings\":[{\"layer_id\":2,\"entity_type_id\":1,\"team_id\":3,\"restriction_size\":0.25}]");
    }
}
