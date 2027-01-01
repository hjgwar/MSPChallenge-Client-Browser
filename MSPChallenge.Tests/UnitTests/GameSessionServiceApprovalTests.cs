using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Web;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

/// <summary>Tests for plan approval requirements, voting and automatic approval (GameSessionService.Approval.cs).</summary>
public class GameSessionServiceApprovalTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        public ConcurrentQueue<(string Path, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Enqueue((request.RequestUri!.AbsolutePath, body));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler);
    }

    private static (GameSessionService State, RecordingHandler Http) CreateState(bool allCountryApproval)
    {
        var http = new RecordingHandler();
        var apiClient = new MspApiClient(
            new StubHttpClientFactory(http),
            new ConfigurationManager(),
            new UserSessionService { GameServerAddress = "http://localhost" });
        var state = new GameSessionService(apiClient, new WebSocketService(), new GameUIStateService(null!, null!))
        {
            Countries = new[] { 1, 2, 3, 4, 5 }.Select(id => new Country(id, $"C{id}", "#000000")).ToList()
        };
        typeof(GameSessionService).GetProperty(nameof(GameSessionService.FishingAllCountryApproval))!
            .SetValue(state, allCountryApproval);
        return (state, http);
    }

    private static Plan FishingPlan(IReadOnlyDictionary<int, int>? votes = null) => new(
        PlanId: 7, Country: 3, PolicyTypes: ["fishing"], Votes: votes,
        FishingEfforts: [new(0, 3, 0.2), new(0, 4, 0.3)]);

    [Theory]
    [InlineData(true, new[] { 4, 5 })]
    [InlineData(false, new[] { 4 })]
    public void GetApprovalRequirements_Fishing_FollowsSettingAndExcludesOwner(bool allCountries, int[] expected)
    {
        var (state, _) = CreateState(allCountries);

        state.GetApprovalRequirements(FishingPlan()).Select(r => r.CountryId).Should().Equal(expected);
    }

    [Fact]
    public void GetApprovalRequirements_IgnoresServerListUnlessItCannotCalculate()
    {
        var (state, _) = CreateState(allCountryApproval: false);
        var votes = new Dictionary<int, int> { [4] = 1, [5] = -1 };
        var plan = FishingPlan(votes);
        var withLayer = plan with { Layers = [new("1", "1", "ACTIVE", [], [])] };

        // No EEZ geometry is loaded, so the map changes of the second plan can't be assessed.
        state.HasAllApprovals(plan).Should().BeTrue();
        state.HasAllApprovals(withLayer).Should().BeFalse();
        state.GetApprovalRequirements(withLayer).Select(r => r.CountryId).Should().Equal(4, 5);

        state.EezPolygons = [Eez(5, 0)];
        state.GetApprovalRequirements(withLayer).Select(r => r.CountryId).Should().Equal(4);
    }

    // Countries 3, 4 and 5 have adjacent 10x10 EEZs, at x = 0, 10 and 20.
    private static EezPolygon Eez(int countryId, double x) =>
        new(countryId, [[x, 0], [x + 10, 0], [x + 10, 10], [x, 10]]);

    private static GameSessionService CreateMapState(params string[] approvalPerType)
    {
        var (state, _) = CreateState(allCountryApproval: false);
        state.EezPolygons = [Eez(3, 0), Eez(4, 10), Eez(5, 20)];
        state.LayerEntries.Add(new Layer
        {
            LayerId = "1",
            GeoType = "line",
            TypeDefs = approvalPerType.Select(a => new TypeDef(a, "#000000", null, a)).ToList()
        });
        return state;
    }

    private static Plan MapPlan(IReadOnlyList<PlanGeometryItem> geometry, params string[] deletedIds) =>
        new(PlanId: 7, Country: 3, StartDate: 10, Layers: [new("8", "1", "ACTIVE", geometry, deletedIds)]);

    private static IEnumerable<int> RequiredCountries(GameSessionService state, Plan plan) =>
        state.GetApprovalRequirements(plan).Select(r => r.CountryId);

    [Fact]
    public void GetApprovalRequirements_EezTypeAnywhere_CountsEveryCrossedEezAndGeometryOwner()
    {
        var state = CreateMapState("NotDependent", "EEZ");
        var crossing = new PlanGeometryItem([[1, 5], [25, 5]], Id: "a", TypeIndex: 0);
        var eezType = new PlanGeometryItem([[2, 2], [3, 3]], Id: "b", TypeIndex: 0, Country: 6, TypeIndices: [0, 1]);

        RequiredCountries(state, MapPlan([crossing])).Should().BeEmpty();
        RequiredCountries(state, MapPlan([crossing, eezType])).Should().Equal(4, 5, 6);
    }

    [Fact]
    public void GetApprovalRequirements_AreaManagerType_RequiresRegionManager()
    {
        var state = CreateMapState("AreaManager");

        RequiredCountries(state, MapPlan([new([[1, 5], [25, 5]], Id: "a")])).Should().Equal(2);
    }

    [Fact]
    public void GetApprovalRequirements_RemovedGeometry_RequiresOwnerEvenWhenAddedByEarlierPlan()
    {
        var state = CreateMapState("NotDependent");
        state.ApplyGameLatest(JsonDocument.Parse("""
        { "plan": [ { "id": 2, "state": "DESIGN", "country": 3, "startdate": 1, "layers": [ { "layerid": "9", "original": "1",
            "geometry": [
                { "id": "50", "persistent": "50", "country": "6", "type": "0", "geometry": [[25, 5], [26, 5]] },
                { "id": "51", "persistent": "51", "type": "0", "geometry": [[9, 5], [15, 5], [16, 5]] } ] } ] } ] }
        """).RootElement);

        // 50 belongs to country 6; 51 has no country, and lies mostly in country 4's EEZ.
        RequiredCountries(state, MapPlan([], "50", "51")).Should().Equal(4, 6);
    }

    [Fact]
    public void GetApprovalRequirements_AllCountriesType_RequiresEveryCountryButTheOwner()
    {
        var state = CreateMapState("AllCountries");

        RequiredCountries(state, MapPlan([new([[1, 5], [2, 5]], Id: "a")])).Should().Equal(4, 5);
    }

    [Fact]
    public void GetApprovalRequirements_EezGeometryInOwnEez_RequiresNoApproval()
    {
        var state = CreateMapState("EEZ");

        RequiredCountries(state, MapPlan([new([[1, 5], [2, 5]], Id: "a", Country: 3)])).Should().BeEmpty();
    }

    [Fact]
    public void GetApprovalRequirements_SeveralLayers_CombinesTheirRequirements()
    {
        var state = CreateMapState("AreaManager");
        state.LayerEntries.Add(new Layer { LayerId = "2", GeoType = "line", TypeDefs = [new("EEZ", "#000000", null, "EEZ")] });
        var plan = MapPlan([new([[1, 5], [2, 5]], Id: "a")]);
        plan = plan with { Layers = [.. plan.Layers, new("9", "2", "ACTIVE", [new([[11, 5], [12, 5]], Id: "b")], [])] };

        RequiredCountries(state, plan).Should().Equal(2, 4);
    }

    [Fact]
    public async Task VoteOnPlanAsync_ApprovesPlanByStateNameOnceEveryRequiredCountryAgreed()
    {
        var (state, http) = CreateState(allCountryApproval: true);
        static JsonElement Update(int secondVote) => JsonDocument.Parse($$"""
        { "plan": [ { "id": 7, "state": "APPROVAL", "country": 3,
            "votes": [ { "country": 4, "vote": 1 }, { "country": 5, "vote": {{secondVote}} } ],
            "policies": [ { "policy_type": "fishing", "fishing": [ { "country_id": 3, "gear_type": 0, "effort_weight": 0.2 } ] } ] } ] }
        """).RootElement;

        state.ApplyGameLatest(Update(-1));
        await state.VoteOnPlanAsync(7, 4, 1, new PlanActor(9, "Tester", 4));

        state.ApplyGameLatest(Update(-1));
        http.Requests.Should().ContainSingle();

        state.ApplyGameLatest(Update(1));

        http.Requests.Select(r => r.Path).Should().HaveCount(3).And.Contain("/0/api/Plan/Lock");
        var batch = HttpUtility.ParseQueryString(http.Requests.Last().Body)["requests"]!;
        var setState = JsonDocument.Parse(batch).RootElement.EnumerateArray()
            .Single(r => r.GetProperty("endpoint").GetString() == "api/Plan/SetState");
        JsonDocument.Parse(setState.GetProperty("endpoint_data").GetString()!).RootElement
            .GetProperty("state").GetString().Should().Be("APPROVED");
    }
}
