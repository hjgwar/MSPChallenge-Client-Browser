using System.Collections.Concurrent;
using System.Text.Json;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;
using MSPChallenge_Client_Browser.Utils.PlanCalculations;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Partial class file for plan approval. Which countries must approve is decided by the client; the server
/// only stores the countries and their votes (and never removes a country).
/// </summary>
public partial class GameSessionService
{
    private const int BatchGroupPlanChange = 5;
    private const int BatchGroupVote = 6;
    private const int BatchGroupUnlock = 100;

    /// <summary>Plans this client voted "yes" on, to be approved once every required country has.</summary>
    private readonly ConcurrentDictionary<int, PlanActor> _awaitingApproval = new();

    public IReadOnlyList<int> GetFishingApprovalCountries(int ownerCountry, IReadOnlyCollection<PlanFishingEffort> values)
    {
        if (values.Count == 0) return [];

        var countries = FishingAllCountryApproval
            ? Countries.Select(c => c.Id)
            : values.Select(v => v.CountryId);

        // Ids 1 and 2 are the manager teams, not countries.
        return countries.Where(id => id > 2 && id != ownerCountry).Distinct().Order().ToList();
    }

    public IReadOnlyList<PlanApprovalRequirement> GetApprovalRequirements(Plan plan)
    {
        var reasons = GetLayerApprovalReasons(plan);

        foreach (var countryId in GetFishingApprovalCountries(plan.Country, plan.FishingEfforts))
        {
            AddApprovalReason(reasons, plan, countryId, FishingAllCountryApproval
                ? "Fishing effort was altered, which requires approval from all countries."
                : $"The fishing effort of {GetCountryDisplayName(countryId)} was altered.");
        }

        // The server never removes countries, so its list is only used where the calculation above falls
        // short: energy grids aren't calculated here, and map changes can't be placed without the EEZs.
        if (plan.PolicyTypes.Contains("energy") || !CanCalculateApprovals(plan))
        {
            foreach (var countryId in plan.Votes.Keys)
            {
                if (countryId != plan.Country)
                    reasons.TryAdd(countryId, []);
            }
        }

        return reasons
            .OrderBy(r => r.Key)
            .Select(r => new PlanApprovalRequirement(r.Key, GetCountryDisplayName(r.Key), r.Value))
            .ToList();
    }

    /// <summary>False when a plan changes the map but the EEZ geometry hasn't been loaded.</summary>
    public bool CanCalculateApprovals(Plan plan) => plan.Layers.Count == 0 || EezPolygons.Count > 0;

    public bool HasAllApprovals(Plan plan)
    {
        if (!CanCalculateApprovals(plan)) return false;

        var required = GetApprovalRequirements(plan);
        return required.Count > 0 && required.All(r => plan.Votes.TryGetValue(r.CountryId, out var vote) && vote == 1);
    }

    /// <summary>Casts (1 = yes, 0 = no, -1 = undecided) a country's vote on a plan.</summary>
    public async Task VoteOnPlanAsync(int planId, int countryId, int vote, PlanActor actor)
    {
        // Registered before sending, as the resulting update can arrive before the request returns.
        if (vote == 1)
            _awaitingApproval[planId] = actor;
        else
            _awaitingApproval.TryRemove(planId, out _);

        try
        {
            // A vote is silently ignored for a country the server doesn't list yet; re-adding is harmless.
            await PostBatchAsync(actor,
                ("api/Plan/AddApproval", new { id = planId, countries = new[] { countryId } }, BatchGroupPlanChange),
                ("api/Plan/Vote", new { plan = planId, country = countryId, vote }, BatchGroupVote),
                ("api/Plan/Message", new
                {
                    plan = planId,
                    team_id = actor.CountryId,
                    user_name = actor.UserName,
                    text = GetVoteMessage(countryId, vote, actor),
                }, BatchGroupPlanChange));
        }
        catch
        {
            _awaitingApproval.TryRemove(planId, out _);
            throw;
        }
    }

    /// <summary>The same wording as the Unity client's AP_Approval.</summary>
    private string GetVoteMessage(int countryId, int vote, PlanActor actor)
    {
        var onBehalfOf = "";
        if (countryId != actor.CountryId)
        {
            var color = Countries.FirstOrDefault(c => c.Id == countryId)?.Color ?? "";
            onBehalfOf = $" for {MessageMarkup.Colorize(GetCountryDisplayName(countryId), color)}";
        }

        return vote switch
        {
            1 => $"Approved the plan{onBehalfOf}.",
            0 => $"Disapproved the plan{onBehalfOf}.",
            _ => $"Retracted the previous approval state{onBehalfOf}.",
        };
    }

    public async Task SetPlanStateAsync(int planId, PlanState state, PlanActor actor)
    {
        // Fails when the plan is already locked, so only one client can change the state at a time.
        await _apiClient.PostFormAsync("Plan/Lock",
        [
            new("id", planId.ToString()),
            new("user", actor.UserId.ToString()),
        ]);

        var requests = new List<(string, object, int)>
        {
            ("api/Plan/Unlock", new { id = planId, force_unlock = 0, user = actor.UserId }, BatchGroupUnlock),
            ("api/Plan/Message", new
            {
                plan = planId,
                team_id = actor.CountryId,
                user_name = actor.UserName,
                text = $"Changed the plans status to: {PlanStates.PlanStateLabel(state)}",
            }, BatchGroupPlanChange),
            // The server expects the state's name; a number is read as a position in its database enum.
            ("api/Plan/SetState", new { id = planId, state = state.ToString(), user = actor.UserId }, BatchGroupPlanChange),
        };

        var plan = _plans.FirstOrDefault(p => p.PlanId == planId);
        if (state == PlanState.APPROVAL && plan is not null)
        {
            var countries = GetApprovalRequirements(plan).Select(r => r.CountryId).ToArray();
            if (countries.Length > 0)
                requests.Add(("api/Plan/AddApproval", new { id = planId, countries }, BatchGroupPlanChange));
        }

        await PostBatchAsync(actor, [.. requests]);
    }

    private void ApprovePlansWithAllVotes()
    {
        foreach (var (planId, actor) in _awaitingApproval)
        {
            var plan = _plans.FirstOrDefault(p => p.PlanId == planId);
            if (plan is null) continue;

            if (plan.State != PlanState.APPROVAL)
                _awaitingApproval.TryRemove(planId, out _);
            else if (plan.LockedByUserId == 0 && HasAllApprovals(plan) && _awaitingApproval.TryRemove(planId, out _))
                _ = ApproveAsync(planId, actor);
        }
    }

    private async Task ApproveAsync(int planId, PlanActor actor)
    {
        try
        {
            await SetPlanStateAsync(planId, PlanState.APPROVED, actor);
        }
        catch
        {
            // Typically locked by another client; try again if a later update still shows it pending.
            _awaitingApproval.TryAdd(planId, actor);
        }
    }

    private Task PostBatchAsync(PlanActor actor, params (string Endpoint, object Data, int Group)[] requests) =>
        _apiClient.PostFormAsync("Batch/ExecuteBatch",
        [
            new("country_id", actor.CountryId.ToString()),
            new("user_id", actor.UserId.ToString()),
            new("batch_guid", Guid.NewGuid().ToString()),
            new("requests", JsonSerializer.Serialize(requests.Select((r, i) => new
            {
                call_id = i + 1,
                endpoint = r.Endpoint,
                endpoint_data = JsonSerializer.Serialize(r.Data),
                group = r.Group,
            }))),
        ]);

    private string GetCountryDisplayName(int countryId) =>
        Countries.FirstOrDefault(c => c.Id == countryId)?.Name ?? $"Country {countryId}";

    private static void AddApprovalReason(Dictionary<int, List<string>> reasons, Plan plan, int countryId, string reason)
    {
        // Id 1 is the Admin team, which never has to approve; 2 is the Region Manager.
        if (countryId <= 1 || countryId == plan.Country) return;
        if (!reasons.TryGetValue(countryId, out var list))
            reasons[countryId] = list = [];
        if (!list.Contains(reason)) list.Add(reason);
    }

    /// <summary>
    /// Approval required by the plan's map changes, following Unity's Plan.CalculateRequiredApproval.
    /// </summary>
    private Dictionary<int, List<string>> GetLayerApprovalReasons(Plan plan)
    {
        const int regionManagerId = 2;
        var reasons = new Dictionary<int, List<string>>();
        var allCountriesReasons = new List<string>();
        var added = new List<(Layer? Layer, string Name, PlanGeometryItem Geometry)>();
        var removed = new List<(Layer? Layer, string Name, ParsedLayerGeometry Geometry)>();
        var dependsOnEez = false;

        void CheckTypes(Layer? layer, IReadOnlyList<int> types, string change)
        {
            foreach (var typeIndex in types)
            {
                var approval = GetApprovalForGeom(layer, typeIndex);
                var label = layer is not null && typeIndex >= 0 && typeIndex < layer.TypeDefs.Count
                    ? layer.TypeDefs[typeIndex].Label
                    : "";
                var subject = string.IsNullOrEmpty(label) ? "Geometry" : $"Geometry of type {label}";

                if (string.Equals(approval, "AreaManager", StringComparison.OrdinalIgnoreCase))
                {
                    AddApprovalReason(reasons, plan, regionManagerId,
                        $"{subject} was {change}, which requires approval from the Region Manager.");
                }
                else if (string.Equals(approval, "AllCountries", StringComparison.OrdinalIgnoreCase))
                {
                    dependsOnEez = true;
                    var reason = $"{subject} was {change}, which requires approval from all countries.";
                    if (!allCountriesReasons.Contains(reason)) allCountriesReasons.Add(reason);
                }
                else if (string.Equals(approval, "EEZ", StringComparison.OrdinalIgnoreCase))
                {
                    dependsOnEez = true;
                }
            }
        }

        foreach (var planLayer in plan.Layers)
        {
            var layerEntry = LayerEntries.FirstOrDefault(e => e.LayerId == planLayer.OriginalLayerId);
            var layerDisplayName = layerEntry?.DisplayName ?? planLayer.OriginalLayerId;

            if (planLayer.DeletedPersistentIds.Count > 0)
            {
                var existing = GetGeometryBeforePlan(planLayer.OriginalLayerId, plan);
                foreach (var deletedId in planLayer.DeletedPersistentIds)
                {
                    if (!existing.TryGetValue(deletedId, out var geom)) continue;
                    removed.Add((layerEntry, layerDisplayName, geom));
                    CheckTypes(layerEntry, geom.TypeIndices ?? [geom.TypeIndex], "removed");
                }
            }

            foreach (var geom in planLayer.Geometry)
            {
                added.Add((layerEntry, layerDisplayName, geom));
                CheckTypes(layerEntry, geom.TypeIndices ?? [geom.TypeIndex], "added or moved");
            }
        }

        // One EEZ- or all-countries-dependent type anywhere in the plan makes all new geometry count.
        if (dependsOnEez)
        {
            foreach (var (layer, name, geom) in added)
            {
                AddApprovalReason(reasons, plan, geom.Country,
                    $"Geometry belonging to {GetCountryDisplayName(geom.Country)} was added or altered on the {name} layer.");

                foreach (var countryId in GetOverlappingEezCountries(layer, geom.Coordinates))
                {
                    AddApprovalReason(reasons, plan, countryId,
                        $"Geometry on the {name} layer was added or altered in {GetCountryDisplayName(countryId)}'s EEZ.");
                }
            }
        }

        // The owner of removed geometry must approve, whatever its type.
        foreach (var (layer, name, geom) in removed)
        {
            var owner = geom.Country > 0 ? geom.Country : GetMainEezCountry(layer, geom.Coordinates);
            AddApprovalReason(reasons, plan, owner,
                $"Geometry belonging to {GetCountryDisplayName(owner)} was removed on the {name} layer.");
        }

        foreach (var country in Countries.Where(c => c.Id > 2))
        {
            foreach (var reason in allCountriesReasons)
                AddApprovalReason(reasons, plan, country.Id, reason);
        }

        return reasons;
    }

    /// <summary>
    /// A layer's geometry by persistent id as it was before <paramref name="plan"/>: the base layer,
    /// overlaid with every earlier non-deleted plan (as Unity's GetFirstInstancesOfPersisIDBeforePlan).
    /// </summary>
    private Dictionary<string, ParsedLayerGeometry> GetGeometryBeforePlan(string layerId, Plan plan)
    {
        var result = new Dictionary<string, ParsedLayerGeometry>();
        foreach (var geom in GetParsedLayerGeometries(layerId))
            result[string.IsNullOrEmpty(geom.PersistentId) ? geom.FeatureId : geom.PersistentId] = geom;

        var earlierPlans = _plans
            .Where(p => p.State != PlanState.DELETED && p.PlanId != plan.PlanId &&
                        (p.StartDate < plan.StartDate || (p.StartDate == plan.StartDate && p.PlanId < plan.PlanId)))
            .OrderBy(p => p.StartDate)
            .ThenBy(p => p.PlanId);

        foreach (var geom in earlierPlans.SelectMany(p => p.Layers)
                     .Where(l => l.OriginalLayerId == layerId)
                     .SelectMany(l => l.Geometry))
        {
            var id = string.IsNullOrEmpty(geom.PersistentId) ? geom.Id : geom.PersistentId;
            result[id] = new ParsedLayerGeometry(
                geom.Id, geom.TypeIndex, geom.Coordinates, id, geom.Country, geom.TypeIndices);
        }

        return result;
    }

    private IEnumerable<int> GetOverlappingEezCountries(Layer? layer, IReadOnlyList<double[]> coordinates) =>
        coordinates.Count == 0
            ? []
            : EezPolygons
                .Where(eez => GeometryUtils.HasOverlap(layer?.GeoType ?? "", coordinates, "polygon", eez.Points))
                .Select(eez => eez.CountryId)
                .Distinct();

    /// <summary>
    /// The owner of geometry without a country: of the overlapping EEZs, the one holding most of its points.
    /// </summary>
    public int GetMainEezCountry(Layer? layer, IReadOnlyList<double[]> coordinates) =>
        GetOverlappingEezCountries(layer, coordinates)
            .OrderByDescending(id => coordinates.Count(point =>
                EezPolygons.Any(eez => eez.CountryId == id && GeometryUtils.PointInPolygon(point, eez.Points))))
            .FirstOrDefault();

    private static string GetApprovalForGeom(Layer? layerEntry, int typeIndex)
    {
        if (layerEntry is null) return "NotDependent";
        if (typeIndex >= 0 && typeIndex < layerEntry.TypeDefs.Count)
            return layerEntry.TypeDefs[typeIndex].Approval;
        // Fallback: if there is exactly one type, use that regardless of index
        if (layerEntry.TypeDefs.Count == 1)
            return layerEntry.TypeDefs[0].Approval;
        return "NotDependent";
    }
}
