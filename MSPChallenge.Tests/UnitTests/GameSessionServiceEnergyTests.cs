using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using Xunit;

namespace MSPChallenge.Tests.UnitTests;

/// <summary>
/// Tests for the Energy/CEL KPI pipeline (GameSessionService.Energy.cs): parsing grids from a
/// plan's "energy" policy, merging them into the implemented-grid registry, and aggregating the
/// CEL simulation_updates stream into per-country "Energy Output" totals.
/// </summary>
public class GameSessionServiceEnergyTests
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

    // One implemented plan declaring two grids: grid 1 (country 4 only) and grid 2 (shared by
    // countries 4 and 7, like a real North Sea interconnector grid).
    private const string PlanWithTwoGrids = """
    {
        "plan": [
            {
                "id": 1,
                "name": "NS_ENERGY_STARTING_PLAN_GREEN",
                "state": "IMPLEMENTED",
                "country": 4,
                "startdate": 0,
                "policies": [
                    {
                        "policy_type": "energy",
                        "grids": [
                            {
                                "id": 1, "persistent": 1, "name": "Grid A", "active": "1", "distribution_only": "0",
                                "energy": [ { "country_id": 4, "expected": 100 } ],
                                "sources": [ { "geometry_id": 101 } ],
                                "sockets": [ { "geometry_id": 102 } ]
                            },
                            {
                                "id": 2, "persistent": 2, "name": "Grid B", "active": "1", "distribution_only": "0",
                                "energy": [ { "country_id": 4, "expected": 50 }, { "country_id": 7, "expected": 20 } ],
                                "sources": [],
                                "sockets": [ { "geometry_id": 201 }, { "geometry_id": 202 } ]
                            }
                        ]
                    }
                ]
            }
        ]
    }
    """;

    private static KpiCategoryState OutputCategory(GameSessionService state) =>
        state.EnergyKpiCategories.Single(c => c.Definition.CategoryDisplayName == "Energy Output");

    private static KpiCategoryState ProductionCategory(GameSessionService state) =>
        state.EnergyKpiCategories.Single(c => c.Definition.CategoryDisplayName == "Energy Production");

    private static KpiCategoryState WastedCategory(GameSessionService state) =>
        state.EnergyKpiCategories.Single(c => c.Definition.CategoryDisplayName == "Energy Wasted");

    // One implemented plan (country 1) with sources: 101 (country 4, delivers fully), 102 (country 4,
    // curtailed), 103 (country 6, sits in a grid delivering to country 7) and 104 (no country of its
    // own, so it falls back to the plan's country 1). Grid 1 delivers to country 4, grid 2 to country 7.
    private const string PlanWithSources = """
    {
        "plan": [
            {
                "id": 1, "name": "Starting plan", "state": "IMPLEMENTED", "country": 1, "startdate": 0,
                "layers": [
                    {
                        "layerid": "10", "original": "10", "state": "ACTIVE",
                        "geometry": [
                            { "id": "101", "persistent": "9101", "geometry": [[1, 1]], "type": "0", "country": "4", "active": "1" },
                            { "id": "102", "persistent": "9102", "geometry": [[1, 2]], "type": "0", "country": "4", "active": "1" },
                            { "id": "103", "persistent": "9103", "geometry": [[1, 3]], "type": "0", "country": "6", "active": "1" },
                            { "id": "104", "persistent": "9104", "geometry": [[1, 4]], "type": "0", "active": "1" }
                        ]
                    }
                ],
                "policies": [
                    {
                        "policy_type": "energy",
                        "grids": [
                            {
                                "id": 1, "persistent": 1, "name": "Grid A", "active": "1",
                                "energy": [ { "country_id": 4, "expected": 0 } ],
                                "sources": [ { "geometry_id": "101" }, { "geometry_id": "102" } ],
                                "sockets": [ { "geometry_id": "201" } ]
                            },
                            {
                                "id": 2, "persistent": 2, "name": "Grid B", "active": "1",
                                "energy": [ { "country_id": 7, "expected": 0 } ],
                                "sources": [ { "geometry_id": "103" }, { "geometry_id": "104" }, { "geometry_id": "999" } ],
                                "sockets": [ { "geometry_id": "202" } ]
                            }
                        ]
                    }
                ]
            }
        ]
    }
    """;

    private const string SourceOutput = """
    "policy_updates": [
        { "policy_type": "energy", "connections": [], "output": [
            { "id": "101", "capacity": "100", "maxcapacity": "100", "active": "1" },
            { "id": "102", "capacity": "60",  "maxcapacity": "90",  "active": "1" },
            { "id": "103", "capacity": "0",   "maxcapacity": "500", "active": "1" },
            { "id": "104", "capacity": "30",  "maxcapacity": "40",  "active": "1" },
            { "id": "201", "capacity": "160", "maxcapacity": "1000", "active": "1" }
        ] }
    ]
    """;

    private static string CelRows(int month) => $$"""
    "simulation_updates": [
        { "simulation_type": "CEL", "kpi": [
            { "grid": "1", "month": "{{month}}", "country": "4", "actual": "160" },
            { "grid": "2", "month": "{{month}}", "country": "7", "actual": "0" }
        ] }
    ]
    """;

    private static GameSessionService CreateStateWithSources()
    {
        var state = CreateTestState();
        state.ApplyGameLatest(JsonDocument.Parse(PlanWithSources).RootElement);
        return state;
    }

    [Fact]
    public void ProductionAndWasted_AreCreditedToTheCountryOfEachSourceGeometry()
    {
        var state = CreateStateWithSources();

        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "," + CelRows(0) + "}").RootElement);

        var production = ProductionCategory(state);
        var wasted = WastedCategory(state);

        // Country 4: sources 101 (100) + 102 (90); wasted only 102's curtailed 30.
        production.FindValue("4")!.GetValue(0, -1).Should().Be(190);
        wasted.FindValue("4")!.GetValue(0, -1).Should().Be(30);
        // Country 6 owns source 103 although its grid delivers to country 7; everything is wasted.
        production.FindValue("6")!.GetValue(0, -1).Should().Be(500);
        wasted.FindValue("6")!.GetValue(0, -1).Should().Be(500);
        // Source 104 has no geometry country and falls back to its plan's country 1.
        production.FindValue("1")!.GetValue(0, -1).Should().Be(40);
        wasted.FindValue("1")!.GetValue(0, -1).Should().Be(10);
        // Country 7 only receives, it owns no source.
        production.FindValue("7")!.GetValue(0, -1).Should().Be(0);
        wasted.FindValue("7")!.GetValue(0, -1).Should().Be(0);
    }

    [Fact]
    public void ProductionAndWasted_DoNotChangeEnergyOutput()
    {
        var state = CreateStateWithSources();

        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "," + CelRows(0) + "}").RootElement);

        OutputCategory(state).FindValue("4")!.GetValue(0, -1).Should().Be(160);
        OutputCategory(state).FindValue("7")!.GetValue(0, -1).Should().Be(0);
    }

    [Fact]
    public void ProductionAndWasted_UseOutputFromAnEarlierMessage()
    {
        var state = CreateStateWithSources();

        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "}").RootElement);
        // No CEL rows yet, so nothing is attributed to a month.
        ProductionCategory(state).FindValue("4")!.MostRecentMonth.Should().Be(-1);

        state.ApplyGameLatest(JsonDocument.Parse("{" + CelRows(3) + "}").RootElement);

        ProductionCategory(state).FindValue("4")!.GetValue(3, -1).Should().Be(190);
    }

    [Fact]
    public void ProductionAndWasted_LaterMessageRecomputesOnlyItsOwnMonths_UsingTheMergedOutputStore()
    {
        var state = CreateStateWithSources();

        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "," + CelRows(0) + "}").RootElement);
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "policy_updates": [ { "policy_type": "energy", "output": [
                { "id": "102", "capacity": "90", "maxcapacity": "90", "active": "1" }
            ] } ],
            "simulation_updates": [ { "simulation_type": "CEL", "kpi": [
                { "grid": "1", "month": "1", "country": "4", "actual": "190" }
            ] } ]
        }
        """).RootElement);

        var wasted = WastedCategory(state).FindValue("4")!;
        wasted.GetValue(0, -1).Should().Be(30); // month 0 keeps the figure computed from the earlier snapshot
        wasted.GetValue(1, -1).Should().Be(0);  // 102 no longer curtailed; 101 kept from the merged store
        ProductionCategory(state).FindValue("4")!.GetValue(1, -1).Should().Be(190);
    }

    [Fact]
    public void ProductionAndWasted_OnlyCountGridsReportedForThatMonth()
    {
        var state = CreateStateWithSources();

        // Only grid 1 is reported for month 0, so grid 2's sources (countries 6 and 1) must not count.
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "policy_updates": [ { "policy_type": "energy", "output": [
                { "id": "101", "capacity": "100", "maxcapacity": "100", "active": "1" },
                { "id": "103", "capacity": "0", "maxcapacity": "500", "active": "1" }
            ] } ],
            "simulation_updates": [ { "simulation_type": "CEL", "kpi": [
                { "grid": "1", "month": "0", "country": "4", "actual": "100" }
            ] } ]
        }
        """).RootElement);

        ProductionCategory(state).FindValue("4")!.GetValue(0, -1).Should().Be(100);
        ProductionCategory(state).FindValue("6")!.GetValue(0, -1).Should().Be(0);
    }

    [Fact]
    public void ProductionAndWasted_IgnoreInactiveOutputAndSourcesWithoutOutputOrGeometry()
    {
        var state = CreateStateWithSources();

        // 999 has neither output nor geometry; 101 is reported inactive; 102 and 103/104 have no output at all.
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "policy_updates": [ { "policy_type": "energy", "output": [
                { "id": "101", "capacity": "100", "maxcapacity": "100", "active": "0" }
            ] } ],
            "simulation_updates": [ { "simulation_type": "CEL", "kpi": [
                { "grid": "1", "month": "0", "country": "4", "actual": "0" },
                { "grid": "2", "month": "0", "country": "7", "actual": "0" }
            ] } ]
        }
        """).RootElement);

        ProductionCategory(state).Values.Should().OnlyContain(v => v.GetValue(0, -1) == 0);
        WastedCategory(state).Values.Should().OnlyContain(v => v.GetValue(0, -1) == 0);
    }

    [Fact]
    public void ProductionAndWasted_WastedIsNeverNegative()
    {
        var state = CreateStateWithSources();

        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "policy_updates": [ { "policy_type": "energy", "output": [
                { "id": "101", "capacity": "150", "maxcapacity": "100", "active": "1" }
            ] } ],
            "simulation_updates": [ { "simulation_type": "CEL", "kpi": [
                { "grid": "1", "month": "0", "country": "4", "actual": "150" }
            ] } ]
        }
        """).RootElement);

        WastedCategory(state).FindValue("4")!.GetValue(0, -1).Should().Be(0);
    }

    [Fact]
    public void ProductionAndWasted_ResolveSourcesByGeometryIdNotPersistentId()
    {
        var state = CreateStateWithSources();

        // 9101 is the persistent id of geometry 101; an output entry under it must not be used.
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "policy_updates": [ { "policy_type": "energy", "output": [
                { "id": "9101", "capacity": "5", "maxcapacity": "5", "active": "1" }
            ] } ],
            "simulation_updates": [ { "simulation_type": "CEL", "kpi": [
                { "grid": "1", "month": "0", "country": "4", "actual": "0" }
            ] } ]
        }
        """).RootElement);

        ProductionCategory(state).FindValue("4")!.GetValue(0, -1).Should().Be(0);
    }

    [Fact]
    public void ProductionAndWasted_ResolveForAnyViewingCountry()
    {
        var state = CreateStateWithSources();

        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "," + CelRows(0) + "}").RootElement);

        // KpiWidget resolves via GetValue(month, ViewingCountryId); the global key must answer for any country.
        ProductionCategory(state).FindValue("4")!.GetValue(0, 999).Should().Be(190);
    }

    [Fact]
    public async Task ResetGame_ClearsEnergyState()
    {
        var state = CreateStateWithSources();
        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "," + CelRows(0) + "}").RootElement);
        state.EnergyKpiCategories.Should().NotBeEmpty();

        await state.ResetAsync();

        state.EnergyKpiCategories.Should().BeEmpty();
    }

    [Fact]
    public void EnergyOutputSnapshot_ExposesCapacityAndMaxCapacityPerGeometry_AndVersionOnlyChangesOnRealChanges()
    {
        var state = CreateStateWithSources();
        var versionBefore = state.EnergyOutputVersion;

        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "}").RootElement);

        var snapshot = state.GetEnergyOutputSnapshot().ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
        snapshot["102"].Should().Be(new EnergyGeometryOutput(60, 90));
        snapshot["201"].Should().Be(new EnergyGeometryOutput(160, 1000)); // sockets/cables are included too
        var versionAfterFirst = state.EnergyOutputVersion;
        versionAfterFirst.Should().BeGreaterThan(versionBefore);

        // Re-sending identical output must not trigger a map label refresh...
        state.ApplyGameLatest(JsonDocument.Parse("{" + SourceOutput + "}").RootElement);
        state.EnergyOutputVersion.Should().Be(versionAfterFirst);

        // ...but a changed value, or a geometry going inactive, must.
        state.ApplyGameLatest(JsonDocument.Parse("""
        { "policy_updates": [ { "policy_type": "energy", "output": [
            { "id": "102", "capacity": "70", "maxcapacity": "90", "active": "1" } ] } ] }
        """).RootElement);
        state.EnergyOutputVersion.Should().BeGreaterThan(versionAfterFirst);
        var versionAfterChange = state.EnergyOutputVersion;

        state.ApplyGameLatest(JsonDocument.Parse("""
        { "policy_updates": [ { "policy_type": "energy", "output": [
            { "id": "102", "capacity": "70", "maxcapacity": "90", "active": "0" } ] } ] }
        """).RootElement);
        state.EnergyOutputVersion.Should().BeGreaterThan(versionAfterChange);
        state.GetEnergyOutputSnapshot().Should().NotContain(kvp => kvp.Key == "102");
    }

    [Fact]
    public void ApplyGameLatest_ParsesGeometryCountryOntoPlanLayerGeometry()
    {
        // Guards the plan-geometry country parsing the source attribution relies on.
        var state = CreateStateWithSources();

        var geometry = state.Plans.Single().Layers.Single().Geometry;
        geometry.Single(g => g.Id == "103").Country.Should().Be(6);
        geometry.Single(g => g.Id == "104").Country.Should().Be(0);
    }

    [Fact]
    public void ApplyGameLatest_ParsesEnergyGridsOntoPlan()
    {
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse(PlanWithTwoGrids).RootElement);

        var plan = state.Plans.Should().ContainSingle().Subject;
        plan.EnergyGrids.Should().HaveCount(2);

        var gridA = plan.EnergyGrids.Should().ContainSingle(g => g.PersistentId == 1).Subject;
        gridA.Name.Should().Be("Grid A");
        gridA.Countries.Should().ContainSingle(c => c.CountryId == 4 && c.Expected == 100);
        gridA.SourceGeometryIds.Should().Equal("101");
        gridA.SocketGeometryIds.Should().Equal("102");

        var gridB = plan.EnergyGrids.Should().ContainSingle(g => g.PersistentId == 2).Subject;
        gridB.Countries.Select(c => c.CountryId).Should().BeEquivalentTo([4, 7]);
    }

    [Fact]
    public void ApplyGameLatest_ImplementedPlanGrids_CreateEnergyOutputCategoryWithPerCountrySeries()
    {
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse(PlanWithTwoGrids).RootElement);

        var category = state.EnergyKpiCategories.Should().HaveCount(3).And.Subject.First();
        category.Definition.CategoryDisplayName.Should().Be("Energy Output");
        category.Values.Select(v => v.Definition.ValueName).Should().BeEquivalentTo(["4", "7"]);
    }

    [Fact]
    public void ApplyGameLatest_ImplementedPlanGrids_CreateOutputProductionAndWastedCategoriesTogether()
    {
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse(PlanWithTwoGrids).RootElement);

        state.EnergyKpiCategories.Select(c => c.Definition.CategoryDisplayName)
            .Should().Equal("Energy Output", "Energy Production", "Energy Wasted");
        state.EnergyKpiCategories.Should().OnlyContain(c => c.Definition.Unit == "W" && c.Definition.UseSiUnitScaling);
    }

    [Fact]
    public void ApplyEnergySimulationUpdates_SumsMultipleGridsForSameCountryAndMonth()
    {
        // Country 4 owns both Grid A (100) and the shared Grid B (its 50 share) in month 0 —
        // the aggregate "Energy Output" value for country 4 must be their sum (150), not either
        // individual grid's value, since a country's total output should include every grid it owns.
        var state = CreateTestState();
        state.ApplyGameLatest(JsonDocument.Parse(PlanWithTwoGrids).RootElement);

        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "simulation_updates": [
                {
                    "simulation_type": "CEL",
                    "kpi": [
                        { "grid": "1", "month": "0", "country": "4", "actual": "100" },
                        { "grid": "2", "month": "0", "country": "4", "actual": "50" },
                        { "grid": "2", "month": "0", "country": "7", "actual": "20" }
                    ]
                }
            ]
        }
        """).RootElement);

        var category = OutputCategory(state);
        var country4 = category.FindValue("4");
        var country7 = category.FindValue("7");
        country4.Should().NotBeNull();
        country7.Should().NotBeNull();

        // KpiWidget resolves values via GetValue(month, ViewingCountryId); Energy Output stores its
        // aggregate under the global (-1) key, so any countryId argument must resolve the same total.
        country4!.GetValue(0, countryId: 4).Should().Be(150);
        country4.GetValue(0, countryId: 999).Should().Be(150);
        country7!.GetValue(0, countryId: 7).Should().Be(20);
    }

    [Fact]
    public void ApplyEnergySimulationUpdates_TracksLatestMonthAcrossSeveralUpdates()
    {
        var state = CreateTestState();
        state.ApplyGameLatest(JsonDocument.Parse(PlanWithTwoGrids).RootElement);

        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "simulation_updates": [
                { "simulation_type": "CEL", "kpi": [ { "grid": "1", "month": "0", "country": "4", "actual": "100" } ] }
            ]
        }
        """).RootElement);
        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "simulation_updates": [
                { "simulation_type": "CEL", "kpi": [ { "grid": "1", "month": "1", "country": "4", "actual": "110" } ] }
            ]
        }
        """).RootElement);

        var category = OutputCategory(state);
        var country4 = category.FindValue("4")!;
        country4.MostRecentMonth.Should().Be(1);
        country4.GetValue(0, 4).Should().Be(100);
        country4.GetValue(1, 4).Should().Be(110);
    }

    [Fact]
    public void ApplyGameLatest_NonImplementedPlan_DoesNotRegisterGrids()
    {
        var state = CreateTestState();

        state.ApplyGameLatest(JsonDocument.Parse("""
        {
            "plan": [
                {
                    "id": 1, "name": "Draft plan", "state": "DESIGN", "country": 4, "startdate": 5,
                    "policies": [
                        { "policy_type": "energy", "grids": [
                            { "id": 1, "persistent": 1, "name": "Grid A", "active": "1",
                              "energy": [ { "country_id": 4, "expected": 100 } ], "sources": [], "sockets": [] }
                        ] }
                    ]
                }
            ]
        }
        """).RootElement);

        // The plan's own EnergyGrids are still parsed (for e.g. a future "my draft plans" view)...
        state.Plans.Single().EnergyGrids.Should().HaveCount(1);
        // ...but a DESIGN-state plan's grids must not count towards the live registry/KPI category,
        // consistent with the geometry-merge precedent (implemented plans only).
        state.EnergyKpiCategories.Should().BeEmpty();
    }
}
