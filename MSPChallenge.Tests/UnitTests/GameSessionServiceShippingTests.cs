using System.Text.Json;
using FluentAssertions;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

/// <summary>Tests for shipping safety zones (GameSessionService.Shipping.cs) and the plan ordering they use.</summary>
public class GameSessionServiceShippingTests
{
    private static GameSessionService CreateState(params Plan[] plans)
    {
        var state = new GameSessionService(
            new MspApiClient(null!, null!, new UserSessionService()), new WebSocketService(), new GameUIStateService(null!, null!))
        {
            Countries = new[] { 1, 2, 3, 4 }.Select(id => new Country(id, $"C{id}", "#000000")).ToList()
        };
        state.LayerEntries.Add(new Layer { LayerId = "1", GeoType = "point", TypeDefs = [new("A", "#000000")] });
        var list = (List<Plan>)typeof(GameSessionService)
            .GetField("_plans", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(state)!;
        list.AddRange(plans);
        return state;
    }

    private static Plan ZonePlan(int id, int startDate, PlanState planState, double size, int country = 3) => new(
        PlanId: id, Country: country, StartDate: startDate, State: planState, PolicyTypes: ["shipping"],
        ShippingSafetyZones: [new(3, "1", 0, size)]);

    private static (double Baseline, double Planned) ZoneOfCountry3(
        GameSessionService state, Plan plan, ShippingSafetyZoneDraft? draft = null)
    {
        var zones = state.GetShippingSafetyZones(plan, draft, ["1"]);
        return (zones.Baseline[3]["1"][0], zones.Planned[3]["1"][0]);
    }

    [Fact]
    public void Baseline_ComesFromTheLastFinalisedPlanBeforeByDateThenId()
    {
        var state = CreateState(
            ZonePlan(1, 5, PlanState.IMPLEMENTED, 0.1),
            ZonePlan(2, 10, PlanState.CONSULTATION, 0.2),
            ZonePlan(4, 10, PlanState.APPROVED, 0.4),  // same month, but after plan 3
            ZonePlan(5, 8, PlanState.DESIGN, 0.5),
            ZonePlan(6, 9, PlanState.DELETED, 0.6));

        ZoneOfCountry3(state, new Plan(PlanId: 3, StartDate: 10)).Should().Be((0.2, 0.2));
        // A new plan comes after everything in its month.
        ZoneOfCountry3(state, new Plan(PlanId: 0, StartDate: 10)).Should().Be((0.4, 0.4));
    }

    [Fact]
    public void DraftsAndRemovedLayers_ShapeWhatIsPlannedAndSaved()
    {
        var earlier = ZonePlan(1, 5, PlanState.IMPLEMENTED, 0.3);
        var plan = ZonePlan(2, 10, PlanState.DESIGN, 0.7);
        var state = CreateState(earlier, plan);
        var draft = new ShippingSafetyZoneDraft();

        ZoneOfCountry3(state, plan, draft).Should().Be((0.3, 0.7));
        draft.Set(3, "1", 0, 0);
        draft.Set(4, "1", 0, 0);
        // Zero removes the earlier zone, so it's saved; zero where there was none isn't.
        state.BuildShippingZoneSettings(plan, draft, ["1"])
            .Should().Equal(new PlanShippingSafetyZone(3, "1", 0, 0));

        draft.DiscardLayer("1");
        ZoneOfCountry3(state, plan, draft).Should().Be((0.3, 0.3));
        state.BuildShippingZoneSettings(plan, draft, []).Should().BeEmpty();
    }

    [Fact]
    public void ZoneCountries_AreAllOnlyForPlansOfAdminsAndRegionManagers()
    {
        var state = CreateState();

        state.GetShippingZoneCountries(new Plan(Country: 2)).Select(c => c.Id).Should().Equal(3, 4);
        state.GetShippingZoneCountries(new Plan(Country: 4)).Select(c => c.Id).Should().Equal(4);
    }

    [Fact]
    public void CurrentMap_ShowsOnlyImplementedZones()
    {
        var state = CreateState(
            ZonePlan(1, 5, PlanState.IMPLEMENTED, 0.3),
            ZonePlan(2, 6, PlanState.APPROVED, 0.9));

        using var overlay = JsonDocument.Parse(state.BuildShippingZoneOverlay(null, null));

        overlay.RootElement.GetProperty("layers").GetProperty("1").GetProperty("3:0").GetDouble().Should().Be(3000);
    }

    [Fact]
    public void LayerGeometry_IsCompleteForEveryThreadReadingItAtOnce()
    {
        var state = CreateState();
        state.MapLayerSnapshots.Add(new MapLayerSnapshot
        {
            LayerId = "1",
            VectorGeometriesJson = "[" + string.Join(",", Enumerable.Range(0, 2000)
                .Select(i => $$"""{ "id": {{i}}, "type": "0", "geometry": [[0,0]] }""")) + "]"
        });

        // Server updates arrive on a background thread and drop the cache while the UI reads it.
        for (var round = 0; round < 50; round++)
        {
            state.ClearGeometryCaches();
            Parallel.For(0, 8, _ => state.GetParsedLayerGeometries("1").Count(g => g.Country <= 0).Should().Be(2000));
        }
    }

    [Fact]
    public void LaterPlans_SupersedeGeometryAddedByEarlierOnes()
    {
        static Plan Change(int id, string geometryId, string persistentId) => new(
            PlanId: id, StartDate: 10, State: PlanState.APPROVED,
            Layers: [new($"{id}", "1", "ACTIVE", [new([[id, 0]], geometryId, persistentId)], [])]);
        // Plan 1 adds a feature; plan 2, in the same month, moves it.
        var state = CreateState(Change(1, "100", "100"), Change(2, "200", "100"));

        state.GetProjectedLayerGeometries("1", 10, 3).Select(g => g.FeatureId).Should().Equal("200");
        state.GetProjectedLayerGeometries("1", 10, 2).Select(g => g.FeatureId).Should().Equal("100");
        state.GetFinalizedPlansProjection(10, 3).AddedFeatures.Select(f => f.Id).Should().Equal("200");
    }
}
