using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

/// <summary>
/// Tests for the client-computed "layer metric" KPI categories (GameSessionService.LayerMetrics.cs):
/// classifying layers into the Energy/Shipping/Ecology/Other tabs, and deriving per-month point
/// count / line length (km) / polygon area (km²) totals from implemented plans' own geometry.
/// </summary>
public class GameSessionServiceLayerMetricsTests
{
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
    }

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHttpMessageHandler());
    }

    private static GameSessionService CreateTestState()
    {
        var ws = new WebSocketService();
        var apiClient = new MspApiClient(
            new StubHttpClientFactory(),
            new ConfigurationManager(),
            new UserSessionService { GameServerAddress = "http://localhost" });
        return new GameSessionService(apiClient, ws, new GameUIStateService(null!, null!));
    }

    private static Layer MakeLayer(
        string id, string geoType, string category = "", string subcategory = "", bool green = false,
        string color = "#123456", bool editable = true) => new()
    {
        LayerId = id,
        LayerName = id,
        DisplayName = id,
        GeoType = geoType,
        Category = category,
        Subcategory = subcategory,
        IsGreenEnergy = green,
        Editable = editable,
        TypeDefs = [new TypeDef("Type A", color)],
    };

    // Triggers ApplyGameLatest with an otherwise-empty payload, which is enough to run
    // RecomputeLayerMetricsIfNeeded (and therefore EnsureLayerMetricCategories) without needing any plan data.
    private static void TriggerRecompute(GameSessionService state) =>
        state.ApplyGameLatest(JsonDocument.Parse("{}").RootElement);

    [Fact]
    public void EnsureLayerMetricCategories_AssignsBySubcategoryAndCategory()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("energy_pts", "point", subcategory: "energy"));
        state.LayerEntries.Add(MakeLayer("shipping_lines", "line", subcategory: "shipping"));
        state.LayerEntries.Add(MakeLayer("ecology_polys", "polygon", category: "ecology"));

        TriggerRecompute(state);

        state.EnergyKpiCategories.Should().Contain(c => c.Definition.CategoryName == "layer_metrics_energy_point");
        state.ShippingKpiCategories.Should().Contain(c => c.Definition.CategoryName == "layer_metrics_shipping_line");
        state.EcologyKpiCategories.Should().Contain(c => c.Definition.CategoryName == "layer_metrics_ecology_polygon");
    }

    [Fact]
    public void EnsureLayerMetricCategories_GreenLayerGoesToEnergyRegardlessOfItsOwnSubcategory()
    {
        var state = CreateTestState();
        // Subcategory is "cables_&_pipelines" (would otherwise fall through to Other) but green=1.
        state.LayerEntries.Add(MakeLayer("green_cable", "line", subcategory: "cables_&_pipelines", green: true));

        TriggerRecompute(state);

        state.EnergyKpiCategories.Should().Contain(c => c.Definition.CategoryName == "layer_metrics_energy_line");
        state.OtherKpiCategories.Should().NotContain(c => c.Definition.CategoryName == "layer_metrics_other_line");
    }

    [Fact]
    public void EnsureLayerMetricCategories_UnmatchedCategoryFallsThroughToOther()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("misc_poly", "polygon", category: "activities", subcategory: "fishing"));

        TriggerRecompute(state);

        state.OtherKpiCategories.Should().Contain(c => c.Definition.CategoryName == "layer_metrics_other_polygon");
    }

    [Fact]
    public void EnsureLayerMetricCategories_IgnoresRasterLayers()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("some_raster", "raster", subcategory: "energy"));

        TriggerRecompute(state);

        state.EnergyKpiCategories.Should().BeEmpty();
    }

    [Fact]
    public void EnsureLayerMetricCategories_IgnoresNonEditableLayers()
    {
        var state = CreateTestState();
        // Players can never add this layer to a plan, so its stats have no "built through plans" story.
        state.LayerEntries.Add(MakeLayer("readonly_layer", "point", subcategory: "energy", editable: false));

        TriggerRecompute(state);

        state.EnergyKpiCategories.Should().BeEmpty();
    }

    [Fact]
    public void EnsureLayerMetricCategories_DoesNotRegisterEmptyTabGeotypeCombinations()
    {
        var state = CreateTestState();
        // Only a single energy point layer — every other (tab, geotype) combination has zero
        // qualifying layers and must not create an empty widget.
        state.LayerEntries.Add(MakeLayer("energy_pts", "point", subcategory: "energy"));

        TriggerRecompute(state);

        state.ShippingKpiCategories.Should().BeEmpty();
        state.EcologyKpiCategories.Should().BeEmpty();
        // Only the point layer-metric category, not line/polygon (the 3 "real" Energy Output/
        // Production/Wasted categories are also created, since registering any Energy layer-metric
        // category guarantees those exist — see EnsureLayerMetricCategories).
        state.EnergyKpiCategories.Where(c => c.Definition.CategoryName.StartsWith("layer_metrics_"))
            .Should().ContainSingle();
        state.OtherKpiCategories.Should().NotContain(c => c.Definition.CategoryName.StartsWith("layer_metrics_"));
    }

    [Fact]
    public void EnsureLayerMetricCategories_UsesLayersOwnLegendColourForEachSeries()
    {
        var state = CreateTestState();
        var layer = MakeLayer("energy_pts", "point", subcategory: "energy", color: "#ab00cd");
        state.LayerEntries.Add(layer);

        TriggerRecompute(state);

        var category = state.EnergyKpiCategories.Single(c => c.Definition.CategoryName == "layer_metrics_energy_point");
        category.Values.Single().Definition.ValueColor.Should().Be("#ab00cd");
    }

    private static string PlanJson(int planId, int startDate, string layerId, params (string Id, string Persistent, double[][] Coords)[] geometry) =>
        PlanJson(planId, startDate, layerId, country: 1, geometry);

    private static string PlanJson(int planId, int startDate, string layerId, int country, params (string Id, string Persistent, double[][] Coords)[] geometry)
    {
        var geometryJson = string.Join(",", geometry.Select(g =>
            $$"""{ "id": "{{g.Id}}", "persistent": "{{g.Persistent}}", "geometry": [{{string.Join(",", g.Coords.Select(c => $"[{c[0]},{c[1]}]"))}}], "type": "0" }"""));

        return $$"""
        {
            "id": {{planId}}, "name": "Plan {{planId}}", "state": "IMPLEMENTED", "country": {{country}}, "startdate": {{startDate}},
            "layers": [ { "layerid": "{{layerId}}", "original": "{{layerId}}", "state": "ACTIVE", "geometry": [ {{geometryJson}} ] } ]
        }
        """;
    }

    private static void ApplyPlansAndAdvanceClock(GameSessionService state, int currentMonth, params string[] plans) =>
        state.ApplyGameLatest(JsonDocument.Parse(
            $$"""{ "plan": [ {{string.Join(",", plans)}} ], "game_current_month": {{currentMonth}} }""").RootElement);

    [Fact]
    public void LayerMetric_PointLayer_CountsFeaturesAndForwardFillsToCurrentMonth()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("ports", "point", subcategory: "shipping"));

        ApplyPlansAndAdvanceClock(state, currentMonth: 5,
            PlanJson(1, startDate: 0, "ports", ("p1", "p1", [[0, 0]])),
            PlanJson(2, startDate: 3, "ports", ("p2", "p2", [[10, 10]])));

        var category = state.ShippingKpiCategories.Single(c => c.Definition.CategoryName == "layer_metrics_shipping_point");
        var value = category.Values.Single(v => v.Definition.ValueName == "ports");

        value.GetValue(0, -1).Should().Be(1);
        value.GetValue(2, -1).Should().Be(1);
        value.GetValue(3, -1).Should().Be(2);
        value.GetValue(5, -1).Should().Be(2); // forward-filled to the current month
    }

    [Fact]
    public void LayerMetric_LineLayer_SumsLengthInKilometres()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));

        // A single 1000m segment (0,0)->(0,1000) = 1km.
        ApplyPlansAndAdvanceClock(state, currentMonth: 1,
            PlanJson(1, startDate: 0, "cables", ("c1", "c1", [[0, 0], [0, 1000]])));

        var category = state.EnergyKpiCategories.Single(c => c.Definition.CategoryName == "layer_metrics_energy_line");
        category.Values.Single().GetValue(0, -1).Should().Be(1.0);
    }

    [Fact]
    public void LayerMetric_PolygonLayer_SumsAreaInSquareKilometres()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("wind_farms", "polygon", subcategory: "energy"));

        // A 1000m x 1000m square = 1,000,000 m² = 1 km².
        ApplyPlansAndAdvanceClock(state, currentMonth: 1,
            PlanJson(1, startDate: 0, "wind_farms",
                ("w1", "w1", [[0, 0], [1000, 0], [1000, 1000], [0, 1000]])));

        var category = state.EnergyKpiCategories.Single(c => c.Definition.CategoryName == "layer_metrics_energy_polygon");
        category.Values.Single().GetValue(0, -1).Should().Be(1.0);
    }

    [Fact]
    public void LayerMetric_LaterPlanModifyingAPersistentId_ReplacesRatherThanAdds()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));

        // Plan 1 adds a 1km cable (persistent "p1"). Plan 2 (month 2) redraws the same persistent
        // feature as a 3km cable — the old 1km contribution must disappear, not stack to 4km.
        ApplyPlansAndAdvanceClock(state, currentMonth: 4,
            PlanJson(1, startDate: 0, "cables", ("p1", "p1", [[0, 0], [0, 1000]])),
            PlanJson(2, startDate: 2, "cables", ("p1-v2", "p1", [[0, 0], [0, 3000]])));

        var value = state.EnergyKpiCategories
            .Single(c => c.Definition.CategoryName == "layer_metrics_energy_line")
            .Values.Single();

        value.GetValue(0, -1).Should().Be(1.0);
        value.GetValue(1, -1).Should().Be(1.0);
        value.GetValue(2, -1).Should().Be(3.0);
        value.GetValue(4, -1).Should().Be(3.0);
    }

    [Fact]
    public void LayerMetric_AdminSeededStartingPlan_IsIncludedInTheTotal()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("wind_farms", "polygon", subcategory: "energy"));

        // StartDate -1 marks an Admin-seeded starting plan; unlike plan markers, layer metrics must
        // count its geometry as real baseline infrastructure already present at session start.
        ApplyPlansAndAdvanceClock(state, currentMonth: 0,
            PlanJson(1, startDate: -1, "wind_farms", ("w1", "w1", [[0, 0], [1000, 0], [1000, 1000], [0, 1000]])));

        var category = state.EnergyKpiCategories.Single(c => c.Definition.CategoryName == "layer_metrics_energy_polygon");
        category.Values.Single().GetValue(0, -1).Should().Be(1.0);
    }

    private static MapLayerSnapshot MakeBaselineSnapshot(
        string layerId, string geoType, params (string Id, double[][] Coords)[] features)
    {
        var json = "[" + string.Join(",", features.Select(f =>
            $$"""{ "id": "{{f.Id}}", "type": 0, "geometry": [{{string.Join(",", f.Coords.Select(c => $"[{c[0]},{c[1]}]"))}}] }"""))
            + "]";
        return new MapLayerSnapshot { LayerId = layerId, GeoType = geoType, VectorGeometriesJson = json };
    }

    [Fact]
    public void LayerMetric_BaselineGeometry_CountsFromMonthZeroEvenWithoutAnyPlan()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("ports", "point", subcategory: "shipping"));
        state.MapLayerSnapshots.Add(MakeBaselineSnapshot("ports", "point", ("b1", [[0, 0]]), ("b2", [[1, 1]])));

        TriggerRecompute(state);

        var category = state.ShippingKpiCategories.Single(c => c.Definition.CategoryName == "layer_metrics_shipping_point");
        category.Values.Single().GetValue(0, -1).Should().Be(2);
    }

    [Fact]
    public void LayerMetric_BaselineGeometry_CombinesWithLaterPlanAdditions()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));
        // Baseline: a 1km cable already present at session start.
        state.MapLayerSnapshots.Add(MakeBaselineSnapshot("cables", "line", ("b1", [[0, 0], [0, 1000]])));

        // Plan adds a further 2km cable from month 2.
        ApplyPlansAndAdvanceClock(state, currentMonth: 3,
            PlanJson(1, startDate: 2, "cables", ("p1", "p1", [[0, 0], [0, 2000]])));

        var value = state.EnergyKpiCategories
            .Single(c => c.Definition.CategoryName == "layer_metrics_energy_line")
            .Values.Single();

        value.GetValue(0, -1).Should().Be(1.0); // baseline only
        value.GetValue(1, -1).Should().Be(1.0);
        value.GetValue(2, -1).Should().Be(3.0); // baseline + plan addition
        value.GetValue(3, -1).Should().Be(3.0);
    }

    [Fact]
    public void LayerMetric_PlanDeletingABaselineFeature_RemovesItFromTheTotal()
    {
        var state = CreateTestState();
        state.LayerEntries.Add(MakeLayer("ports", "point", subcategory: "shipping"));
        state.MapLayerSnapshots.Add(MakeBaselineSnapshot("ports", "point", ("b1", [[0, 0]]), ("b2", [[1, 1]])));

        // Plan 1 (month 1) deletes baseline feature "b1" via its own persistent id.
        state.ApplyGameLatest(JsonDocument.Parse(
            """
            { "plan": [ {
                "id": 1, "name": "Plan 1", "state": "IMPLEMENTED", "country": 1, "startdate": 1,
                "layers": [ { "layerid": "ports", "original": "ports", "state": "ACTIVE", "geometry": [], "deleted": ["b1"] } ]
            } ], "game_current_month": 2 }
            """).RootElement);

        var value = state.ShippingKpiCategories
            .Single(c => c.Definition.CategoryName == "layer_metrics_shipping_point")
            .Values.Single();

        value.GetValue(0, -1).Should().Be(2); // both baseline points present
        value.GetValue(1, -1).Should().Be(1); // b1 deleted, only b2 remains
        value.GetValue(2, -1).Should().Be(1);
    }

    [Fact]
    public void LayerMetric_EnergyGridRegistration_DoesNotInjectACountrySeriesIntoLayerMetricCategories()
    {
        var state = CreateTestState();
        state.Countries = [new Country(3, "Orange", "#ff8c00")];
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));
        // Seed the layer-metric category first (e.g. from the initial layer load), matching the
        // real app's timing: EnsureLayerMetricCategories only runs at the end of ApplyGameLatest,
        // so the layer-metric category already exists by the time a later message registers a grid.
        TriggerRecompute(state);

        // An implemented plan that declares an "energy" policy grid (which drives
        // RebuildEnergyGridRegistry's per-country series bookkeeping for the real Output/
        // Production/Wasted categories) — reproducing the reported scenario where logging in as
        // team Orange made a bogus "Orange" bar appear on every Energy layer-metric widget.
        state.ApplyGameLatest(JsonDocument.Parse(
            """
            { "plan": [ {
                "id": 1, "name": "Plan 1", "state": "IMPLEMENTED", "country": 3, "startdate": 0,
                "layers": [ { "layerid": "cables", "original": "cables", "state": "ACTIVE", "geometry": [
                    { "id": "c1", "persistent": "c1", "geometry": [[0, 0], [0, 1000]], "type": "0" }
                ] } ],
                "policies": [ { "policy_type": "energy", "grids": [
                    { "id": 1, "persistent": 1, "name": "Grid A", "active": "1",
                      "energy": [ { "country_id": 3, "expected": 100 } ], "sources": [], "sockets": [] }
                ] } ]
            } ], "game_current_month": 0 }
            """).RootElement);

        var category = state.EnergyKpiCategories.Single(c => c.Definition.CategoryName == "layer_metrics_energy_line");
        category.Values.Select(v => v.Definition.ValueDisplayName).Should().Equal("cables");
        category.Values.Should().NotContain(v => v.Definition.ValueDisplayName == "Orange");
    }

    [Fact]
    public void LayerMetric_PerCountryAttribution_SplitsContributionsByOwningCountry()
    {
        var state = CreateTestState();
        state.Countries = [new Country(3, "Orange", "#ff8c00"), new Country(5, "Blue", "#1e90ff")];
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));

        // Country 3 adds a 1km cable from month 0; country 5 adds a 2km cable from month 2.
        ApplyPlansAndAdvanceClock(state, currentMonth: 3,
            PlanJson(1, startDate: 0, "cables", country: 3, ("c1", "c1", [[0, 0], [0, 1000]])),
            PlanJson(2, startDate: 2, "cables", country: 5, ("c2", "c2", [[0, 0], [0, 2000]])));

        var value = state.EnergyKpiCategories
            .Single(c => c.Definition.CategoryName == "layer_metrics_energy_line")
            .Values.Single();

        // All countries combined: the full historical total, same meaning as before this change.
        value.GetValue(0, -1).Should().Be(1.0);
        value.GetValue(3, -1).Should().Be(3.0);

        // Each country sees only its own contribution — not the other country's, and not baseline.
        value.GetValue(0, 3).Should().Be(1.0);
        value.GetValue(0, 5).Should().Be(0.0); // country 5 hasn't contributed yet
        value.GetValue(3, 3).Should().Be(1.0);
        value.GetValue(3, 5).Should().Be(2.0);
    }

    [Fact]
    public void LayerMetric_PerCountryAttribution_CountryThatNeverContributedShowsZeroNotTheAggregate()
    {
        var state = CreateTestState();
        state.Countries = [new Country(3, "Orange", "#ff8c00"), new Country(7, "Grey", "#888888")];
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));

        ApplyPlansAndAdvanceClock(state, currentMonth: 1,
            PlanJson(1, startDate: 0, "cables", country: 3, ("c1", "c1", [[0, 0], [0, 1000]])));

        var value = state.EnergyKpiCategories
            .Single(c => c.Definition.CategoryName == "layer_metrics_energy_line")
            .Values.Single();

        value.GetValue(1, -1).Should().Be(1.0);  // the aggregate does include country 3's cable
        value.GetValue(1, 7).Should().Be(0.0);   // but country 7 never touched this layer — 0, not 1.0
    }

    [Fact]
    public void LayerMetric_PerCountryAttribution_BaselineCountsTowardAggregateOnlyNotAnyCountry()
    {
        var state = CreateTestState();
        state.Countries = [new Country(3, "Orange", "#ff8c00")];
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));
        state.MapLayerSnapshots.Add(MakeBaselineSnapshot("cables", "line", ("b1", [[0, 0], [0, 1000]])));

        ApplyPlansAndAdvanceClock(state, currentMonth: 0,
            PlanJson(1, startDate: 0, "cables", country: 3, ("c1", "c1", [[0, 0], [0, 1000]])));

        var value = state.EnergyKpiCategories
            .Single(c => c.Definition.CategoryName == "layer_metrics_energy_line")
            .Values.Single();

        value.GetValue(0, -1).Should().Be(2.0); // baseline (1km) + country 3's own (1km)
        value.GetValue(0, 3).Should().Be(1.0);  // country 3's own contribution excludes baseline
    }

    [Fact]
    public void LayerMetric_PerCountryAttribution_ModifyingAnotherCountrysFeatureReattributesIt()
    {
        var state = CreateTestState();
        state.Countries = [new Country(3, "Orange", "#ff8c00"), new Country(5, "Blue", "#1e90ff")];
        state.LayerEntries.Add(MakeLayer("cables", "line", subcategory: "energy"));

        // Country 3 draws a 1km cable (persistent "p1"). Country 5 later redraws that same
        // persistent feature (same length) — ownership should move from 3 to 5, with the
        // all-countries aggregate unaffected since it's still exactly one 1km feature either way.
        ApplyPlansAndAdvanceClock(state, currentMonth: 2,
            PlanJson(1, startDate: 0, "cables", country: 3, ("p1", "p1", [[0, 0], [0, 1000]])),
            PlanJson(2, startDate: 2, "cables", country: 5, ("p1-v2", "p1", [[0, 0], [0, 1000]])));

        var value = state.EnergyKpiCategories
            .Single(c => c.Definition.CategoryName == "layer_metrics_energy_line")
            .Values.Single();

        value.GetValue(0, -1).Should().Be(1.0);
        value.GetValue(2, -1).Should().Be(1.0); // aggregate unchanged — still just the one feature

        value.GetValue(0, 3).Should().Be(1.0);
        value.GetValue(0, 5).Should().Be(0.0);
        value.GetValue(2, 3).Should().Be(0.0); // country 3 no longer owns it
        value.GetValue(2, 5).Should().Be(1.0); // country 5's redraw now owns it
    }
}
