using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using MSPChallenge_Client_Browser.Utils;
using MSPChallenge_Client_Browser.Utils.PlanCalculations;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

public partial class PlanDetailsSave : GameComponentBase, IDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private IWebHostEnvironment HostEnvironment { get; set; } = null!;
    [Inject] private WebSocketService WsService { get; set; } = null!;

    [Parameter] public string? EditName { get; set; }
    [Parameter] public string? EditDescription { get; set; }
    [Parameter] public int EditStartYear { get; set; }
    [Parameter] public int EditStartMonth { get; set; }
    [Parameter] public HashSet<string> EditPlanLayerIds { get; set; } = [];
    [Parameter] public HashSet<string> EditPolicyTypes { get; set; } = [];
    [Parameter] public FishingEffortDraft FishingDraft { get; set; } = new();
    [Parameter] public ShippingSafetyZoneDraft ShippingDraft { get; set; } = new();
    [Parameter] public EventCallback<string?> OnSaveError { get; set; }
    [Parameter] public EventCallback<bool> OnSavingChanged { get; set; }

    // ── Geometry editing state ────────────────────────────────────────────────
    private IJSObjectReference? _mapModule;
    private IReadOnlyDictionary<string, HashSet<string>> _geometryEdits = new Dictionary<string, HashSet<string>>();

    // ── Save state ────────────────────────────────────────────────────────────
    private TaskCompletionSource<bool>? _editWsConfirmationTcs;
    private string? _pendingBatchGuid;
    /// <summary>Completes with the server's error message, or null when the batch succeeded.</summary>
    private TaskCompletionSource<string?>? _batchResultTcs;
    private int _pendingCreatePlanCallId;
    private int _pendingSelectPlanId;

    protected override void OnInitialized()
    {
        base.OnInitialized();
        WsService.MessageReceived += OnWsMessageReceived;
    }

    private void OnWsMessageReceived(WsMessage msg)
    {
        // Signal save completion when Game/Latest arrives
        if (msg.HeaderName == "Game/Latest" && _editWsConfirmationTcs is { } confirmTcs)
        {
            confirmTcs.TrySetResult(true);
        }

        // Handle Batch/ExecuteBatch response to get new plan ID and select it
        if (msg.HeaderName == "Batch/ExecuteBatch" && !string.IsNullOrEmpty(_pendingBatchGuid))
        {
            try
            {
                using var doc = JsonDocument.Parse(msg.RawJson);
                var root = doc.RootElement;

                string? batchGuid = null;
                if (root.TryGetProperty("header_data", out var headerData) &&
                    headerData.TryGetProperty("batch_guid", out var guidProp))
                {
                    batchGuid = guidProp.GetString();
                }

                if (batchGuid == _pendingBatchGuid && root.TryGetProperty("success", out var success) &&
                    success.ValueKind == JsonValueKind.False)
                {
                    // Outside production the message is followed by a stack trace.
                    var message = root.TryGetProperty("message", out var messageProp) ? messageProp.GetString() : null;
                    _pendingBatchGuid = null;
                    _batchResultTcs?.TrySetResult(message?.Split('\n')[0].Trim() ?? "Unknown reason");
                }
                else if (batchGuid == _pendingBatchGuid && msg.Payload.ValueKind == JsonValueKind.Object &&
                         msg.Payload.TryGetProperty("results", out var results))
                {
                    foreach (var result in results.EnumerateArray())
                    {
                        if (result.TryGetProperty("call_id", out var callIdProp) &&
                            callIdProp.GetInt32() == _pendingCreatePlanCallId &&
                            result.TryGetProperty("payload", out var payloadProp))
                        {
                            var planIdStr = payloadProp.GetString();
                            if (int.TryParse(planIdStr, out var newPlanId))
                            {
                                _pendingSelectPlanId = newPlanId;
                                if (HostEnvironment.IsDevelopment())
                                    Console.WriteLine($"[PlanDetailsSave] New plan ID from batch: {newPlanId}");
                                break;
                            }
                        }
                    }
                    _pendingBatchGuid = null;
                    _batchResultTcs?.TrySetResult(null);
                }
            }
            catch (Exception ex)
            {
                if (HostEnvironment.IsDevelopment())
                    Console.WriteLine($"[PlanDetailsSave] Error parsing Batch/ExecuteBatch: {ex.Message}");
            }
        }

        // Once plan data arrives via Game/Latest, select the newly created plan
        if (_pendingSelectPlanId != 0)
        {
            var newPlan = GameSessionService.Plans.FirstOrDefault(p => p.PlanId == _pendingSelectPlanId);
            if (newPlan is not null)
            {
                GameUIStateService.SelectedPlanId = _pendingSelectPlanId;
                GameSessionService.NotifyChanged();
                _pendingSelectPlanId = 0;
                if (HostEnvironment.IsDevelopment())
                    Console.WriteLine($"[PlanDetailsSave] Selected new plan {GameUIStateService.SelectedPlanId}");
            }
        }
    }

    public void Dispose()
    {
        WsService.MessageReceived -= OnWsMessageReceived;
    }

    public void SetMapModule(IJSObjectReference? mapModule)
    {
        _mapModule = mapModule;
    }

    /// <summary>The edited layers, each with the world-state features deleted on it.</summary>
    public void SetGeometryEdits(IReadOnlyDictionary<string, HashSet<string>> geometryEdits)
    {
        _geometryEdits = geometryEdits;
    }

    public void ClearCaches()
    {
        GameSessionService.ClearGeometryCaches();
    }

    public async Task<bool> SavePlanAsync()
    {
        var isNewPlan = GameUIStateService.SelectedPlanId == 0;
        var plan = isNewPlan ? null : GameSessionService.Plans.FirstOrDefault(p => p.PlanId == GameUIStateService.SelectedPlanId);

        if (!isNewPlan && plan is null)
        {
            await OnSaveError.InvokeAsync("Plan not found.");
            return false;
        }

        await OnSavingChanged.InvokeAsync(true);

        try
        {
            if (HostEnvironment.IsDevelopment())
            {
                Console.WriteLine($"[SavePlanAsync] Starting - IsNewPlan: {isNewPlan}, PlanId: {GameUIStateService.SelectedPlanId}, EditedLayers: {string.Join(", ", _geometryEdits.Keys)}");
            }

            var requests = new List<object>();
            var callId = 1;

            // ── For new plans: POST Plan/Post in group 1 ──────────────────
            int createPlanCallId = -1;
            if (isNewPlan)
            {
                createPlanCallId = callId++;
                requests.Add(new
                {
                    call_id = createPlanCallId,
                    endpoint = "api/Plan/Post",
                    endpoint_data = JsonSerializer.Serialize(new { country = UserSessionService.User.Country.Id }),
                    group = 1,
                });
            }

            // Helper: plan ID value (object: !Ref string for new, int for existing)
            object planIdVal = isNewPlan ? (object)$"!Ref:{createPlanCallId}" : (object)GameUIStateService.SelectedPlanId!.Value;

            // ── Name, description, date (group 5) ─────────────────────────
            requests.Add(new
            {
                call_id = callId++,
                endpoint = "api/Plan/Name",
                endpoint_data = JsonSerializer.Serialize(new
                {
                    id = planIdVal,
                    name = EditName ?? string.Empty,
                }),
                group = 5,
            });
            requests.Add(new
            {
                call_id = callId++,
                endpoint = "api/Plan/Description",
                endpoint_data = JsonSerializer.Serialize(new
                {
                    id = planIdVal,
                    description = string.IsNullOrEmpty(EditDescription) ? " " : EditDescription,
                }),
                group = 5,
            });

            // StartDate is stored as month-offset from game start year
            var startMonthOffset = (EditStartYear - GameSessionService.GameStartYear) * 12 + EditStartMonth - 1;
            requests.Add(new
            {
                call_id = callId++,
                endpoint = "api/Plan/Date",
                endpoint_data = JsonSerializer.Serialize(new
                {
                    id = planIdVal,
                    date = startMonthOffset,
                }),
                group = 5,
            });

            // ── Fishing policy (group 5) ──────────────────────────────────
            if (EditPolicyTypes.Contains("fishing"))
            {
                requests.Add(new
                {
                    call_id = callId++,
                    endpoint = "api/Plan/SetGeneralPolicyData",
                    endpoint_data = JsonSerializer.Serialize(new
                    {
                        plan_id = planIdVal,
                        policy_data = JsonSerializer.Serialize(new { policy_type = "fishing" }),
                    }),
                    group = 5,
                });

                var fishingPlan = (plan ?? new Plan()) with { StartDate = startMonthOffset };
                var fishingValues = GameSessionService.BuildFishingValues(fishingPlan, FishingDraft);
                requests.Add(new
                {
                    call_id = callId++,
                    endpoint = "api/Plan/Fishing",
                    endpoint_data = JsonSerializer.Serialize(new
                    {
                        plan = planIdVal,
                        fishing_values = fishingValues.Select(v => new
                        {
                            country_id = v.CountryId,
                            gear_type = v.GearType,
                            effort_weight = v.EffortWeight,
                        }),
                    }),
                    group = 5,
                });

                var approvalCountries = GameSessionService.GetFishingApprovalCountries(
                    plan?.Country ?? UserSessionService.User.Country.Id, fishingValues);
                if (approvalCountries.Count > 0)
                {
                    requests.Add(new
                    {
                        call_id = callId++,
                        endpoint = "api/Plan/AddApproval",
                        endpoint_data = JsonSerializer.Serialize(new { id = planIdVal, countries = approvalCountries }),
                        group = 5,
                    });
                }
            }
            else if (plan?.PolicyTypes.Contains("fishing") == true)
            {
                requests.Add(new
                {
                    call_id = callId++,
                    endpoint = "api/Plan/DeleteGeneralPolicy",
                    endpoint_data = JsonSerializer.Serialize(new { plan_id = planIdVal, policy_type = "fishing" }),
                    group = 5,
                });
                requests.Add(new
                {
                    call_id = callId++,
                    endpoint = "api/Plan/DeleteFishing",
                    endpoint_data = JsonSerializer.Serialize(new { plan = planIdVal }),
                    group = 5,
                });
            }

            // ── Shipping safety zones (group 5) ───────────────────────────
            var hasShipping = EditPolicyTypes.Contains("shipping");
            var hadShipping = plan?.PolicyTypes.Contains("shipping") == true;
            if (hasShipping || hadShipping)
            {
                requests.Add(new
                {
                    call_id = callId++,
                    endpoint = hasShipping ? "api/Plan/SetGeneralPolicyData" : "api/Plan/DeleteGeneralPolicy",
                    endpoint_data = hasShipping
                        ? JsonSerializer.Serialize(new
                        {
                            plan_id = planIdVal,
                            policy_data = JsonSerializer.Serialize(new { policy_type = "shipping" }),
                        })
                        : JsonSerializer.Serialize(new { plan_id = planIdVal, policy_type = "shipping" }),
                    group = 5,
                });

                var zones = hasShipping
                    ? GameSessionService.BuildShippingZoneSettings(
                        (plan ?? new Plan()) with { StartDate = startMonthOffset }, ShippingDraft, EditPlanLayerIds)
                    : [];
                requests.Add(new
                {
                    call_id = callId++,
                    endpoint = "api/Plan/SetRestrictionAreas",
                    endpoint_data = JsonSerializer.Serialize(new
                    {
                        plan_id = planIdVal,
                        settings = zones.Select(z => new
                        {
                            layer_id = int.Parse(z.LayerId),
                            entity_type_id = z.TypeId,
                            team_id = z.CountryId,
                            restriction_size = z.RestrictionSize,
                        }),
                    }),
                    group = 5,
                });
            }

            // ── Layer changes ─────────────────────────────────────────────
            var originalLayerIds = plan?.Layers
                                        .Select(l => l.OriginalLayerId)
                                        .ToHashSet(StringComparer.OrdinalIgnoreCase)
                                   ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var layersToAdd = EditPlanLayerIds.Except(originalLayerIds, StringComparer.OrdinalIgnoreCase).ToList();
            var layersToRemove = plan is not null
                ? originalLayerIds.Except(EditPlanLayerIds).ToList()
                : new List<string>();

            var newLayerCallIds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var lid in layersToAdd)
            {
                if (!int.TryParse(lid, out var layerIdInt)) continue;
                var layerCallId = callId++;
                newLayerCallIds[lid] = layerCallId;
                requests.Add(new
                {
                    call_id = layerCallId,
                    endpoint = "api/Plan/Layer",
                    endpoint_data = JsonSerializer.Serialize(new { id = planIdVal, layerid = layerIdInt }),
                    group = 3,
                });
            }

            var planLayerIdByOriginal = plan?.Layers
                .ToDictionary(l => l.OriginalLayerId, l => l.LayerId, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var lid in layersToRemove)
            {
                if (!planLayerIdByOriginal.TryGetValue(lid, out var plId)) continue;
                if (!int.TryParse(plId, out var plIdInt)) continue;
                requests.Add(new
                {
                    call_id = callId++,
                    endpoint = "api/Plan/DeleteLayer",
                    endpoint_data = JsonSerializer.Serialize(new { id = plIdInt }),
                    group = 3,
                });
            }

            // ── Geometry changes, per edited layer still in the plan ──────
            foreach (var (editedLayerId, deletedWorldStateIds) in _geometryEdits
                         .Where(edit => EditPlanLayerIds.Contains(edit.Key))
                         .ToList())
            {
                // ── Fetch overlay features from JS ────────────────────────────
                OverlayFeatureDto[]? overlayItems = null;
                if (_mapModule is not null)
                {
                    if (HostEnvironment.IsDevelopment())
                        Console.WriteLine($"[SavePlanAsync] Fetching overlay features for layer {editedLayerId}...");

                    try
                    {
                        var overlayJson = await _mapModule.InvokeAsync<string>(
                            "getOverlayFeaturesJson",
                            editedLayerId);

                        if (HostEnvironment.IsDevelopment())
                            Console.WriteLine($"[SavePlanAsync] Received overlay JSON ({overlayJson?.Length ?? 0} chars)");

                        if (!string.IsNullOrEmpty(overlayJson))
                        {
                            overlayItems = JsonSerializer.Deserialize<OverlayFeatureDto[]>(
                                overlayJson,
                                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });

                            if (HostEnvironment.IsDevelopment())
                                Console.WriteLine($"[SavePlanAsync] Deserialized {overlayItems?.Length ?? 0} overlay items");
                        }
                    }
                    catch (TaskCanceledException tcex)
                    {
                        if (HostEnvironment.IsDevelopment())
                        {
                            Console.WriteLine($"[SavePlanAsync] JS call was canceled!");
                            Console.WriteLine($"[SavePlanAsync] TaskCanceledException: {tcex.Message}");
                            Console.WriteLine($"[SavePlanAsync] Stack: {tcex.StackTrace}");
                        }
                        throw;
                    }
                    catch (Exception jsEx)
                    {
                        if (HostEnvironment.IsDevelopment())
                        {
                            Console.WriteLine($"[SavePlanAsync] JS call failed: {jsEx.GetType().Name}");
                            Console.WriteLine($"[SavePlanAsync] Message: {jsEx.Message}");
                        }
                        throw;
                    }
                }

                // ── Geometry changes (groups 5 / 10) ─────────────────────────
                if (overlayItems is not null)
                {
                    var planLayer = plan?.Layers.FirstOrDefault(l =>
                        string.Equals(l.OriginalLayerId, editedLayerId, StringComparison.OrdinalIgnoreCase));

                    // planLayerVal: object (!Ref string for new layers, int for existing)
                    object? planLayerVal = null;
                    if (planLayer is not null && int.TryParse(planLayer.LayerId, out var existingLayerIdInt))
                        planLayerVal = existingLayerIdInt;
                    else if (newLayerCallIds.TryGetValue(editedLayerId, out var newLcid))
                        planLayerVal = $"!Ref:{newLcid}";

                    if (planLayerVal is not null)
                    {
                        var planOwnGeo = new Dictionary<string, PlanGeometryItem>(StringComparer.OrdinalIgnoreCase);
                        if (planLayer is not null)
                            foreach (var g in planLayer.Geometry) planOwnGeo[g.Id] = g;

                        // For new plans the world state is empty (plan.StartDate == 0 default), use offset
                        int planStartDate = plan?.StartDate ?? startMonthOffset;
                        var worldState = GameSessionService.GetProjectedLayerGeometries(editedLayerId, planStartDate, plan?.PlanId ?? 0);
                        var worldStateMap = new Dictionary<string, ParsedLayerGeometry>(StringComparer.OrdinalIgnoreCase);
                        foreach (var g in worldState) worldStateMap[g.FeatureId] = g;

                        var overlayIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var planCountry = plan?.Country ?? UserSessionService.User.Country.Id;

                        foreach (var item in overlayItems)
                        {
                            overlayIds.Add(item.FeatureId);

                            if (item.WorldStateId is not null)
                            {
                                // World-state feature — create plan geometry via POST + Data
                                double[][]? origCoords = item.OriginalCoords;
                                string? origTypes = null;

                                // Always try to get original data from world state
                                var originalCountry = item.OriginalCountry ?? 0;
                                if (worldStateMap.TryGetValue(item.WorldStateId, out var wsGeo))
                                {
                                    if (origCoords is null)
                                        origCoords = wsGeo.Coordinates.Select(c => new[] { c[0], c[1] }).ToArray();
                                    origTypes = wsGeo.Types;
                                    if (originalCountry <= 0)
                                        originalCountry = wsGeo.Country;
                                }

                                var coordsChanged = origCoords is null || GeometryUtils.CoordsChanged(item.Coords, origCoords);
                                var typeChanged = origTypes is not null && item.Types != origTypes;
                                var countryChanged = item.Country > 0 && item.Country != originalCountry;

                                // Skip only if NEITHER coords, type NOR owner changed
                                if (!coordsChanged && !typeChanged && !countryChanged)
                                    continue;

                                // -1 means no owner
                                var owner = item.Country > 0 ? item.Country : originalCountry > 0 ? originalCountry : -1;

                                object persistentVal = int.TryParse(item.WorldStateId, out var wsInt)
                                    ? (object)wsInt : item.WorldStateId;
                                var geoCallId = callId++;
                                requests.Add(new
                                {
                                    call_id = geoCallId,
                                    endpoint = "api/Geometry/Post",
                                    endpoint_data = JsonSerializer.Serialize(new
                                    {
                                        geometry = JsonSerializer.Serialize(item.Coords),
                                        country = owner,
                                        layer = planLayerVal,
                                        plan = planIdVal,
                                        persistent = persistentVal,
                                    }),
                                    group = 5,
                                });
                                requests.Add(new
                                {
                                    call_id = callId++,
                                    endpoint = "api/Geometry/Data",
                                    endpoint_data = JsonSerializer.Serialize(new
                                    {
                                        id = $"!Ref:{geoCallId}",
                                        data = "{}",
                                        type = item.Types,
                                    }),
                                    group = 10,
                                });
                            }
                            else if (planOwnGeo.TryGetValue(item.FeatureId, out var planGeo))
                            {
                                // Existing plan geometry — update if coordinates, type or owner changed
                                var origCoords = planGeo.Coordinates.Select(c => new[] { c[0], c[1] }).ToArray();
                                var coordsChanged = GeometryUtils.CoordsChanged(item.Coords, origCoords);
                                var typeChanged = item.Types != planGeo.Types;
                                var countryChanged = item.Country > 0 && item.Country != planGeo.Country;

                                if (!coordsChanged && !typeChanged && !countryChanged) continue;

                                object featureIdVal = int.TryParse(item.FeatureId, out var fidInt)
                                    ? (object)fidInt : item.FeatureId;

                                // Geometry/Update sets both coordinates and owner
                                if (coordsChanged || countryChanged)
                                {
                                    requests.Add(new
                                    {
                                        call_id = callId++,
                                        endpoint = "api/Geometry/Update",
                                        endpoint_data = JsonSerializer.Serialize(new
                                        {
                                            id = featureIdVal,
                                            country = item.Country > 0 ? item.Country
                                                : planGeo.Country > 0 ? planGeo.Country : planCountry,
                                            geometry = JsonSerializer.Serialize(item.Coords),
                                        }),
                                        group = 5,
                                    });
                                }

                                // Update type if changed
                                if (typeChanged)
                                {
                                    requests.Add(new
                                    {
                                        call_id = callId++,
                                        endpoint = "api/Geometry/Data",
                                        endpoint_data = JsonSerializer.Serialize(new
                                        {
                                            id = featureIdVal,
                                            data = "{}",
                                            type = item.Types,
                                        }),
                                        group = 10,
                                    });
                                }
                            }
                            else
                            {
                                // New feature (TempId) — POST + Data
                                var geoCallId = callId++;
                                requests.Add(new
                                {
                                    call_id = geoCallId,
                                    endpoint = "api/Geometry/Post",
                                    endpoint_data = JsonSerializer.Serialize(new
                                    {
                                        geometry = JsonSerializer.Serialize(item.Coords),
                                        country = item.Country > 0 ? item.Country : planCountry,
                                        layer = planLayerVal,
                                        plan = planIdVal,
                                    }),
                                    group = 5,
                                });
                                requests.Add(new
                                {
                                    call_id = callId++,
                                    endpoint = "api/Geometry/Data",
                                    endpoint_data = JsonSerializer.Serialize(new
                                    {
                                        id = $"!Ref:{geoCallId}",
                                        data = "{}",
                                        type = item.Types,
                                    }),
                                    group = 10,
                                });
                            }
                        }

                        // Deleted plan-own geometry
                        foreach (var (geomId, _) in planOwnGeo)
                        {
                            if (overlayIds.Contains(geomId)) continue;
                            object featureIdVal = int.TryParse(geomId, out var gidInt)
                                ? (object)gidInt : geomId;
                            requests.Add(new
                            {
                                call_id = callId++,
                                endpoint = "api/Geometry/Delete",
                                endpoint_data = JsonSerializer.Serialize(new { id = featureIdVal }),
                                group = 4,
                            });
                        }

                        // Deleted world-state features
                        foreach (var wsId in deletedWorldStateIds)
                        {
                            bool replaced = overlayItems.Any(o =>
                                string.Equals(o.WorldStateId, wsId, StringComparison.OrdinalIgnoreCase));
                            if (replaced) continue;

                            object wsIdVal = int.TryParse(wsId, out var wsInt2)
                                ? (object)wsInt2 : wsId;
                            requests.Add(new
                            {
                                call_id = callId++,
                                endpoint = "api/Geometry/MarkForDelete",
                                endpoint_data = JsonSerializer.Serialize(new
                                {
                                    id = wsIdVal,
                                    plan = planIdVal,
                                    layer = planLayerVal,
                                }),
                                group = 4,
                            });
                        }

                        // Restored world-state features (previously deleted, now undeleted)
                        if (planLayer is not null)
                        {
                            var currentlyDeletedIds = planLayer.DeletedPersistentIds ?? [];
                            foreach (var deletedId in currentlyDeletedIds)
                            {
                                // If this ID was in plan's deletedIds but is NOT in our current deletedWorldStateIds,
                                // it means the user restored it in this edit session
                                if (!deletedWorldStateIds.Contains(deletedId))
                                {
                                    object wsIdVal = int.TryParse(deletedId, out var wsInt3)
                                        ? (object)wsInt3 : deletedId;
                                    requests.Add(new
                                    {
                                        call_id = callId++,
                                        endpoint = "api/Geometry/UnmarkForDelete",
                                        endpoint_data = JsonSerializer.Serialize(new
                                        {
                                            id = wsIdVal,
                                            plan = planIdVal,
                                        }),
                                        group = 4,
                                    });
                                }
                            }
                        }
                    }
                }
            }

            // ── Send the single batch ─────────────────────────────────────
            var batchJson = JsonSerializer.Serialize(requests);
            var batchGuid = Guid.NewGuid().ToString();

            if (HostEnvironment.IsDevelopment())
            {
                Console.WriteLine($"[SavePlanAsync] Sending batch with {requests.Count} requests");
                Console.WriteLine($"[SavePlanAsync] Batch JSON length: {batchJson.Length} chars");
                Console.WriteLine($"[SavePlanAsync] Batch GUID: {batchGuid}");
            }

            // Registered before sending, as the result can arrive before the POST returns.
            var batchResult = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            _batchResultTcs = batchResult;
            _pendingBatchGuid = batchGuid;
            _pendingCreatePlanCallId = createPlanCallId;

            await ApiClient.PostFormAsync(
                "Batch/ExecuteBatch",
                new[]
                {
                    new KeyValuePair<string, string>("country_id", UserSessionService.User.Country.Id.ToString()),
                    new KeyValuePair<string, string>("user_id", UserSessionService.User.Id.ToString()),
                    new KeyValuePair<string, string>("batch_guid", batchGuid),
                    new KeyValuePair<string, string>("requests", batchJson),
                });

            if (HostEnvironment.IsDevelopment())
                Console.WriteLine("[SavePlanAsync] Batch POST completed, waiting for WS confirmation...");

            // The POST only queues the batch; its outcome arrives over the WebSocket.
            if (await Task.WhenAny(batchResult.Task, Task.Delay(10_000)) == batchResult.Task &&
                await batchResult.Task is { } batchError)
            {
                throw new MspApiException($"The server rejected the changes: {batchError}");
            }

            // Batch executed — wait for the updated data (up to 10 s)
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _editWsConfirmationTcs = tcs;

            var completedTask = await Task.WhenAny(tcs.Task, Task.Delay(10_000));

            if (HostEnvironment.IsDevelopment())
            {
                if (completedTask == tcs.Task)
                    Console.WriteLine("[SavePlanAsync] WS confirmation received");
                else
                    Console.WriteLine("[SavePlanAsync] WS confirmation timeout");
            }

            // ── Unlock existing plan (separate call AFTER batch completes) ──
            if (!isNewPlan)
            {
                await ApiClient.PostFormAsync(
                    "Plan/Unlock",
                    new[]
                    {
                        new KeyValuePair<string, string>("id", GameUIStateService.SelectedPlanId.ToString()!),
                        new KeyValuePair<string, string>("force_unlock", "0"),
                        new KeyValuePair<string, string>("user", UserSessionService.User.Id.ToString()),
                    });
            }

            // Stop geometry editing if active
            if (_geometryEdits.Count > 0 && _mapModule is not null)
                await _mapModule.InvokeVoidAsync("stopGeometryEditing");

            _editWsConfirmationTcs = null;

            await OnSavingChanged.InvokeAsync(false);
            return true;
        }
        catch (Exception ex)
        {
            if (HostEnvironment.IsDevelopment())
            {
                Console.WriteLine($"[SavePlanAsync] EXCEPTION: {ex.GetType().Name}");
                Console.WriteLine($"[SavePlanAsync] Message: {ex.Message}");
                Console.WriteLine($"[SavePlanAsync] Stack: {ex.StackTrace}");
                if (ex.InnerException is not null)
                    Console.WriteLine($"[SavePlanAsync] Inner: {ex.InnerException.GetType().Name} - {ex.InnerException.Message}");
            }

            var errorMsg = HostEnvironment.IsDevelopment()
                ? $"Save failed: {ex.GetType().Name}: {ex.Message}"
                : $"Save failed: {ex.Message}";

            await OnSaveError.InvokeAsync(errorMsg);
            await OnSavingChanged.InvokeAsync(false);
            return false;
        }
    }
}
