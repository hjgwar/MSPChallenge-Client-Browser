using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;

namespace MSPChallenge_Client_Browser.Components.Pages.KpiDashboardComponents;

/// <summary>
/// Generic KPI dashboard widget: one instance per <see cref="KpiCategoryState"/>, rendering all of its
/// values as a D3 bar chart with a time-range slider. Used identically on every dashboard tab.
/// </summary>
public partial class KpiWidget : ComponentBase, IAsyncDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Inject] private GameSessionService GameSessionService { get; set; } = null!;
    [Inject] private GameUIStateService GameUIStateService { get; set; } = null!;
    [Inject] private NavigationManager NavigationManager { get; set; } = null!;

    [Parameter, EditorRequired] public KpiCategoryState Category { get; set; } = null!;
    [Parameter, EditorRequired] public KpiWidgetInstance Instance { get; set; } = null!;
    /// <summary>
    /// The country the tab is viewing: a country id, or 0 or less for "all countries" (and for tabs
    /// without a country selector, i.e. Ecology). It narrows the series to that country's
    /// (<see cref="KpiValueDefinition.AppliesToCountry"/>) and picks the per-country value slice.
    /// </summary>
    [Parameter] public int ViewingCountryId { get; set; } = -1;
    [Parameter] public EventCallback<KpiWidgetInstance> OnRemove { get; set; }
    [Parameter] public EventCallback<KpiWidgetInstance> OnFavouriteToggle { get; set; }
    /// <summary>Raised after the player moved or resized the widget; <see cref="KpiWidgetInstance.Position"/> already holds the new cell.</summary>
    [Parameter] public EventCallback<KpiWidgetInstance> OnLayoutChanged { get; set; }

    private readonly string _widgetId           = $"kpi-widget-{Guid.NewGuid():N}";
    private readonly string _chartContainerId  = $"kpi-chart-{Guid.NewGuid():N}";
    private readonly string _sliderContainerId = $"kpi-slider-{Guid.NewGuid():N}";
    private readonly string _filterButtonId    = $"kpi-filter-{Guid.NewGuid():N}";

    private IJSObjectReference? _module;
    private DotNetObjectReference<KpiWidget>? _dotNetRef;
    private bool _filterOpen;
    private ElementRect _filterAnchor = new(0, 0, 0);

    /// <summary>Viewport position of the filter button, used to place the (viewport-fixed) filter list.</summary>
    private sealed record ElementRect(double Left, double Bottom, double ViewportWidth);

    // ── Plan-implementation marker popup (chart) ───────────────────────────────
    // Shown when the player clicks a chart marker covering more than one plan implemented the
    // same month; a single-plan marker navigates straight to the Game page instead (see
    // OnPlanMarkersClicked). Positioned at the raw click point rather than via getElementRect,
    // since the marker is a dynamically-drawn SVG shape with no stable element id to look up.
    private bool _planMarkerPopupOpen;
    private List<(int PlanId, string Name, string Color)> _planMarkerPlans = [];
    private double _planMarkerLeft;
    private double _planMarkerTop;

    private string PlanMarkerPopupStyle => FormattableString.Invariant(
        $"left:{_planMarkerLeft}px; top:{_planMarkerTop}px;");


    // Tracks what was last actually drawn, so OnParametersSetAsync (which fires on every
    // parent re-render, e.g. every WS tick) only redraws the chart when something that
    // affects its output has actually changed.
    private bool _hasRendered;
    private int  _renderedCountryId;
    private int  _renderedMostRecentMonth = int.MinValue;
    // A category whose value series can grow at runtime (e.g. Energy Output, one series per
    // country as new countries gain implemented grids — see KpiCategoryState.GetOrAddValue) needs
    // its own change-detection signal, since a newly-added series wouldn't otherwise move
    // _renderedMostRecentMonth until its first value arrives.
    private int  _renderedValueCount = -1;
    private int? _renderedStartMonth;
    private int? _renderedEndMonth;
    private string _renderedMode = string.Empty;
    private string _renderedHiddenKey = string.Empty;
    // Plans are never un-implemented and an implemented plan's StartDate never changes again, so
    // a plain count is enough to detect "a new plan-implementation marker needs to be drawn".
    private int  _renderedImplementedPlanCount = -1;

    private string PositionStyle =>
        $"grid-column: {Instance.Position.X + 1} / span {Instance.Position.W}; " +
        $"grid-row: {Instance.Position.Y + 1} / span {Instance.Position.H};";

    private static string SeriesName(KpiValueState value) =>
        value.Definition.ValueDisplayName ?? value.Definition.ValueName;

    // Bar colours for the series of the viewed country (see KpiPalette); rebuilt whenever the parent re-renders.
    private IReadOnlyDictionary<string, string> _colors = new Dictionary<string, string>();
    private string ColorOf(KpiValueState value) =>
        _colors.TryGetValue(value.Definition.ValueName, out var color) ? color : value.Definition.ValueColor;

    protected override void OnParametersSet() => _colors = KpiPalette.Resolve(Category, CountryValues);

    private bool IsVisible(KpiValueState value) => !Instance.HiddenValueNames.Contains(value.Definition.ValueName);
    /// <summary>The series that belong to the viewed country; the bar filter and combining work within these.</summary>
    private IEnumerable<KpiValueState> CountryValues => Category.Values.Where(v => v.Definition.AppliesToCountry(ViewingCountryId));
    private IEnumerable<KpiValueState> VisibleValues => CountryValues.Where(IsVisible);
    private string HiddenKey => string.Join('|', Instance.HiddenValueNames.Order());

    // Additive categories stack their bars; non-additive ones (value type "Average") average them.
    private string CombineLabel => Category.Definition.IsAverage ? "Averaged" : "Stacked";
    private string CombineTitle => Category.Definition.IsAverage
        ? "Show the average of the bars instead of each bar"
        : "Stack the bars on top of each other";

    /// <summary>How the chart draws the visible bars; a single series has nothing to combine.</summary>
    private string ChartMode =>
        !Instance.CombineBars || CountryValues.Count() <= 1 ? "grouped"
        : Category.Definition.IsAverage ? "averaged"
        : "stacked";

    private string FilterSummary
    {
        get
        {
            var available = CountryValues.ToList();
            var shown = available.Count(IsVisible);
            return shown == available.Count ? "All bars" : shown == 0 ? "No bars" : $"{shown} of {available.Count} bars";
        }
    }

    private string FilterPopupStyle
    {
        get
        {
            const double popupWidth = 280; // slightly above the CSS width, so the list never touches the viewport edge
            var left = Math.Max(8, Math.Min(_filterAnchor.Left, _filterAnchor.ViewportWidth - popupWidth - 8));
            var top = _filterAnchor.Bottom + 4;
            return FormattableString.Invariant($"left:{left}px; top:{top}px; max-height:calc(100vh - {top + 16}px);");
        }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        _module = await JS.InvokeAsync<IJSObjectReference>("import", "/js/kpi-dashboard.js");
        _dotNetRef = DotNetObjectReference.Create(this);
        await _module.InvokeVoidAsync("initWidgetLayout", _widgetId, _dotNetRef);
        await RenderAsync();
    }

    protected override async Task OnParametersSetAsync()
    {
        if (_module is null) return;

        var mostRecentMonth = Category.Values.Select(v => v.MostRecentMonth).DefaultIfEmpty(-1).Max();
        // Excludes StartDate == -1 (Admin-seeded starting plans, implemented before the session
        // even begins — not something the player should be drawn to) from the change-detection
        // signal too, so it matches exactly what RenderAsync actually draws.
        var implementedPlanCount = GameSessionService.Plans.Count(p => p.State == PlanState.IMPLEMENTED && p.StartDate != -1);
        var dataChanged = !_hasRendered
            || _renderedCountryId != ViewingCountryId
            || _renderedMostRecentMonth != mostRecentMonth
            || _renderedValueCount != CountryValues.Count()
            || _renderedStartMonth != Instance.SelectedStartMonth
            || _renderedEndMonth != Instance.SelectedEndMonth
            || _renderedMode != ChartMode
            || _renderedHiddenKey != HiddenKey
            || _renderedImplementedPlanCount != implementedPlanCount;
        if (!dataChanged) return;

        await RenderAsync();
    }

    private async Task RenderAsync()
    {
        if (_module is null) return;

        // Null start/end means "follow the full available range" — it keeps tracking
        // GameSessionService.GameCurrentMonth automatically as new months simulate.
        var maxMonth = Math.Max(0, GameSessionService.GameCurrentMonth);
        const int minMonth = 0;
        var startMonth = Instance.SelectedStartMonth ?? minMonth;
        var endMonth   = Instance.SelectedEndMonth   ?? maxMonth;
        if (endMonth < startMonth) endMonth = startMonth;

        // Missing values are sent as null (not 0) so averaging can skip series without data.
        var series = VisibleValues.Select(v => new
        {
            name = SeriesName(v),
            color = ColorOf(v),
            points = Enumerable.Range(startMonth, endMonth - startMonth + 1)
                .Select(m => new { month = m, label = GameSessionService.MonthToDate(m), value = v.GetValue(m, ViewingCountryId) })
                .ToList(),
        }).ToList();

        // Plans never become un-implemented and an implemented plan's StartDate never changes
        // again (see KpiWidget's change-detection guard above), so this list only ever grows.
        // Bound to the chart's own currently-displayed range (not the whole session) so marker
        // density follows the player's own zoom level, the same way the bars themselves do —
        // rather than always squeezing the entire session into a fixed-width strip (see the
        // slider-based first attempt at this feature). StartDate == -1 marks the Admin-seeded
        // starting plans that already exist before the session begins; players shouldn't be
        // drawn to those, so they never get a marker.
        var planMarkers = GameSessionService.Plans
            .Where(p => p.State == PlanState.IMPLEMENTED && p.StartDate != -1
                        && p.StartDate >= startMonth && p.StartDate <= endMonth)
            .Select(p => new
            {
                month = p.StartDate,
                planId = p.PlanId,
                name = p.Name,
                color = GameSessionService.GetPlanCountryColor(p.Country),
                monthLabel = GameSessionService.MonthToDate(p.StartDate),
            })
            .ToList();

        var chartPayload = JsonSerializer.Serialize(new
        {
            unit = Category.Definition.Unit,
            siScale = Category.Definition.UseSiUnitScaling,
            mode = ChartMode,
            averageColor = Category.Definition.CategoryColor,
            series,
            planMarkers,
        });

        var monthLabels = Enumerable.Range(minMonth, maxMonth - minMonth + 1)
            .Select(GameSessionService.MonthToDate)
            .ToArray();

        await _module.InvokeVoidAsync("renderWidget", _chartContainerId, chartPayload, _dotNetRef);
        await _module.InvokeVoidAsync("renderRangeSlider", _sliderContainerId, minMonth, maxMonth, startMonth, endMonth, monthLabels, _dotNetRef);

        _hasRendered = true;
        _renderedCountryId = ViewingCountryId;
        _renderedMostRecentMonth = Category.Values.Select(v => v.MostRecentMonth).DefaultIfEmpty(-1).Max();
        _renderedValueCount = CountryValues.Count();
        _renderedStartMonth = Instance.SelectedStartMonth;
        _renderedEndMonth = Instance.SelectedEndMonth;
        _renderedMode = ChartMode;
        _renderedHiddenKey = HiddenKey;
        _renderedImplementedPlanCount = GameSessionService.Plans.Count(p => p.State == PlanState.IMPLEMENTED && p.StartDate != -1);
    }

    /// <summary>
    /// Called from JS when the player clicks a plan-implementation marker on the chart. A single
    /// plan navigates straight to the Game page; several plans sharing the same month show a small
    /// pick list first (see the "kpi-plan-marker-popup" markup).
    /// </summary>
    [JSInvokable]
    public void OnPlanMarkersClicked(int[] planIds, double clientX, double clientY, double viewportWidth)
    {
        if (planIds.Length == 1)
        {
            SelectPlanFromMarker(planIds[0]);
            return;
        }

        _planMarkerPlans = GameSessionService.Plans
            .Where(p => planIds.Contains(p.PlanId))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => (p.PlanId, p.Name, GameSessionService.GetPlanCountryColor(p.Country)))
            .ToList();
        if (_planMarkerPlans.Count == 0) return;

        const double popupWidth = 220;
        _planMarkerLeft = Math.Max(8, Math.Min(clientX, viewportWidth - popupWidth - 8));
        _planMarkerTop = clientY + 8;
        _planMarkerPopupOpen = true;
        StateHasChanged();
    }

    private void ClosePlanMarkerPopup() => _planMarkerPopupOpen = false;

    /// <summary>Selects the plan on the Game page's Active Plan panel, then navigates there.</summary>
    private void SelectPlanFromMarker(int planId)
    {
        _planMarkerPopupOpen = false;
        GameUIStateService.SelectedPlanId = planId;
        GameUIStateService.EditMode = false;
        NavigationManager.NavigateTo("/game");
    }

    /// <summary>Called from JS when the player drags the range-slider handles.</summary>
    [JSInvokable]
    public async Task OnRangeChanged(int startMonth, int endMonth)
    {
        Instance.SelectedStartMonth = startMonth;
        Instance.SelectedEndMonth = endMonth;
        await RenderAsync();
    }

    /// <summary>Called from JS when the player drops the widget on a grid cell.</summary>
    [JSInvokable]
    public async Task OnMoved(int column, int row, int columnCount)
    {
        Instance.Position.X = Math.Clamp(column, 0, Math.Max(0, columnCount - Instance.Position.W));
        Instance.Position.Y = Math.Max(0, row);
        await OnLayoutChanged.InvokeAsync(Instance);
    }

    /// <summary>Called from JS when the player finishes resizing the widget; spans are in grid cells.</summary>
    [JSInvokable]
    public async Task OnResized(int spanW, int spanH, int columnCount)
    {
        Instance.Position.W = Math.Clamp(spanW, 1, Math.Max(1, columnCount - Instance.Position.X));
        Instance.Position.H = Math.Max(1, spanH);
        await OnLayoutChanged.InvokeAsync(Instance);
    }

    private async Task ToggleFilterAsync()
    {
        if (_filterOpen)
        {
            _filterOpen = false;
            return;
        }
        if (_module is null) return;
        _filterAnchor = await _module.InvokeAsync<ElementRect?>("getElementRect", _filterButtonId) ?? new ElementRect(0, 0, 0);
        _filterOpen = true;
    }

    private void CloseFilter() => _filterOpen = false;

    private async Task SetSeriesVisibleAsync(KpiValueState value, bool visible)
    {
        if (visible) Instance.HiddenValueNames.Remove(value.Definition.ValueName);
        else Instance.HiddenValueNames.Add(value.Definition.ValueName);
        await RenderAsync();
    }

    private async Task ShowAllSeriesAsync()
    {
        Instance.HiddenValueNames.Clear();
        await RenderAsync();
    }

    private async Task HideAllSeriesAsync()
    {
        foreach (var value in CountryValues)
            Instance.HiddenValueNames.Add(value.Definition.ValueName);
        await RenderAsync();
    }

    private async Task OnCombineChangedAsync(ChangeEventArgs e)
    {
        Instance.CombineBars = e.Value is bool combine && combine;
        await RenderAsync();
    }

    private async Task ToggleFavouriteAsync()
    {
        Instance.IsFavourite = !Instance.IsFavourite;
        await OnFavouriteToggle.InvokeAsync(Instance);
    }

    private async Task RemoveAsync() => await OnRemove.InvokeAsync(Instance);

    public async ValueTask DisposeAsync()
    {
        if (_module is not null)
        {
            try
            {
                await _module.InvokeVoidAsync("disposeWidgetLayout", _widgetId);
                await _module.InvokeVoidAsync("disposeChart", _chartContainerId);
                await _module.InvokeVoidAsync("disposeRangeSlider", _sliderContainerId);
                await _module.DisposeAsync();
            }
            catch (JSDisconnectedException) { /* circuit already gone */ }
        }
        _dotNetRef?.Dispose();
    }
}
