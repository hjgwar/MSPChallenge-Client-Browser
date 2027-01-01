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
public sealed class FishingEffortDraft: PolicyDraft<int, Dictionary<int, double>>
{
    /// <summary>Only the values changed in this edit session (gear type -> country id -> weight 0..1).</summary>
    public override Dictionary<int, Dictionary<int, double>> Changes { get; } = [];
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

public sealed record ShippingSafetyZones(
    Dictionary<int, Dictionary<string, Dictionary<int, double>>> Baseline,
    Dictionary<int, Dictionary<string, Dictionary<int, double>>> Planned);    

public sealed record PlanShippingSafetyZone(
    int CountryId,
    string LayerId,
    int TypeId,
    double RestrictionSize);

/// <summary>Unsaved shipping safety zone edits of the plan being edited.</summary>
public sealed class ShippingSafetyZoneDraft: PolicyDraft<int, Dictionary<string, Dictionary<int, double>>>
{
    /// <summary>Only the values changed in this edit session (country id -> layer id (as string) -> type id -> restriction size 0..1).</summary>
    public override Dictionary<int, Dictionary<string, Dictionary<int, double>>> Changes { get; } = [];

    /// <summary>Layers removed from the plan in this edit session; the plan's saved zones for them are dropped.</summary>
    public HashSet<string> DiscardedLayers { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Set(int countryId, string layerId, int typeId, double size)
    {
        if (!Changes.TryGetValue(countryId, out var layers))
            Changes[countryId] = layers = [];
        if (!layers.TryGetValue(layerId, out var types))
            layers[layerId] = types = [];
        types[typeId] = size;
    }

    public void DiscardLayer(string layerId)
    {
        DiscardedLayers.Add(layerId);
        foreach (var layers in Changes.Values)
            layers.Remove(layerId);
    }

    public override void Clear()
    {
        base.Clear();
        DiscardedLayers.Clear();
    }
}

public abstract class PolicyDraft<TKey, TValue> where TKey : notnull
{
    public abstract Dictionary<TKey, TValue> Changes { get; }
    public bool DiscardsPlanValues { get; private set; }
    public virtual void Clear()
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