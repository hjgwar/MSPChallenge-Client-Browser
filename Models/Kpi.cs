namespace MSPChallenge_Client_Browser.Models;

/// <summary>One KPI value definition within a category, from the session's Game/PolicySimSettings catalog.</summary>
public sealed record KpiValueDefinition(
    string ValueName,
    string? ValueDisplayName = null,
    string ValueColor = "#3388ff",
    string? Unit = null,
    int ValueDependentCountry = -1)
{
    /// <summary>
    /// Whether this value is part of the given country's view, following the Unity client's rule: a
    /// value tied to a country (id above 0, e.g. a port's or an energy producer's country) shows for
    /// that country; a global value (0) or one that is specific to whichever country is being viewed
    /// (-1, its data is sliced per country) always shows; and the "all countries" view
    /// (<paramref name="viewingCountryId"/> of 0 or less) shows everything.
    /// </summary>
    public bool AppliesToCountry(int viewingCountryId) =>
        ValueDependentCountry <= 0 || viewingCountryId <= 0 || ValueDependentCountry == viewingCountryId;
}

/// <summary>
/// One KPI category definition (one dashboard widget's data source), from the Game/PolicySimSettings catalog.
/// </summary>
/// <param name="UseSiUnitScaling">
/// When true, the chart auto-scales <see cref="Unit"/>-denominated values with metric prefixes
/// (k/M/G) instead of showing the raw number. Used for the Energy categories (raw Watts), left
/// false (default) for every catalog-driven category so their existing display is unaffected.
/// </param>
/// <param name="IsPlanTimeline">
/// True only for the single synthetic "Plans Implemented" category (see
/// GameSessionService.Kpi.cs). It carries no value series of its own — KpiDashboard.razor renders
/// <c>PlanTimelineWidget</c> instead of the usual bar-chart <c>KpiWidget</c> for it, so this exists
/// purely as a dashboard-rendering switch, not a data property.
/// </param>
public sealed record KpiCategoryDefinition(
    string CategoryName,
    string? CategoryDisplayName = null,
    string CategoryColor = "#3388ff",
    string CategoryValueType = "Sum",
    string? Unit = null,
    IReadOnlyList<KpiValueDefinition>? ValueDefinitions = null,
    bool UseSiUnitScaling = false,
    bool IsPlanTimeline = false)
{
    public IReadOnlyList<KpiValueDefinition> ValueDefinitions { get; init; } = ValueDefinitions ?? [];

    /// <summary>
    /// True when the category's value is the average of its child values rather than their sum (the
    /// server's "Average" category value type; Sum and Manual are additive). Non-additive values
    /// can't be stacked, so the widget offers to average the bars instead. The enum may also arrive
    /// as its number (Sum = 0, Average = 1, Manual = 2).
    /// </summary>
    public bool IsAverage =>
        string.Equals(CategoryValueType, "Average", StringComparison.OrdinalIgnoreCase) || CategoryValueType == "1";
}

/// <summary>Accumulates per-(month, country) numeric values over time, with global (-1) fallback resolution.</summary>
public sealed class MonthlyCountrySeries
{
    private readonly Dictionary<(int Month, int Country), double> _values = new();

    public int MostRecentMonth { get; private set; } = -1;

    public void SetValue(int month, int country, double value)
    {
        _values[(month, country)] = value;
        if (month > MostRecentMonth) MostRecentMonth = month;
    }

    /// <summary>Resolves the value for a month/country, falling back to the global (country -1) value if none exists.</summary>
    public double? GetValue(int month, int countryId)
    {
        if (_values.TryGetValue((month, countryId), out var value)) return value;
        if (countryId != -1 && _values.TryGetValue((month, -1), out var global)) return global;
        return null;
    }
}

/// <summary>Accumulates per-(month, country) values received over the WebSocket for one KPI value definition.</summary>
public sealed class KpiValueState
{
    public KpiValueDefinition Definition { get; }
    private readonly MonthlyCountrySeries _series = new();

    public int MostRecentMonth => _series.MostRecentMonth;

    public KpiValueState(KpiValueDefinition definition)
    {
        Definition = definition;
    }

    public void SetValue(int month, int country, double value) => _series.SetValue(month, country, value);

    /// <summary>Resolves the value for a month/country, falling back to the global (country -1) value if none exists.</summary>
    public double? GetValue(int month, int countryId) => _series.GetValue(month, countryId);
}

/// <summary>One KPI category's live state: its definition plus the accumulated state of each child value.</summary>
public sealed class KpiCategoryState
{
    public KpiCategoryDefinition Definition { get; }

    /// <summary>The simulation_type this category came from (e.g. "MEL", "SEL", or a custom external name).</summary>
    public string OwningSimulationType { get; }

    private readonly List<KpiValueState> _values;

    /// <summary>
    /// Every value series currently known for this category. For catalog-driven categories
    /// (Ecology/Shipping/Other) this is fixed at construction. Energy Output instead grows this
    /// list at runtime via <see cref="GetOrAddValue"/> as new countries gain implemented grids,
    /// since its "catalog" is discovered from plan data rather than fixed in session config.
    /// </summary>
    public IReadOnlyList<KpiValueState> Values => _values;

    /// <summary>Stable identity for this category, used to reference it from KpiWidgetInstance without holding a direct object reference.</summary>
    public string CategoryKey => $"{OwningSimulationType}:{Definition.CategoryName}";

    public KpiCategoryState(KpiCategoryDefinition definition, string owningSimulationType)
    {
        Definition = definition;
        OwningSimulationType = owningSimulationType;
        _values = definition.ValueDefinitions.Select(v => new KpiValueState(v)).ToList();
    }

    public KpiValueState? FindValue(string valueName) =>
        Values.FirstOrDefault(v => string.Equals(v.Definition.ValueName, valueName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when several values share a single defined colour (e.g. the server colours every port
    /// blue), so the colours can't tell the bars apart and a palette is used instead (see <see cref="KpiPalette"/>).
    /// </summary>
    public bool UsesPalette =>
        Values.Count > 1 && Values.Select(v => v.Definition.ValueColor).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1;

    /// <summary>
    /// Returns the existing value series matching <paramref name="definition"/>'s ValueName, or
    /// creates and appends a new one. Used by Energy Output to add a country's series the first
    /// time it gains an implemented grid.
    /// </summary>
    public KpiValueState GetOrAddValue(KpiValueDefinition definition)
    {
        var existing = FindValue(definition.ValueName);
        if (existing is not null) return existing;

        var created = new KpiValueState(definition);
        _values.Add(created);
        return created;
    }
}

/// <summary>
/// Procedural bar colours for categories whose values don't have distinct colours of their own,
/// like the Unity client's "ProceduralColor" scheme: colours are handed out in order and cycle when
/// they run out. The colours are bright enough to read on the dark dashboard background.
/// </summary>
public static class KpiPalette
{
    public static readonly IReadOnlyList<string> Colors =
    [
        "#4cc9f0", "#f72585", "#ffd166", "#06d6a0", "#ff7a1a", "#b388ff",
        "#a7d948", "#ef476f", "#3a86ff", "#2ec4b6", "#ff99c8", "#c9884a",
        "#9d4edd", "#80ed99", "#fcf6bd", "#e5383b", "#8d99ae", "#ffb4a2",
    ];

    /// <summary>
    /// The colour per value name for the values currently shown (in display order). Categories with
    /// their own distinct colours keep them; otherwise the shown values get the palette in order, so
    /// the legend and chart always agree.
    /// </summary>
    public static IReadOnlyDictionary<string, string> Resolve(KpiCategoryState category, IEnumerable<KpiValueState> shownValues)
    {
        var colors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var value in shownValues)
        {
            colors[value.Definition.ValueName] = category.UsesPalette
                ? Colors[index % Colors.Count]
                : value.Definition.ValueColor;
            index++;
        }
        return colors;
    }
}

/// <summary>Grid position/size of a KPI widget on its dashboard tab, in cell units.</summary>
public sealed class KpiWidgetLayout
{
    // Wide enough for a legend of four entries per row; tall enough for chart + up to three legend rows.
    public const int DefaultWidth = 4;
    public const int DefaultHeight = 3;
    public const int DefaultWidgetsPerRow = 2;

    public int X { get; set; }
    public int Y { get; set; }
    public int W { get; set; } = DefaultWidth;
    public int H { get; set; } = DefaultHeight;

    /// <summary>Default left-to-right, top-to-bottom placement of the widget at <paramref name="index"/>.</summary>
    public static KpiWidgetLayout ForIndex(int index) => new()
    {
        X = (index % DefaultWidgetsPerRow) * DefaultWidth,
        Y = (index / DefaultWidgetsPerRow) * DefaultHeight,
    };
}

/// <summary>
/// Per-circuit UI state for one widget instance shown on a KPI dashboard tab.
/// A favourited widget is represented by a second, independent instance in the Favourites list
/// (same <see cref="CategoryKey"/>, its own <see cref="Position"/>) rather than a dual-position single instance.
/// </summary>
public sealed class KpiWidgetInstance
{
    /// <summary>Identifies the <see cref="KpiCategoryState"/> this widget displays (see KpiCategoryState.CategoryKey).</summary>
    public string CategoryKey { get; }
    public KpiWidgetLayout Position { get; set; } = new();
    public bool IsFavourite { get; set; }

    /// <summary>Null on either end means "show the full available range" (session start month .. current month).</summary>
    public int? SelectedStartMonth { get; set; }
    public int? SelectedEndMonth { get; set; }
    /// <summary>
    /// Whether the bars of each month are combined into one: stacked for additive categories,
    /// averaged for <see cref="KpiCategoryDefinition.IsAverage"/> ones. The widget labels the toggle accordingly.
    /// </summary>
    public bool CombineBars { get; set; }

    /// <summary>ValueNames of the bars the player filtered out; empty means every bar is shown.</summary>
    public HashSet<string> HiddenValueNames { get; } = new(StringComparer.OrdinalIgnoreCase);

    public KpiWidgetInstance(string categoryKey)
    {
        CategoryKey = categoryKey;
    }
}
