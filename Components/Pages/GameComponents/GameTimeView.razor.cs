using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;
using MSPChallenge_Client_Browser.Utils;
namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents;

public partial class GameTimeView : IDisposable
{
    [Parameter] public IJSObjectReference MapJSModule { get; set; } = null!;
    [Parameter] public MapViewPort? Map { get; set; }
    [Parameter] public PlanDetails? PlanDetailsPanel { get; set; }

    private int _viewingYear;
    private int _viewingMonthOfYear = 1;

    protected override void OnInitialized()
    {
        base.OnInitialized();
        GameSessionService.Changed += OnStateChanged;
    }

    private void OnStateChanged()
    {
        _ = InvokeAsync(async () =>
        {
            // Selecting a plan while the viewing-time picker is open closes it and returns to
            // "now" — the two are mutually exclusive (a plan's own time context already answers
            // "what did the world look like", so combining it with an arbitrary past month would
            // be ambiguous). Only the raster refresh is triggered directly here: vector layers
            // are already fully reset by PlanDetails' own clearPlanProjection()+
            // ApplyPlanProjectionAsync() flow (which reacts to the same SelectedPlanId change
            // independently), and since applyPlanProjection is additive rather than a full reset,
            // calling ApplyDefaultWorldProjectionAsync here too could race with it and layer
            // "now" features on top of the plan's correct view. Rasters aren't plan-aware at all
            // (clearPlanProjection never touches them), so nothing else will revert them to "now".
            if (GameUIStateService.SelectedPlanId is > 0 && GameUIStateService.ViewingTimePickerOpen)
            {
                GameUIStateService.ViewingTimePickerOpen = false;
                GameUIStateService.ViewingTimeMonth = null;
                if (Map is not null)
                    await Map.RefreshVisibleRastersForViewingTimeAsync(null);
            }
            StateHasChanged();
        });
    }

    public async Task SetPlanViewModeAsync(PlanViewMode mode)
    {
        if (MapJSModule is null || GameSessionService.SelectedPlan is null || mode == GameUIStateService.PlanViewMode) return;
        GameUIStateService.PlanViewMode = mode;
        GameSessionService.NotifyChanged();

        // Plan overlay: visible in AfterChanges and ChangesOnly; hidden in Original.
        // Hiding the overlay is what produces the "pre-plan world state" in Original mode —
        // layer visibility itself does NOT change between Original and AfterChanges.
        await MapJSModule.InvokeVoidAsync("setPlanOverlayVisible", mode != PlanViewMode.Original);

        // Plan's own base layers — the map layers whose geometry this plan proposes to change.
        // These are always shown when viewing a plan (auto-shown, mirroring Unity's
        // UpdateVisibleLayersToPlan which calls ShowLayer() for every plan layer).
        var planBaseLayerIds = new HashSet<string>(
            GameSessionService.SelectedPlan.Layers
                .Where(l => !string.IsNullOrEmpty(l.OriginalLayerId))
                .Select(l => l.OriginalLayerId),
            StringComparer.OrdinalIgnoreCase);

        // IsBaseLayer (_PLAYAREA) layers are infrastructure — never touched.
        // For every other layer the target visibility depends on the mode:
        //
        //   AfterChanges / Original : honour the user's Visible preference PLUS auto-show
        //                             plan layers (matching Unity's UpdateVisibleLayersToPlan).
        //                             The only difference between these two modes is the overlay.
        //
        //   ChangesOnly             : show non-toggleable (always-on) layers only.
        //                             Extra user-activated non-plan layers are hidden so the
        //                             player sees nothing but the plan's proposed changes.
        //                             Plan base layers are also hidden; the overlay covers them.
        foreach (var layer in GameSessionService.LayerEntries.Where(l => !l.IsBaseLayer))
        {
            bool show = mode == PlanViewMode.ChangesOnly
                ? layer.Visible && (!layer.IsToggleable || !layer.Editable)
                : layer.Visible || planBaseLayerIds.Contains(layer.LayerId);
            await MapJSModule.InvokeVoidAsync("setLayerVisible", layer.LayerId, show);
        }

        StateHasChanged();
    }

    public void ToggleTimeManager()
    {
        if (UserSessionService.IsAdmin)
        {
            GameUIStateService.TimeManagerOpen = !GameUIStateService.TimeManagerOpen;
            GameSessionService.NotifyChanged();
        }
    }

    /// <summary>The actual current game date, as a real DateTime, for comparing against the picker.</summary>
    private DateTime ViewingTimeCurrentDate =>
        GameSessionService.GameStartYear > 0
            ? new DateTime(GameSessionService.GameStartYear, 1, 1).AddMonths(GameSessionService.GameCurrentMonth)
            : DateTime.Now;

    /// <summary>
    /// True for the current month (and any later month) within the current year — the picker can
    /// only ever represent a strictly past month; "now" is represented solely by the picker being
    /// closed, never by a dropdown value.
    /// </summary>
    private bool ViewingTimeMonthDisabled(int month) =>
        _viewingYear == ViewingTimeCurrentDate.Year && month >= ViewingTimeCurrentDate.Month;

    /// <summary>
    /// Opens/closes the "viewing time" picker. Opening defaults to month 0 (session start) — the
    /// most relevant comparison point for a player, contrasting the current situation against how
    /// things began; closing always resets to "now" — the only way back, per design.
    /// If a plan is currently being viewed/edited, it's closed first (same confirmation flow as
    /// its own close button) before opening the picker — the two are mutually exclusive.
    /// No-op if there is no valid past month yet (GameCurrentMonth == 0).
    /// </summary>
    public async Task ToggleViewingTimePickerAsync()
    {
        if (GameSessionService.GameCurrentMonth <= 0) return;

        if (GameUIStateService.ViewingTimePickerOpen)
        {
            GameUIStateService.ViewingTimePickerOpen = false;
            GameUIStateService.ViewingTimeMonth = null;
        }
        else
        {
            if (GameUIStateService.SelectedPlanId is > 0 && PlanDetailsPanel is not null)
            {
                await PlanDetailsPanel.ClosePlanDetailAsync();
                // PlanDetails also reacts to the same SelectedPlanId change on its own (via
                // OnAfterRenderAsync, once its render catches up), reapplying the "now" world
                // state as a side effect of closing. That reaction is async and not something we
                // can simply await via the Changed event, so to avoid a race where it could land
                // *after* (and silently undo) our own viewing-time projection below, trigger and
                // await its update explicitly right here first. Its internal "already applied"
                // guard (_lastDisplayedPlanId) means the later automatic reaction becomes a no-op
                // once it does run, since by then nothing has changed from its point of view.
                await PlanDetailsPanel.DisplaySelectedPlanAsync();
            }

            const int defaultMonth = 0;
            var date = new DateTime(GameSessionService.GameStartYear, 1, 1).AddMonths(defaultMonth);
            _viewingYear         = date.Year;
            _viewingMonthOfYear  = date.Month;
            GameUIStateService.ViewingTimePickerOpen = true;
            GameUIStateService.ViewingTimeMonth = defaultMonth;
        }

        await ApplyViewingTimeToMapAsync();
        GameSessionService.NotifyChanged();
    }

    /// <summary>
    /// Called after either viewing-time dropdown changes. Converts the (year, month-of-year) pair
    /// to the int month offset, clamps it into the valid (strictly past) range — self-correcting
    /// the dropdowns back to a valid combination if the change produced an invalid one (e.g.
    /// switching to the current year while December was selected) — and re-applies it to the map.
    /// </summary>
    private async Task OnViewingTimeChangedAsync()
    {
        var month = (_viewingYear - GameSessionService.GameStartYear) * 12 + (_viewingMonthOfYear - 1);
        month = Math.Clamp(month, 0, Math.Max(0, GameSessionService.GameCurrentMonth - 1));

        var date = new DateTime(GameSessionService.GameStartYear, 1, 1).AddMonths(month);
        _viewingYear        = date.Year;
        _viewingMonthOfYear = date.Month;

        GameUIStateService.ViewingTimeMonth = month;
        await ApplyViewingTimeToMapAsync();
        GameSessionService.NotifyChanged();
    }

    private async Task ApplyViewingTimeToMapAsync()
    {
        if (Map is null) return;

        // applyPlanProjection (the JS call both ApplyViewingTimeProjectionAsync and
        // ApplyDefaultWorldProjectionAsync funnel into) is additive — it only ever adds hide/show
        // flags, never removes stale ones from whatever projection was applied before. Every time
        // the viewing month changes (open/close the picker, or switch dropdowns) we must clear
        // first, or features hidden by a previously-applied month/"now" view stay hidden forever
        // even once the newly-computed projection no longer calls for hiding them — exactly the
        // pattern PlanDetails.DisplaySelectedPlanAsync already follows when switching plans.
        if (MapJSModule is not null)
            await MapJSModule.InvokeVoidAsync("clearPlanProjection");

        if (GameUIStateService.ViewingTimeMonth is int month)
            await Map.ApplyViewingTimeProjectionAsync(month);
        else
            await Map.ApplyDefaultWorldProjectionAsync();

        await Map.RefreshVisibleRastersForViewingTimeAsync(GameUIStateService.ViewingTimeMonth);
    }
    
    private double BarProgress => GameSessionService.TotalMonths > 0
        ? Math.Clamp((double) GameSessionService.GameCurrentMonth / GameSessionService.TotalMonths * 100.0, 0, 100)
        : 0;

    /// <summary>
    /// The month the secondary (gold) timeline marker should point to — the selected plan's start
    /// date takes precedence (the two are mutually exclusive anyway, since selecting a plan closes
    /// the viewing-time picker), falling back to the viewing-time month if one is active.
    /// </summary>
    private int? SecondaryMarkerMonth =>
        GameSessionService.SelectedPlan?.StartDate ?? GameUIStateService.ViewingTimeMonth;

    private string SecondaryMarkerTitle =>
        GameSessionService.SelectedPlan is { } plan
            ? $"Plan time: {GameSessionService.MonthToDate(plan.StartDate)}"
            : GameUIStateService.ViewingTimeMonth is int month
                ? $"Viewing time: {GameSessionService.MonthToDate(month)}"
                : "";

    private string BarNeedle() {
        if (SecondaryMarkerMonth is int markerMonth) {
            double pct = Math.Clamp(
                (double) markerMonth / GameSessionService.TotalMonths * 100.0, 0, 100
            );
            return pct.ToString("F2", System.Globalization.CultureInfo.InvariantCulture);
        }
        return "0";
    }

    public void Dispose()
    {
        GameSessionService.Changed -= OnStateChanged;
    }
}