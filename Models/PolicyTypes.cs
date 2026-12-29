namespace MSPChallenge_Client_Browser.Models;

/// <summary>A plan policy type available in this game session.</summary>
public sealed record PolicySetting(
    string PolicyType,
    string DisplayName,
    bool Enabled,
    bool AllCountryApproval = false);

/// <summary>A fishing effort value set by a plan's "fishing" policy for one country and gear type.</summary>
public sealed record PlanFishingEffort(int GearType, int CountryId, double EffortWeight);

/// <summary>Unsaved fishing effort edits of the plan being edited.</summary>
public sealed class FishingEffortDraft
{
    /// <summary>Only the values changed in this edit session (gear type -> country id -> weight 0..1).</summary>
    public Dictionary<int, Dictionary<int, double>> Changes { get; } = [];

    /// <summary>Set when the fishing policy was removed, so the plan's saved values no longer apply.</summary>
    public bool DiscardsPlanValues { get; private set; }

    public void Clear()
    {
        Changes.Clear();
        DiscardsPlanValues = false;
    }

    public void Discard()
    {
        Changes.Clear();
        DiscardsPlanValues = true;
    }
}

/// <summary>Fishing effort weights per gear type and country, before a plan and including its own values.</summary>
public sealed record FishingEfforts(
    Dictionary<int, Dictionary<int, double>> Baseline,
    Dictionary<int, Dictionary<int, double>> Planned);

/// <summary>Fishing fleet metadata parsed from Game/PolicySimSettings policy_settings.fishing.fleet_info.</summary>
public sealed record FishingFleetInfo(
    int GearType,
    string Name,
    int CountryId,
    IReadOnlyList<int> CountryIds);

public sealed record PlanShippingSafetyZone(
    int LayerId,
    int TypeId,
    int CountryId,
    double RestrictionSize);