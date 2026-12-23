using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Circuit-scoped service that holds all UI navigation state: panel visibility,
/// map camera, selected plan, edit mode, pending new-plan seed values, layer legend
/// ordering, etc.
/// Injected with <see cref="MspApiClient"/> and <see cref="UserSessionService"/> to
/// support <see cref="ToggleCreatePlanPanel"/> (which may unlock a plan via the API).
/// Change notifications are relayed through <see cref="GameSessionService.Changed"/>
/// via a callback registered by <see cref="GameSessionService"/> at construction time,
/// so all components can subscribe to a single event.
/// </summary>
public sealed class GameUIStateService
{
    private readonly MspApiClient      _apiClient;
    private readonly UserSessionService _userSessionService;

    public GameUIStateService(MspApiClient apiClient, UserSessionService userSessionService)
    {
        _apiClient           = apiClient;
        _userSessionService  = userSessionService;
    }

    // Callback wired up by GameSessionService once during its own construction to hook
    // the relay. Must not be called from application code.
    private Action? _relayNotify;
    internal void SetNotifyChangedCallback(Action callback) => _relayNotify = callback;

    /// <summary>Fires the relay (→ GameSessionService.Changed → all component subscribers).</summary>
    public void NotifyChanged() => _relayNotify?.Invoke();

    // ── Panel open / close ─────────────────────────────────────────────────────
    public bool LayerPanelOpen       { get; set; } = true;
    public bool LegendPanelOpen      { get; set; } = true;
    public bool OnlineUsersPanelOpen { get; set; } = false;
    public bool PlansPanelOpen       { get; set; } = false;
    public bool CreatePlanOpen       { get; set; } = false;
    public bool TimeManagerOpen      { get; set; } = false;
    public bool OptionsPanelOpen     { get; set; } = false;
    public bool ObjectivesPanelOpen  { get; set; } = false;

    // ── Plan selection and editing ─────────────────────────────────────────────
    public int?         SelectedPlanId { get; set; } = null;
    public PlanViewMode PlanViewMode   { get; set; } = PlanViewMode.AfterChanges;
    public bool         EditMode       { get; set; } = false;

    // ── Viewing time (GameTimeView's clock picker — rewinds the default map view to a past
    // month). Mutually exclusive with plan selection: selecting a plan closes the picker and
    // resets this to null (see GameTimeView.OnStateChanged). Null means "now" (live view); the
    // picker itself represents "now" only by being closed, never by a dropdown value.
    public int? ViewingTimeMonth      { get; set; } = null;
    public bool ViewingTimePickerOpen { get; set; } = false;

    /// <summary>Toggle edit mode on/off and notify.</summary>
    public void ToggleEditMode()
    {
        EditMode = !EditMode;
        NotifyChanged();
    }

    // ── Pending new-plan seed values ───────────────────────────────────────────
    /// <summary>
    /// Written by <c>Game.OpenEditModeFromCreation</c> when the player accepts the
    /// PlanCreation form. PlanDetails reads and clears these on first render in
    /// new-plan edit mode.
    /// </summary>
    public string PendingNewPlanName        { get; set; } = string.Empty;
    public string PendingNewPlanDescription { get; set; } = string.Empty;
    public int    PendingNewPlanStartYear   { get; set; } = 0;
    public int    PendingNewPlanStartMonth  { get; set; } = 1;

    // ── Persisted map camera (smooth return navigation) ────────────────────────
    public double? MapLat  { get; private set; }
    public double? MapLng  { get; private set; }
    public double? MapZoom { get; private set; }
    public bool HasSavedMapView => MapLat.HasValue && MapLng.HasValue && MapZoom.HasValue;

    // ── Legend layer order (UI concern: which layer appears on top in MapLegend) ─
    /// <summary>
    /// Visible non-base layers in legend order: index 0 = bottom, last = top.
    /// Stored here (UI state) so the player's custom ordering survives page navigation.
    /// </summary>
    public List<string> LegendOrderLayerIds { get; } = new();

    // ── KPI Dashboard widget state (per-circuit only; not persisted across reconnects) ─
    public List<KpiWidgetInstance> EcologyWidgets   { get; } = new();
    public List<KpiWidgetInstance> ShippingWidgets   { get; } = new();
    public List<KpiWidgetInstance> OtherWidgets      { get; } = new();
    public List<KpiWidgetInstance> EnergyWidgets     { get; } = new();
    public List<KpiWidgetInstance> FavouriteWidgets  { get; } = new();

    /// <summary>
    /// Shared per-tab country selector: null = the viewer's own country (the default, as in the Unity
    /// client), 0 = all countries, otherwise a specific country id. Ecology has none — its KPIs are
    /// global-only, and we don't want to suggest that species belong to a country.
    /// </summary>
    public int? SelectedShippingCountryId   { get; set; }
    public int? SelectedEnergyCountryId     { get; set; }
    public int? SelectedOtherCountryId      { get; set; }
    public int? SelectedFavouritesCountryId { get; set; }

    /// <summary>
    /// ObjectivesPanel's own country filter, same null (own country) / 0 (all) / id convention
    /// as the KPI dashboard's per-tab selectors above.
    /// </summary>
    public int? SelectedObjectivesCountryId { get; set; }

    /// <summary>
    /// Populates <paramref name="widgets"/> with one instance per catalog category, laid out in a simple
    /// left-to-right grid, the first time its tab is visited (list still empty, catalog already loaded).
    /// Never called for Favourites, which always starts empty by design.
    /// </summary>
    public static void EnsureKpiWidgetsPopulated(
        List<KpiWidgetInstance> widgets, IReadOnlyList<KpiCategoryState> catalog)
    {
        if (widgets.Count > 0 || catalog.Count == 0) return;
        for (var i = 0; i < catalog.Count; i++)
        {
            widgets.Add(new KpiWidgetInstance(catalog[i].CategoryKey)
            {
                Position = KpiWidgetLayout.ForIndex(i)
            });
        }
    }

    public void SaveMapView(double lat, double lng, double zoom)
    {
        MapLat  = lat;
        MapLng  = lng;
        MapZoom = zoom;
    }

    /// <summary>Resets legend order to follow server depth (bottom → top).</summary>
    public void ResetLegendOrderFromVisibleDepth(IEnumerable<Layer> layerEntries)
    {
        LegendOrderLayerIds.Clear();
        foreach (var id in layerEntries
            .Where(e => e.Visible && !e.IsBaseLayer)
            .OrderBy(e => e.Depth)
            .Select(e => e.LayerId))
        {
            LegendOrderLayerIds.Add(id);
        }
    }

    /// <summary>
    /// Applies a new legend ordering. Ids not present in the visible non-base layer set
    /// are silently dropped; any visible non-base layers missing from the list are appended
    /// in depth order (defensive against stale order lists).
    /// </summary>
    public void SetLegendOrder(IEnumerable<string> orderedVisibleLayerIds, IEnumerable<Layer> layerEntries)
    {
        LegendOrderLayerIds.Clear();

        var validVisibleNonBaseIds = layerEntries
            .Where(e => e.Visible && !e.IsBaseLayer)
            .Select(e => e.LayerId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var id in orderedVisibleLayerIds)
        {
            if (validVisibleNonBaseIds.Remove(id))
                LegendOrderLayerIds.Add(id);
        }

        // Append any missing visible layers.
        foreach (var id in layerEntries
            .Where(e => validVisibleNonBaseIds.Contains(e.LayerId))
            .OrderBy(e => e.Depth)
            .Select(e => e.LayerId))
        {
            LegendOrderLayerIds.Add(id);
        }
    }

    // ── Panel toggle helpers ───────────────────────────────────────────────────
    public void ToggleLayerPanel()
    {
        LayerPanelOpen = !LayerPanelOpen;
        NotifyChanged();
    }

    public void ToggleLegendPanel()
    {
        LegendPanelOpen = !LegendPanelOpen;
        NotifyChanged();
    }

    public void TogglePlansPanel()
    {
        PlansPanelOpen = !PlansPanelOpen;
        NotifyChanged();
    }

    public void ToggleOnlineUsersPanel()
    {
        OnlineUsersPanelOpen = !OnlineUsersPanelOpen;
        NotifyChanged();
    }

    public void ToggleTimeManager()
    {
        TimeManagerOpen = !TimeManagerOpen;
        NotifyChanged();
    }

    public void ToggleOptionsPanel()
    {
        OptionsPanelOpen = !OptionsPanelOpen;
        NotifyChanged();
    }

    public void ToggleObjectivesPanel()
    {
        ObjectivesPanelOpen = !ObjectivesPanelOpen;
        NotifyChanged();
    }

    /// <summary>
    /// Toggles the Create Plan panel. When opening while a plan is locked for editing,
    /// releases the edit lock via the API (fire-and-forget) and resets edit state.
    /// </summary>
    public void ToggleCreatePlanPanel()
    {
        var opening = !CreatePlanOpen;
        if (opening)
        {
            // If an existing plan is locked for editing, release the lock (fire-and-forget).
            if (EditMode && SelectedPlanId is > 0)
            {
                _ = _apiClient.PostFormAsync("Plan/Unlock",
                    new[]
                    {
                        new KeyValuePair<string, string>("id", SelectedPlanId.ToString()!),
                        new KeyValuePair<string, string>("force_unlock", "0"),
                        new KeyValuePair<string, string>("user", _userSessionService.User.Id.ToString()),
                    });
            }
            // Cancel any active edit/view before showing the creation form.
            EditMode       = false;
            SelectedPlanId = null;
        }
        CreatePlanOpen = opening;
        NotifyChanged();
    }

    // ── Reset (called by GameSessionService.ResetAsync on navigate-home) ───────
    public void Reset()
    {
        LayerPanelOpen       = true;
        LegendPanelOpen      = true;
        OnlineUsersPanelOpen = false;
        PlansPanelOpen       = false;
        CreatePlanOpen       = false;
        TimeManagerOpen      = false;
        ObjectivesPanelOpen  = false;
        SelectedPlanId       = null;
        PlanViewMode         = PlanViewMode.AfterChanges;
        EditMode             = false;
        ViewingTimeMonth       = null;
        ViewingTimePickerOpen  = false;
        PendingNewPlanName        = string.Empty;
        PendingNewPlanDescription = string.Empty;
        PendingNewPlanStartYear   = 0;
        PendingNewPlanStartMonth  = 1;
        MapLat = MapLng = MapZoom = null;
        LegendOrderLayerIds.Clear();
        EcologyWidgets.Clear();
        ShippingWidgets.Clear();
        OtherWidgets.Clear();
        EnergyWidgets.Clear();
        FavouriteWidgets.Clear();
        SelectedShippingCountryId   = null;
        SelectedEnergyCountryId     = null;
        SelectedOtherCountryId      = null;
        SelectedFavouritesCountryId = null;
        SelectedObjectivesCountryId = null;
    }
}
