using System.Text.Json;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Circuit-scoped service that holds all loaded game configuration and live WebSocket state.
/// Survives page navigation within the same browser tab (Blazor Server circuit lifetime).
/// UI navigation state (panel visibility, map camera, edit mode, etc.) lives in
/// <see cref="GameUIStateService"/>; its change notifications are relayed through
/// this class's <see cref="Changed"/> event so components only subscribe once.
/// Loading logic lives in the companion partial class <c>GameSessionService.Loader.cs</c>.
/// </summary>
public sealed partial class GameSessionService : IAsyncDisposable
{
    private readonly MspApiClient        _apiClient;
    private readonly WebSocketService    _ws;
    private readonly GameUIStateService  _uiState;
    private readonly SemaphoreSlim       _initGate = new(1, 1);

    public GameSessionService(MspApiClient apiClient, WebSocketService ws, GameUIStateService uiState)
    {
        ArgumentNullException.ThrowIfNull(apiClient);
        ArgumentNullException.ThrowIfNull(ws);
        ArgumentNullException.ThrowIfNull(uiState);
        _apiClient = apiClient;
        _ws      = ws;
        _uiState = uiState;
        _ws.MessageReceived += OnWsMessage;
        // Relay: UI state changes fire through this service's Changed event so all
        // components only need one subscription.
        _uiState.SetNotifyChangedCallback(() => Changed?.Invoke());
    }

    // ── Config (written once during LoadInitialStateAsync) ────────────────────
    public List<Layer>             LayerEntries      { get; } = new();
    public List<MapLayerSnapshot>  MapLayerSnapshots { get; } = new();
    public IReadOnlyList<Country>    Countries   { get; set; } = [];
    /// <summary>EEZ polygon geometries keyed by country ID. Used for approval calculation.</summary>
    public IReadOnlyList<EezPolygon> EezPolygons { get; set; } = [];
    /// <summary>
    /// ID of the EEZ layer, seeded from Home when the player connects.
    /// Used by the Loader to call Layer/Get without re-fetching Layer/MetaByName.
    /// </summary>
    public string? EezLayerId  { get; set; }
    public string  WikiBaseUrl   { get; set; } = "";
    public int     GameStartYear { get; set; } = 2000;
    public int     GameEndMonth  { get; set; } = 0;
    public int     GameEndYear   { get; set; } = 0;
    public int     GameEraTotalMonths { get; set; } = 120;

    // ── Computed delegation (convenience read-through for UI state) ────────────
    /// <summary>
    /// The plan currently selected by the player. Convenience shortcut that looks up
    /// <see cref="GameUIStateService.SelectedPlanId"/> inside <see cref="Plans"/>.
    /// </summary>
    public Plan? SelectedPlan => _uiState.SelectedPlanId.HasValue
        ? _plans.FirstOrDefault(p => p.PlanId == _uiState.SelectedPlanId.Value)
        : null;

    // ── Live WebSocket state ───────────────────────────────────────────────────
    public const int ERA_COUNT = 4;
    public int    GameCurrentMonth { get; private set; } = 0;
    public string GameState        { get; private set; } = "";
    public double EraTimeLeft      { get; private set; } = 0;
    public int[]  EraRealTimes     { get; private set; } = new int[ERA_COUNT];

    /// <summary>Get the current era index (0–3) based on current month and era total months.</summary>
    public int GetCurrentEra()
    {
        if (GameEraTotalMonths <= 0) return 0;
        return Math.Min(GameCurrentMonth / GameEraTotalMonths, ERA_COUNT - 1);
    }

    public IReadOnlyList<Plan> Plans => _plans;
    private readonly List<Plan>                       _plans                  = new();
    private readonly Dictionary<int, List<PlanMessage>> _planMessagesByPlanId = new();
    private int _nextPlanMessageSequence = 1;

    /// <summary>
    /// Implemented plans ordered chronologically by <see cref="Plan.StartDate"/>. Intentionally
    /// includes Admin-seeded starting plans (<c>StartDate == -1</c>) — unlike the plan-marker UI
    /// (which excludes them, since players shouldn't be drawn to events they didn't cause), any
    /// future metric that aggregates plan geometry (e.g. total cable length) must count them as
    /// real baseline infrastructure already present at session start.
    /// </summary>
    public IEnumerable<Plan> ImplementedPlans =>
        _plans.Where(p => p.State == PlanState.IMPLEMENTED).OrderBy(p => p.StartDate).ThenBy(p => p.PlanId);

    public IReadOnlyList<PlanMessage> GetPlanMessages(int planId) =>
        _planMessagesByPlanId.TryGetValue(planId, out var messages)
            ? messages
            : Array.Empty<PlanMessage>();

    // ── Objectives (from Game/Latest "objectives", an append-only delta — see Objective's doc) ──
    public IReadOnlyList<Objective> Objectives => _objectives;
    private readonly List<Objective> _objectives = new();

    // ── Dependency graph data (from Game/Config) ───────────────────────────────
    public IReadOnlyList<DependencyGroup> DependencyGroups { get; private set; } = [];
    public IReadOnlyList<DependencyLink>  DependencyLinks  { get; private set; } = [];
    public IReadOnlyList<RestrictionRule> Restrictions     => _restrictions;
    private readonly List<RestrictionRule> _restrictions = new();

    // ── Available policies & fishing fleet config (from Game/PolicySimSettings policy_settings) ──
    public IReadOnlyList<PolicySetting> AvailablePolicies { get; private set; } = [];
    public IReadOnlyList<FishingFleetInfo> FishingFleets { get; private set; } = [];
    public bool FishingNationalFleets { get; private set; } = false;
    public bool FishingAllCountryApproval { get; private set; } = false;

    public void SetDependencies(
        IReadOnlyList<DependencyGroup> groups,
        IReadOnlyList<DependencyLink>  links)
    {
        DependencyGroups = groups;
        DependencyLinks  = links;
    }

    // ── Change notification ────────────────────────────────────────────────────
    /// <summary>
    /// Raised on a background thread when live WebSocket state has been updated,
    /// or when UI state in <see cref="GameUIStateService"/> changes (via relay).
    /// Subscribers must marshal to the Blazor UI thread via InvokeAsync.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Manually triggers the Changed event. Use when game data properties are modified
    /// outside of WebSocket message handling.
    /// </summary>
    public void NotifyChanged() => Changed?.Invoke();

    // ── WS message routing ─────────────────────────────────────────────────────
    private void OnWsMessage(WsMessage msg)
    {
        if (msg.HeaderName == "Game/Latest")
            ApplyGameLatest(msg.Payload);
        Changed?.Invoke();
    }

    // ── Game/Latest parsing ────────────────────────────────────────────────────
    public void ApplyGameLatest(JsonElement payload)
    {
        var tick = payload.TryGetProperty("tick", out var t) && t.ValueKind == JsonValueKind.Object
            ? t : payload;

        var currentMonth = ConversionUtils.GetIntProp(tick, "month");
        if (currentMonth == 0) currentMonth = ConversionUtils.GetIntProp(payload, "game_current_month");
        if (currentMonth > 0 || tick.TryGetProperty("month", out _) || payload.TryGetProperty("game_current_month", out _))
            GameCurrentMonth = currentMonth;

        var gameState = ConversionUtils.GetStringProp(tick, "state") ?? ConversionUtils.GetStringProp(payload, "game_state");
        if (gameState is not null)
            GameState = gameState;

        if (GameEndMonth == 0)
        {
            var endMonth = ConversionUtils.GetIntProp(payload, "game_end_month");
            if (endMonth > 0) GameEndMonth = endMonth;
        }

        var etlEl = tick.TryGetProperty("era_timeleft", out var e1) ? e1
                  : payload.TryGetProperty("era_timeleft", out var e2) ? e2
                  : default;
        if (etlEl.ValueKind != JsonValueKind.Undefined)
        {
            EraTimeLeft = etlEl.ValueKind == JsonValueKind.Number
                ? etlEl.GetDouble()
                : double.TryParse(etlEl.GetString(), System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : EraTimeLeft;
        }

        // Parse planning_era_realtime (comma-separated future era times in seconds)
        var pertEl = tick.TryGetProperty("planning_era_realtime", out var p1) ? p1
                   : payload.TryGetProperty("planning_era_realtime", out var p2) ? p2
                   : default;
        if (pertEl.ValueKind != JsonValueKind.Undefined)
        {
            var pertStr = pertEl.ValueKind == JsonValueKind.String ? pertEl.GetString() : pertEl.ToString();
            if (!string.IsNullOrWhiteSpace(pertStr))
            {
                var parts = pertStr.Split(',');
                for (int i = 0; i < Math.Min(parts.Length, ERA_COUNT); i++)
                {
                    if (int.TryParse(parts[i].Trim(), out var seconds))
                        EraRealTimes[i] = seconds;
                }
            }
        }

        // Plan messages: cache full message threads per plan_id.
        var parsedPlanMessages = new Dictionary<int, List<PlanMessage>>();
        if (payload.TryGetProperty("planmessages", out var pmEl) && pmEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var pm in pmEl.EnumerateArray())
            {
                var pmPlanId = ConversionUtils.GetIntProp(pm, "plan_id");
                if (pmPlanId <= 0) continue;

                var message = ConversionUtils.ParsePlanMessage(pm, pmPlanId, _nextPlanMessageSequence++);
                if (message is null) continue;

                if (!parsedPlanMessages.TryGetValue(pmPlanId, out var messages))
                {
                    messages = new List<PlanMessage>();
                    parsedPlanMessages[pmPlanId] = messages;
                }
                messages.Add(message);
            }

            foreach (var kvp in parsedPlanMessages)
                MergePlanMessages(kvp.Key, kvp.Value);
        }

        // Objectives: append-only delta — upsert by objective_id, except active:"0" which means
        // "deleted" and is removed from the stored list entirely (see Objective's doc comment).
        if (payload.TryGetProperty("objectives", out var objEl) && objEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in objEl.EnumerateArray())
            {
                var objectiveId = ConversionUtils.GetIntProp(o, "objective_id");
                if (objectiveId <= 0) continue;

                var active = ConversionUtils.GetIntProp(o, "active");
                if (active == 0)
                {
                    _objectives.RemoveAll(e => e.ObjectiveId == objectiveId);
                    continue;
                }

                var entry = new Objective(
                    ObjectiveId: objectiveId,
                    CountryId: ConversionUtils.GetIntProp(o, "country_id"),
                    Title: ConversionUtils.GetStringProp(o, "title") ?? "",
                    Description: ConversionUtils.GetStringProp(o, "description") ?? "",
                    Deadline: ConversionUtils.GetIntProp(o, "deadline"),
                    Complete: ConversionUtils.GetIntProp(o, "complete") != 0);

                var objIdx = _objectives.FindIndex(e => e.ObjectiveId == objectiveId);
                if (objIdx >= 0)
                    _objectives[objIdx] = entry;
                else
                    _objectives.Add(entry);
            }
        }

        // KPI values (Ecology/Shipping/Other; Energy/CEL has its own dedicated pipeline — see
        // GameSessionService.Energy.cs) — independent of "plan" being present.
        ApplyKpiSimulationUpdates(payload);

        var hasPlanUpdates = payload.TryGetProperty("plan", out var plansEl) &&
                              plansEl.ValueKind == JsonValueKind.Array;
        if (hasPlanUpdates)
        {
            foreach (var p in plansEl.EnumerateArray())
            {
                var id          = ConversionUtils.GetIntProp(p, "id");
                var name        = ConversionUtils.GetStringProp(p, "name")        ?? $"Plan {id}";
                var description = ConversionUtils.GetStringProp(p, "description") ?? "";
                var state       = ConversionUtils.GetStringProp(p, "state")       ?? "";
                var country     = ConversionUtils.GetIntProp(p, "country");
                var startdate   = ConversionUtils.GetIntProp(p, "startdate");

                var planLayers = new List<PlanLayerData>();
                if (p.TryGetProperty("layers", out var layersEl) && layersEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var l in layersEl.EnumerateArray())
                    {
                        var planLayerId = ConversionUtils.GetStringProp(l, "layerid") ?? "";
                        var originalId  = ConversionUtils.GetStringProp(l, "original") ?? "";
                        var layerState  = ConversionUtils.GetStringProp(l, "state") ?? "";
                        var geometries  = new List<PlanGeometryItem>();

                        if (l.TryGetProperty("geometry", out var geoArr) && geoArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var g in geoArr.EnumerateArray())
                            {
                                var activeStr = ConversionUtils.GetStringProp(g, "active") ?? "1";
                                if (activeStr == "0") continue;

                                if (g.TryGetProperty("geometry", out var coords) && coords.ValueKind == JsonValueKind.Array)
                                {
                                    var pts = new List<double[]>();
                                    foreach (var pt in coords.EnumerateArray())
                                    {
                                        if (pt.ValueKind == JsonValueKind.Array && pt.GetArrayLength() >= 2)
                                            pts.Add([pt[0].GetDouble(), pt[1].GetDouble()]);
                                    }
                                    if (pts.Count > 0)
                                    {
                                        var geoId   = ConversionUtils.GetStringProp(g, "id")         ?? "";
                                        var persId  = ConversionUtils.GetStringProp(g, "persistent") ?? "";
                                        var typeStr = ConversionUtils.GetStringProp(g, "type")       ?? "0";
                                        var typeIdx = int.TryParse(typeStr, out var ti) ? ti : 0;
                                        var geoCountry = ConversionUtils.GetIntProp(g, "country");
                                        geometries.Add(new PlanGeometryItem(pts, geoId, persId, typeIdx, geoCountry, GeometryTypes.Parse(typeStr)));
                                    }
                                }
                            }
                        }

                        var deletedIds = new List<string>();
                        if (l.TryGetProperty("deleted", out var deletedEl) && deletedEl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var d in deletedEl.EnumerateArray())
                            {
                                var dId = d.ValueKind == JsonValueKind.String ? d.GetString() : d.ToString();
                                if (!string.IsNullOrEmpty(dId)) deletedIds.Add(dId);
                            }
                        }

                        planLayers.Add(new PlanLayerData(planLayerId, originalId, layerState, geometries, deletedIds));
                    }
                }

                var constructionTime = planLayers
                    .Select(l => LayerEntries.FirstOrDefault(e => e.LayerId == l.OriginalLayerId)?.AssemblyTime ?? 0)
                    .DefaultIfEmpty(0)
                    .Max();

                var policyTypes = new List<string>();
                var energyGrids = new List<EnergyGridDefinition>();
                var fishingEfforts = new List<PlanFishingEffort>();
                var shippingSafetyZones = new List<PlanShippingSafetyZone>();
                if (p.TryGetProperty("policies", out var polEl) && polEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pol in polEl.EnumerateArray())
                    {
                        var ptype = ConversionUtils.GetStringProp(pol, "policy_type")?.ToLowerInvariant();
                        policyTypes.Add(ptype!);
                        if (ptype == "energy")
                            energyGrids.AddRange(ParseEnergyGrids(pol));
                        else if (ptype == "fishing")
                            fishingEfforts.AddRange(ParsePlanFishingEfforts(pol));
                        else if (ptype == "shipping")
                            shippingSafetyZones.AddRange(ParsePlanShippingSafetyZones(pol));
                    }
                }

                Dictionary<int, int>? votes = null;
                if (p.TryGetProperty("votes", out var votesEl) && votesEl.ValueKind == JsonValueKind.Array)
                {
                    votes = new Dictionary<int, int>();
                    foreach (var v in votesEl.EnumerateArray())
                    {
                        var cidEl2 = v.TryGetProperty("country", out var cidEl) ? cidEl : default;
                        var vEl2   = v.TryGetProperty("vote",    out var vEl)    ? vEl    : default;
                        var cid = cidEl2.ValueKind == JsonValueKind.Number ? cidEl2.GetInt32()
                                : cidEl2.ValueKind == JsonValueKind.String && int.TryParse(cidEl2.GetString(), out var ci) ? ci : 0;
                        var voteVal = vEl2.ValueKind == JsonValueKind.Number ? vEl2.GetInt32()
                                    : vEl2.ValueKind == JsonValueKind.String && int.TryParse(vEl2.GetString(), out var vi) ? vi : -1;
                        if (cid > 0) votes[cid] = voteVal;
                    }
                }

                if (p.TryGetProperty("planmessages", out var planPmEl) && planPmEl.ValueKind == JsonValueKind.Array)
                {
                    var nestedMessages = new List<PlanMessage>();
                    foreach (var pm in planPmEl.EnumerateArray())
                    {
                        var message = ConversionUtils.ParsePlanMessage(pm, id, _nextPlanMessageSequence++);
                        if (message is not null)
                            nestedMessages.Add(message);
                    }
                    if (nestedMessages.Count > 0)
                        MergePlanMessages(id, nestedMessages);
                }

                var lockedByUserId = ConversionUtils.GetIntProp(p, "locked");
                var storedCount = _planMessagesByPlanId.TryGetValue(id, out var storedMessages)
                    ? storedMessages.Count : 0;
                var payloadCount = ConversionUtils.GetNullableIntProp(p, "message_count", "messagecount", "messages") ?? 0;
                var msgCount = Math.Max(storedCount, payloadCount);

                // Use TryParse with ignoreCase so servers that send lowercase state strings
                // (e.g. "approved", "implemented") are handled correctly. Skip plan entries
                // with a missing or unrecognised state to prevent an exception from aborting
                // all remaining plan processing in this WS message.
                if (!Enum.TryParse<PlanState>(state, ignoreCase: true, out var planState))
                    continue;

                var entry = new Plan(
                    PlanId: id,
                    Name: name,
                    Description: description,
                    State: planState,
                    Country: country,
                    StartDate: startdate,
                    ConstructionTime: constructionTime,
                    PolicyTypes: policyTypes,
                    Layers: planLayers,
                    MessageCount: msgCount,
                    Votes: votes,
                    LockedByUserId: lockedByUserId,
                    EnergyGrids: energyGrids,
                    FishingEfforts: fishingEfforts,
                    ShippingSafetyZones: shippingSafetyZones
                );

                var idx = _plans.FindIndex(e => e.PlanId == id);
                if (idx >= 0)
                    _plans[idx] = entry;
                else
                    _plans.Add(entry);
            }

            // Plan data changed — any cached geometry/finalised-plan projection may now be stale.
            ClearGeometryCaches();
            RebuildEnergyGridRegistry();

            _plans.Sort((a, b) =>
            {
                var sp = a.State.CompareTo(b.State);
                if (sp != 0) return sp;
                var dp = a.StartDate.CompareTo(b.StartDate);
                return dp != 0 ? dp : a.PlanId.CompareTo(b.PlanId);
            });
        }

        ApprovePlansWithAllVotes();

        // Source output must be in place before the CEL rows are turned into Production/Wasted.
        ApplyEnergyOutputUpdates(payload);
        ApplyEnergySimulationUpdates(payload);

        // Purely client-computed (no server tick drives this), so re-derive every message; cheap
        // no-op unless the implemented-plan set or the current month actually changed.
        RecomputeLayerMetricsIfNeeded();
    }

    private void MergePlanMessages(int planId, IEnumerable<PlanMessage> incoming)
    {
        if (!_planMessagesByPlanId.TryGetValue(planId, out var existing))
        {
            existing = new List<PlanMessage>();
            _planMessagesByPlanId[planId] = existing;
        }

        foreach (var message in incoming)
        {
            var duplicate = existing.Any(e => GenericUtils.IsSameMessage(e, message));
            if (!duplicate)
                existing.Add(message);
        }

        existing.Sort((a, b) =>
        {
            var at = a.SentAt ?? DateTime.MinValue;
            var bt = b.SentAt ?? DateTime.MinValue;
            var t = at.CompareTo(bt);
            if (t != 0) return t;
            return a.Sequence.CompareTo(b.Sequence);
        });
    }

    // ── Display helpers ────────────────────────────────────────────────────────
    public string MonthToDate(int month)
    {
        // Clamp months to prevent DateTime overflow (valid range: years 1-9999)
        var clampedMonth = Math.Clamp(month, -120000, 120000);
        try
        {
            var d = new DateTime(GameStartYear, 1, 1).AddMonths(clampedMonth);
            return d.ToString("MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return $"Month {month}";
        }
    }

    /// <summary>
    /// Resolves the colour representing a plan's owning country/team. Country ids 1 and 2 are the
    /// special Admin and Region Manager "teams" (not real countries), always shown in hot pink
    /// regardless of any Country entry — same convention used by the Plans list's row indicator
    /// and lock icon. Any other id resolves to that country's own colour, falling back to a
    /// neutral grey if unknown.
    /// </summary>
    public string GetPlanCountryColor(int countryId) =>
        countryId is 1 or 2
            ? "#ff69b4"
            : Countries.FirstOrDefault(c => c.Id == countryId)?.Color ?? "#6c757d";

    public int TotalMonths => GameEndMonth > 0 ? GameEndMonth : GameEndYear > 0 ? (GameEndYear - GameStartYear) * 12 : 0;

    // ── Reset (navigate home) ──────────────────────────────────────────────────
    /// <summary>
    /// Stops the WebSocket and clears all game data so the next session can
    /// start completely fresh. Call before navigating back to the Home page.
    /// </summary>
    public async Task ResetAsync()
    {
        await _ws.StopAsync();

        LayerEntries.Clear();
        MapLayerSnapshots.Clear();
        EezPolygons        = [];
        WikiBaseUrl        = "";
        GameStartYear      = 2000;
        GameEndMonth       = 0;
        GameEndYear        = 0;

        GameCurrentMonth = 0;
        GameState        = "";
        EraTimeLeft      = 0;
        EraRealTimes     = new int[ERA_COUNT];

        _plans.Clear();
        _planMessagesByPlanId.Clear();
        _nextPlanMessageSequence = 1;
        _objectives.Clear();
        _rasterAtMonthCache.Clear();
        ResetEnergyState();
        ResetLayerMetricsState();

        DependencyGroups  = [];
        DependencyLinks   = [];
        _restrictions.Clear();
        AvailablePolicies = [];

        _uiState.Reset();
        await _apiClient.LogOff();

        IsGameDataLoaded = false;
    }

    // ── Data load status ───────────────────────────────────────────────────────
    /// <summary>True if game config has been loaded at least once in this circuit.</summary>
    public bool IsGameDataLoaded { get; set; } = false;

    /// <summary>
    /// Loads and caches all game configuration + map layer payloads once per circuit.
    /// Subsequent calls are no-ops. Loading logic lives in GameSessionService.Loader.cs.
    /// </summary>
    public async Task EnsureInitializedAsync(
        MspApiClient apiClient,
        UserSessionService userSessionService,
        Func<string, Task>? reportStatus = null)
    {
        if (IsGameDataLoaded) return;

        await _initGate.WaitAsync();
        try
        {
            if (IsGameDataLoaded) return;
            await LoadInitialStateAsync(apiClient, userSessionService, reportStatus);
            IsGameDataLoaded = true;
        }
        finally
        {
            _initGate.Release();
        }
    }

    // ── Geometry caches for plan calculations ──────────────────────────────────
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<ParsedLayerGeometry>> _parsedLayerGeometryCache = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<ParsedLayerGeometry>> _projectedGeometryCache   = new();
    private readonly Dictionary<(int StartDate, int PlanId), PlanProjection> _finalizedPlanProjectionCache = [];
    private readonly Dictionary<int, PlanProjection> _viewingTimeProjectionCache   = [];
    private PlanProjection? _implementedPlansProjectionCache;

    // ── Historical raster cache (GameTimeView's "viewing time" picker) ─────────
    private readonly Dictionary<(string LayerId, int Month), (string ImageData, double[][] ProjBounds)> _rasterAtMonthCache = [];

    /// <summary>
    /// Increments every time the geometry/plan-projection caches are invalidated (see
    /// <see cref="ClearGeometryCaches"/>). Lets map components cheaply detect that the "now"
    /// world state (see <see cref="GetImplementedPlansProjection"/>) may have changed — e.g. a
    /// plan just became implemented — without re-querying plan data on every WS tick.
    /// </summary>
    public int GeometryCacheVersion { get; private set; }

    /// <summary>
    /// Parses and caches layer geometry from MapLayerSnapshots.
    /// <summary>
    /// Parses and caches layer geometry from MapLayerSnapshots.
    /// Returns cached data if available. Safe to call from several threads.
    /// </summary>
    public List<ParsedLayerGeometry> GetParsedLayerGeometries(string layerId)
    {
        if (_parsedLayerGeometryCache.TryGetValue(layerId, out var cached))
            return cached;

        // Only a completely parsed list may be cached: other threads read it as soon as it is.
        return _parsedLayerGeometryCache.GetOrAdd(layerId, ParseLayerGeometries(layerId));
    }

    private List<ParsedLayerGeometry> ParseLayerGeometries(string layerId)
    {
        var parsed = new List<ParsedLayerGeometry>();

        var snapshot = MapLayerSnapshots.FirstOrDefault(s => string.Equals(s.LayerId, layerId, StringComparison.OrdinalIgnoreCase));
        if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.VectorGeometriesJson))
            return parsed;

        try
        {
            using var document = JsonDocument.Parse(snapshot.VectorGeometriesJson);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return parsed;

            foreach (var element in document.RootElement.EnumerateArray())
            {
                if (!element.TryGetProperty("geometry", out var geometryElement) || geometryElement.ValueKind != JsonValueKind.Array)
                    continue;

                var coordinates = new List<double[]>();
                foreach (var pointElement in geometryElement.EnumerateArray())
                {
                    if (pointElement.ValueKind != JsonValueKind.Array || pointElement.GetArrayLength() < 2) continue;
                    if (pointElement[0].ValueKind != JsonValueKind.Number || pointElement[1].ValueKind != JsonValueKind.Number) continue;
                    coordinates.Add([pointElement[0].GetDouble(), pointElement[1].GetDouble()]);
                }
                if (coordinates.Count == 0) continue;

                var featureId = "";
                if (element.TryGetProperty("id", out var idElement))
                    featureId = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() ?? "" : idElement.ToString();

                var typeIndex = 0;
                IReadOnlyList<int>? typeIndices = null;
                if (element.TryGetProperty("type", out var typeElement))
                {
                    if (typeElement.ValueKind == JsonValueKind.Number)
                        typeIndex = typeElement.GetInt32();
                    else if (typeElement.ValueKind == JsonValueKind.String)
                    {
                        int.TryParse(typeElement.GetString(), out typeIndex);
                        typeIndices = GeometryTypes.Parse(typeElement.GetString());
                    }
                }

                parsed.Add(new ParsedLayerGeometry(featureId, typeIndex, coordinates,
                    ConversionUtils.GetStringProp(element, "persistent") ?? "",
                    ConversionUtils.GetIntProp(element, "country"),
                    typeIndices));
            }
        }
        catch { /* Ignore malformed cached geometry */ }

        return parsed;
    }

    /// <summary>
    /// Plans are ordered by start month and then id, as in Unity. A plan that isn't saved yet (id 0)
    /// comes after every existing plan in its month.
    /// </summary>
    private static bool PlanPrecedes(Plan other, int startDate, int planId)
    {
        var id = planId > 0 ? planId : int.MaxValue;
        return other.PlanId != planId && (other.StartDate < startDate || (other.StartDate == startDate && other.PlanId < id));
    }

    /// <summary>The plans a later plan builds on: those before it that left Design and weren't archived.</summary>
    private IEnumerable<Plan> GetFinalisedPlansBefore(int startDate, int planId) =>
        // A copy, as server updates change the list on a background thread.
        _plans.ToArray()
            .Where(p => Utils.PlanCalculations.PlanStates.IsFinalisedPlanState(p.State) && PlanPrecedes(p, startDate, planId))
            .OrderBy(p => p.StartDate)
            .ThenBy(p => p.PlanId);

    private static string PersistentKey(string persistentId, string id) =>
        string.IsNullOrEmpty(persistentId) ? id : persistentId;

    /// <summary>The persistent ids a plan layer deletes or replaces.</summary>
    private static HashSet<string> SupersededIds(PlanLayerData planLayer)
    {
        var ids = new HashSet<string>(planLayer.DeletedPersistentIds, StringComparer.OrdinalIgnoreCase);
        foreach (var geo in planLayer.Geometry)
        {
            if (!string.IsNullOrEmpty(geo.PersistentId) && geo.PersistentId != geo.Id)
                ids.Add(geo.PersistentId);
        }
        return ids;
    }

    /// <summary>
    /// Returns a layer's geometry as a plan finds it: the base layer with the changes of every
    /// finalised plan before it (see <see cref="PlanPrecedes"/>). Results are cached.
    /// </summary>
    public List<ParsedLayerGeometry> GetProjectedLayerGeometries(string layerId, int startDate, int planId)
    {
        var cacheKey = $"{layerId}\x01{startDate}\x01{planId}";
        if (_projectedGeometryCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var projected = ApplyPlanGeometry(layerId, GetFinalisedPlansBefore(startDate, planId));
        _projectedGeometryCache[cacheKey] = projected;
        return projected;
    }

    /// <summary>A layer's base geometry with the changes of the given plans, applied in order.</summary>
    private List<ParsedLayerGeometry> ApplyPlanGeometry(string layerId, IEnumerable<Plan> plans)
    {
        var geometries = GetParsedLayerGeometries(layerId).ToList();

        foreach (var plan in plans)
        {
            var planLayer = plan.Layers.FirstOrDefault(l =>
                string.Equals(l.OriginalLayerId, layerId, StringComparison.OrdinalIgnoreCase));
            if (planLayer is null) continue;

            var superseded = SupersededIds(planLayer);
            geometries.RemoveAll(g => superseded.Contains(PersistentKey(g.PersistentId, g.FeatureId)));
            geometries.AddRange(planLayer.Geometry.Select(geo => new ParsedLayerGeometry(
                geo.Id, geo.TypeIndex, geo.Coordinates, geo.PersistentId, geo.Country, geo.TypeIndices)));
        }

        return geometries;
    }

    /// <summary>
    /// Builds the aggregated hide/add projection contributed by the given plans, across all layers
    /// those plans touch. Shared by <see cref="GetFinalizedPlansProjection"/> (a specific plan's
    /// time-cutoff context) and <see cref="GetImplementedPlansProjection"/> (the default "now" view).
    /// </summary>
    private PlanProjection BuildPlanProjection(IEnumerable<Plan> plans)
    {
        var hidden = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var added  = new List<PlanProjectionFeature>();

        foreach (var plan in plans)
        {
            foreach (var planLayer in plan.Layers)
            {
                if (string.IsNullOrEmpty(planLayer.OriginalLayerId)) continue;

                if (!hidden.TryGetValue(planLayer.OriginalLayerId, out var ids))
                    hidden[planLayer.OriginalLayerId] = ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                var superseded = SupersededIds(planLayer);
                ids.UnionWith(superseded);
                // An earlier plan's geometry that this one deletes or replaces must not be drawn either.
                added.RemoveAll(a => a.LayerId == planLayer.OriginalLayerId
                    && superseded.Contains(PersistentKey(a.PersistentId, a.Id)));

                var geoType = LayerEntries.FirstOrDefault(e => e.LayerId == planLayer.OriginalLayerId)?.GeoType ?? "";

                foreach (var geo in planLayer.Geometry)
                {
                    if (geo.Coordinates.Count > 0)
                        added.Add(new PlanProjectionFeature(planLayer.OriginalLayerId, geoType, geo.Id, geo.TypeIndex,
                            geo.Coordinates, geo.PersistentId, geo.Country));
                }
            }
        }

        return new PlanProjection(hidden, added);
    }

    /// <summary>
    /// Returns the aggregated hide/add projection contributed by every finalised plan before the given
    /// one, across all layers those plans touch. Used to render prior plans' world-state impact when a
    /// later plan is selected on the map.
    /// Cached per month and plan; invalidated whenever plan data changes (see <see cref="ApplyGameLatest"/>).
    /// </summary>
    public PlanProjection GetFinalizedPlansProjection(int startDate, int planId)
    {
        if (_finalizedPlanProjectionCache.TryGetValue((startDate, planId), out var cached))
            return cached;

        var projection = BuildPlanProjection(GetFinalisedPlansBefore(startDate, planId));
        _finalizedPlanProjectionCache[(startDate, planId)] = projection;
        return projection;
    }

    /// <summary>
    /// Returns the aggregated hide/add projection contributed by every already-IMPLEMENTED plan —
    /// i.e. the "now" world state. Server-side geometry storage keeps every plan's contributions
    /// separate forever (by design, so any point in time can be reconstructed), so the client is
    /// responsible for merging implemented plans' geometry onto the default (no plan selected) map
    /// view, the same way it already merges prior plans' geometry when viewing a later plan via
    /// <see cref="GetFinalizedPlansProjection"/>. This covers starting plans implemented at the end
    /// of the Setup phase just as much as plans implemented later during the simulation.
    /// Cached as a single snapshot; invalidated whenever plan data changes (see <see cref="ClearGeometryCaches"/>).
    /// </summary>
    public PlanProjection GetImplementedPlansProjection()
    {
        if (_implementedPlansProjectionCache is { } cached)
            return cached;

        var relevantPlans = _plans
            .Where(p => p.State == PlanState.IMPLEMENTED)
            .OrderBy(p => p.StartDate).ThenBy(p => p.PlanId);

        var projection = BuildPlanProjection(relevantPlans);
        _implementedPlansProjectionCache = projection;
        return projection;
    }

    /// <summary>
    /// Returns the aggregated hide/add projection representing world state as it actually was at
    /// <paramref name="viewingMonth"/> — i.e. only plans that have truly already been implemented
    /// (not merely "finalised" like <see cref="GetFinalizedPlansProjection"/>, which also counts
    /// in-progress CONSULTATION/APPROVAL/APPROVED plans) by that point. Used by GameTimeView's
    /// "viewing time" picker to rewind the default map view to a past month.
    /// Cached per month; invalidated whenever plan data changes (see <see cref="ClearGeometryCaches"/>).
    /// </summary>
    public PlanProjection GetViewingTimeProjection(int viewingMonth)
    {
        if (_viewingTimeProjectionCache.TryGetValue(viewingMonth, out var cached))
            return cached;

        var relevantPlans = _plans
            .Where(p => p.State == PlanState.IMPLEMENTED && p.StartDate <= viewingMonth)
            .OrderBy(p => p.StartDate).ThenBy(p => p.PlanId);

        var projection = BuildPlanProjection(relevantPlans);
        _viewingTimeProjectionCache[viewingMonth] = projection;
        return projection;
    }

    /// <summary>
    /// Fetches (and caches) a raster layer's rendered image as it was in <paramref name="month"/>,
    /// for GameTimeView's "viewing time" picker. Only <c>image_data</c>/<c>displayed_bounds</c> are
    /// re-fetched — the colour map/cutoff/interpolation settings on <see cref="MapLayerSnapshots"/>
    /// come from the layer's static config and don't vary by month, so they're reused as-is.
    /// Returns null if the layer isn't a known raster layer or the server returned no image.
    /// </summary>
    public async Task<(string ImageData, double[][] ProjBounds)?> GetRasterAtMonthAsync(string layerId, int month)
    {
        var cacheKey = (layerId, month);
        if (_rasterAtMonthCache.TryGetValue(cacheKey, out var cached))
            return cached;

        var layerName = LayerEntries.FirstOrDefault(e => e.LayerId == layerId)?.LayerName;
        if (string.IsNullOrEmpty(layerName))
            return null;

        var rasterRoot = await _apiClient.PostFormAsync("Layer/GetRaster",
            new[]
            {
                new KeyValuePair<string, string>("layer_name", layerName),
                new KeyValuePair<string, string>("month", month.ToString()),
            });
        var rasterPayload = ConversionUtils.GetPayload(rasterRoot);

        if (!rasterPayload.TryGetProperty("image_data", out var imgData) ||
            imgData.GetString() is not string b64 ||
            !rasterPayload.TryGetProperty("displayed_bounds", out var bb) ||
            bb.ValueKind != JsonValueKind.Array ||
            bb.GetArrayLength() != 2)
            return null;

        double[][] bounds =
        [
            [ bb[0][0].GetDouble(), bb[0][1].GetDouble() ],
            [ bb[1][0].GetDouble(), bb[1][1].GetDouble() ]
        ];

        var result = (b64, bounds);
        _rasterAtMonthCache[cacheKey] = result;
        return result;
    }

    /// <summary>Clears geometry caches. Call when layer data is updated to force re-parsing.</summary>
    public void ClearGeometryCaches()
    {
        _parsedLayerGeometryCache.Clear();
        _projectedGeometryCache.Clear();
        _zoneOwnerCache.Clear();
        _finalizedPlanProjectionCache.Clear();
        _viewingTimeProjectionCache.Clear();
        _implementedPlansProjectionCache = null;
        GeometryCacheVersion++;
    }

    // ── Disposal ───────────────────────────────────────────────────────────────
    public async ValueTask DisposeAsync()
    {
        //await _apiClient.LogOff();
        _ws.MessageReceived -= OnWsMessage;
        _initGate.Dispose();
    }
}
