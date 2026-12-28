using System.Text.Json;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Partial class file for fishing effort. The values come solely from the "fishing" policies of plans; every
/// session has a starting plan (start date -1) that defines the initial ones.
/// </summary>
public partial class GameSessionService
{
    /// <summary>
    /// The baseline accumulates every non-deleted plan ordered before <paramref name="plan"/>, like Unity
    /// PolicyLogicFishing.GetFishingDistributionForPreviousPlan.
    /// </summary>
    public FishingEfforts GetFishingEfforts(Plan? plan, FishingEffortDraft? draft = null)
    {
        var baseline = new Dictionary<int, Dictionary<int, double>>();
        foreach (var fleet in FishingFleets)
        {
            if (!baseline.TryGetValue(fleet.GearType, out var values))
                baseline[fleet.GearType] = values = [];
            foreach (var countryId in fleet.CountryIds)
                values[countryId] = 0;
        }

        var startDate = plan?.StartDate ?? int.MaxValue;
        // A plan that isn't saved yet will get a higher id than every existing plan.
        var planId = plan is { PlanId: > 0 } ? plan.PlanId : int.MaxValue;

        var previousPlans = _plans
            .Where(p => p.State != PlanState.DELETED && p.PlanId != planId &&
                        (p.StartDate < startDate || (p.StartDate == startDate && p.PlanId < planId)))
            .OrderBy(p => p.StartDate)
            .ThenBy(p => p.PlanId);

        foreach (var previous in previousPlans)
            ApplyFishingValues(baseline, previous.FishingEfforts);

        var planned = baseline.ToDictionary(g => g.Key, g => new Dictionary<int, double>(g.Value));
        if (plan is not null && draft?.DiscardsPlanValues != true)
            ApplyFishingValues(planned, plan.FishingEfforts);

        foreach (var (gearType, changes) in draft?.Changes ?? [])
        {
            if (!planned.TryGetValue(gearType, out var values)) continue;
            foreach (var (countryId, weight) in changes)
                values[countryId] = weight;
        }

        // Matches Unity DistributionGroupEcology: shared fleets are displayed scaled down to at most 100%.
        if (!FishingNationalFleets)
        {
            foreach (var values in planned.Values)
            {
                var total = values.Values.Sum();
                if (total <= 1.0) continue;
                foreach (var countryId in values.Keys.ToList())
                    values[countryId] /= total;
            }
        }

        return new FishingEfforts(baseline, planned);
    }

    /// <summary>
    /// The complete set of values to save for a plan (Plan/Fishing replaces them all): like Unity, edited
    /// gear types hold only what differs from the baseline; other gear types keep the plan's saved values.
    /// </summary>
    public IReadOnlyList<PlanFishingEffort> BuildFishingValues(Plan plan, FishingEffortDraft draft)
    {
        var efforts = GetFishingEfforts(plan, draft);
        var result = draft.DiscardsPlanValues
            ? []
            : plan.FishingEfforts.Where(v => !draft.Changes.ContainsKey(v.GearType)).ToList();

        foreach (var gearType in draft.Changes.Keys)
        {
            if (!efforts.Planned.TryGetValue(gearType, out var planned)) continue;
            var baseline = efforts.Baseline[gearType];

            result.AddRange(planned
                .Where(v => Math.Abs(v.Value - baseline.GetValueOrDefault(v.Key)) > 1e-6)
                .Select(v => new PlanFishingEffort(gearType, v.Key, v.Value)));
        }

        return result;
    }

    private static void ApplyFishingValues(
        Dictionary<int, Dictionary<int, double>> target,
        IReadOnlyList<PlanFishingEffort> values)
    {
        foreach (var value in values)
        {
            if (target.TryGetValue(value.GearType, out var gearValues))
                gearValues[value.CountryId] = value.EffortWeight;
        }
    }

    private static IEnumerable<PlanFishingEffort> ParsePlanFishingEfforts(JsonElement policy)
    {
        if (!policy.TryGetProperty("fishing", out var fishingEl) || fishingEl.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var el in fishingEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;

            var gearType = ConversionUtils.GetNullableIntProp(el, "gear_type");
            var countryId = ConversionUtils.GetNullableIntProp(el, "country_id");
            if (gearType is null || countryId is null || !el.TryGetProperty("effort_weight", out var weightEl))
                continue;

            double weight;
            if (weightEl.ValueKind == JsonValueKind.Number)
                weight = weightEl.GetDouble();
            else if (weightEl.ValueKind != JsonValueKind.String ||
                     !double.TryParse(weightEl.GetString(), System.Globalization.NumberStyles.Any,
                         System.Globalization.CultureInfo.InvariantCulture, out weight))
                continue;

            yield return new PlanFishingEffort(gearType.Value, countryId.Value, Math.Max(0, weight));
        }
    }
}
