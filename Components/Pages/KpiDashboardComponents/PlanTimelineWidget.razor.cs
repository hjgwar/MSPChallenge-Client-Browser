using System.Text.Json;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.KpiDashboardComponents;

/// <summary>
/// Timeline of implemented plans: one row per country/team (plus the Admin and Region Manager
/// pseudo-teams), with a map-pin marker at each month that team implemented a plan. Rendered
/// instead of the usual bar-chart <see cref="KpiWidget"/> for the single synthetic
/// "Plans Implemented" category (see <see cref="KpiCategoryDefinition.IsPlanTimeline"/> and
/// GameSessionService.Kpi.cs) — otherwise it plugs into the dashboard identically: same grid
/// position/drag/resize, same favourite/remove, same time-range slider at the bottom.
/// </summary>
public partial class PlanTimelineWidget : IAsyncDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = null!;

    [Parameter, EditorRequired] public KpiCategoryState Category { get; set; } = null!;
    [Parameter, EditorRequired] public KpiWidgetInstance Instance { get; set; } = null!;
    /// <summary>The country the tab is viewing; used only to highlight that country's row here (every row is always shown).</summary>
    [Parameter] public int ViewingCountryId { get; set; } = -1;
    [Parameter] public EventCallback<KpiWidgetInstance> OnRemove { get; set; }
    [Parameter] public EventCallback<KpiWidgetInstance> OnFavouriteToggle { get; set; }
    [Parameter] public EventCallback<KpiWidgetInstance> OnLayoutChanged { get; set; }

    private readonly string _widgetId           = $"kpi-widget-{Guid.NewGuid():N}";
    private readonly string _chartContainerId  = $"kpi-chart-{Guid.NewGuid():N}";
    private readonly string _sliderContainerId = $"kpi-slider-{Guid.NewGuid():N}";

    private IJSObjectReference? _module;
    private DotNetObjectReference<PlanTimelineWidget>? _dotNetRef;

    private string PositionStyle =>
        $"grid-column: {Instance.Position.X + 1} / span {Instance.Position.W}; " +
        $"grid-row: {Instance.Position.Y + 1} / span {Instance.Position.H};";

    // Tracks what was last actually drawn, mirroring KpiWidget's own change-detection guard.
    private bool _hasRendered;
    private int  _renderedViewingCountryId;
    private int? _renderedStartMonth;
    private int? _renderedEndMonth;
    private int  _renderedImplementedPlanCount = -1;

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

        // StartDate == -1 (Admin-seeded starting plans) are excluded from the count the same way
        // KpiWidget excludes them from its own chart markers — players shouldn't be drawn to
        // events they didn't cause (see GameSessionService.ImplementedPlans's own doc comment for
        // why that exclusion lives here, in presentation code, rather than on that property itself).
        var implementedPlanCount = GameSessionService.ImplementedPlans.Count(p => p.StartDate != -1);
        var dataChanged = !_hasRendered
            || _renderedViewingCountryId != ViewingCountryId
            || _renderedStartMonth != Instance.SelectedStartMonth
            || _renderedEndMonth != Instance.SelectedEndMonth
            || _renderedImplementedPlanCount != implementedPlanCount;
        if (!dataChanged) return;

        await RenderAsync();
    }

    private async Task RenderAsync()
    {
        if (_module is null) return;

        var maxMonth = Math.Max(0, GameSessionService.GameCurrentMonth);
        const int minMonth = 0;
        var startMonth = Instance.SelectedStartMonth ?? minMonth;
        var endMonth   = Instance.SelectedEndMonth   ?? maxMonth;
        if (endMonth < startMonth) endMonth = startMonth;

        // One row per real country, in whatever order GameSessionService.Countries already
        // provides, regardless of whether that country has implemented anything (yet) — plus the
        // Admin and Region Manager pseudo-teams at the end (same order as the Home page's login
        // dropdown), since those sentinel ids aren't stored in Countries itself.
        var rows = GameSessionService.Countries
            .Select(c => new { countryId = c.Id, color = GameSessionService.GetPlanCountryColor(c.Id), highlighted = c.Id == ViewingCountryId })
            .Concat(
            [
                new { countryId = 1, color = GameSessionService.GetPlanCountryColor(1), highlighted = ViewingCountryId == 1 },
                new { countryId = 2, color = GameSessionService.GetPlanCountryColor(2), highlighted = ViewingCountryId == 2 },
            ])
            .ToList();

        // Bound to the slider's own currently-displayed range, same reasoning as KpiWidget's chart
        // markers: marker density follows the player's own zoom level rather than the whole
        // session timeline. StartDate == -1 (Admin-seeded starting plans) never gets a marker.
        var plans = GameSessionService.ImplementedPlans
            .Where(p => p.StartDate != -1 && p.StartDate >= startMonth && p.StartDate <= endMonth)
            .Select(p => new
            {
                countryId = p.Country,
                month = p.StartDate,
                planId = p.PlanId,
                name = p.Name,
                color = GameSessionService.GetPlanCountryColor(p.Country),
                monthLabel = GameSessionService.MonthToDate(p.StartDate),
            })
            .ToList();

        // Year gridlines for the time axis (reference: the Unity client's own plan-history view).
        var yearTicks = new List<object>();
        for (var year = GameSessionService.GameStartYear; ; year++)
        {
            var tickMonth = (year - GameSessionService.GameStartYear) * 12;
            if (tickMonth > endMonth) break;
            if (tickMonth >= startMonth) yearTicks.Add(new { month = tickMonth, label = year.ToString() });
        }

        var payload = JsonSerializer.Serialize(new { startMonth, endMonth, yearTicks, rows, plans });

        var monthLabels = Enumerable.Range(minMonth, maxMonth - minMonth + 1)
            .Select(GameSessionService.MonthToDate)
            .ToArray();

        await _module.InvokeVoidAsync("renderPlanTimeline", _chartContainerId, payload, _dotNetRef);
        await _module.InvokeVoidAsync("renderRangeSlider", _sliderContainerId, minMonth, maxMonth, startMonth, endMonth, monthLabels, _dotNetRef);

        _hasRendered = true;
        _renderedViewingCountryId = ViewingCountryId;
        _renderedStartMonth = Instance.SelectedStartMonth;
        _renderedEndMonth = Instance.SelectedEndMonth;
        _renderedImplementedPlanCount = GameSessionService.ImplementedPlans.Count(p => p.StartDate != -1);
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
