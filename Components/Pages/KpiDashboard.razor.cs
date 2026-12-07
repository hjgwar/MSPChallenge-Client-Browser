using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;

namespace MSPChallenge_Client_Browser.Components.Pages;

public partial class KpiDashboard : ComponentBase, IDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = null!;
    [Parameter] public string? Category { get; set; }

    private enum KpiTab { Ecology, Shipping, Other, Energy, Favourites }

    private KpiTab _activeTab = KpiTab.Ecology;
    private bool _addWidgetsOpen;

    private bool HasAnyCatalog =>
        GameState.EcologyKpiCategories.Count > 0 ||
        GameState.ShippingKpiCategories.Count > 0 ||
        GameState.OtherKpiCategories.Count > 0 ||
        GameState.EnergyKpiCategories.Count > 0;

    private int OwnCountryId => UserSessionService.User.Country.Id;
    private string OwnCountryName => UserSessionService.User.Country.Name;

    protected override void OnInitialized()
    {
        _activeTab = Category?.ToLowerInvariant() switch
        {
            "shipping"   => KpiTab.Shipping,
            "other"      => KpiTab.Other,
            "energy"     => KpiTab.Energy,
            "favourites" => KpiTab.Favourites,
            _            => KpiTab.Ecology,
        };
        EnsureDefaultWidgets();
        // Re-render on new WS data so widgets pick up new KPI values; each KpiWidget only
        // actually redraws its chart when its own data/selection has changed (see KpiWidget).
        GameState.Changed += OnStateChanged;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        var tourModule = await JS.InvokeAsync<IJSObjectReference>("import", "/js/tour.js");
        await tourModule.InvokeVoidAsync("continueTutorial");
    }

    private void OnStateChanged() => InvokeAsync(StateHasChanged);

    public void Dispose() => GameState.Changed -= OnStateChanged;

    private void SetTab(KpiTab tab)
    {
        _activeTab = tab;
        _addWidgetsOpen = false;
        EnsureDefaultWidgets();
    }

    /// <summary>Auto-populates a tab's widget list with every catalog category the first time it's visited. Never called for Favourites, which always starts empty.</summary>
    private void EnsureDefaultWidgets()
    {
        switch (_activeTab)
        {
            case KpiTab.Ecology:
                GameUIStateService.EnsureKpiWidgetsPopulated(UiState.EcologyWidgets, GameState.EcologyKpiCategories);
                break;
            case KpiTab.Shipping:
                GameUIStateService.EnsureKpiWidgetsPopulated(UiState.ShippingWidgets, GameState.ShippingKpiCategories);
                break;
            case KpiTab.Other:
                GameUIStateService.EnsureKpiWidgetsPopulated(UiState.OtherWidgets, GameState.OtherKpiCategories);
                break;
            case KpiTab.Energy:
                GameUIStateService.EnsureKpiWidgetsPopulated(UiState.EnergyWidgets, GameState.EnergyKpiCategories);
                break;
        }
    }

    private List<KpiWidgetInstance> ActiveWidgets => _activeTab switch
    {
        KpiTab.Ecology    => UiState.EcologyWidgets,
        KpiTab.Shipping   => UiState.ShippingWidgets,
        KpiTab.Other      => UiState.OtherWidgets,
        KpiTab.Energy     => UiState.EnergyWidgets,
        KpiTab.Favourites => UiState.FavouriteWidgets,
        _                 => UiState.EcologyWidgets,
    };

    private IReadOnlyList<KpiCategoryState> ActiveCatalog => _activeTab switch
    {
        KpiTab.Ecology  => GameState.EcologyKpiCategories,
        KpiTab.Shipping => GameState.ShippingKpiCategories,
        KpiTab.Other    => GameState.OtherKpiCategories,
        KpiTab.Energy   => GameState.EnergyKpiCategories,
        _               => [], // Favourites has no catalogue of its own — widgets are pinned from other tabs.
    };

    private KpiCategoryState? FindCategory(string categoryKey) =>
        GameState.EcologyKpiCategories.FirstOrDefault(c => c.CategoryKey == categoryKey) ??
        GameState.ShippingKpiCategories.FirstOrDefault(c => c.CategoryKey == categoryKey) ??
        GameState.OtherKpiCategories.FirstOrDefault(c => c.CategoryKey == categoryKey) ??
        GameState.EnergyKpiCategories.FirstOrDefault(c => c.CategoryKey == categoryKey);

    private IEnumerable<KpiCategoryState> AvailableToAdd()
    {
        var currentKeys = ActiveWidgets.Select(w => w.CategoryKey).ToHashSet();
        return ActiveCatalog.Where(c => !currentKeys.Contains(c.CategoryKey));
    }

    private void ToggleAddWidgetsPopup() => _addWidgetsOpen = !_addWidgetsOpen;

    private void AddWidget(KpiCategoryState category)
    {
        var list = ActiveWidgets;
        if (list.Any(w => w.CategoryKey == category.CategoryKey)) return;
        list.Add(new KpiWidgetInstance(category.CategoryKey) { Position = NextPosition(list) });
        _addWidgetsOpen = false;
    }

    private void RemoveWidget(KpiWidgetInstance instance) => ActiveWidgets.Remove(instance);

    /// <summary>Keeps favourite state in sync across every tab's widget list for the same category, and adds/removes the pinned copy in Favourites.</summary>
    private void ToggleFavourite(KpiWidgetInstance instance)
    {
        var categoryKey = instance.CategoryKey;
        var isFavourite = instance.IsFavourite;

        foreach (var w in UiState.EcologyWidgets.Concat(UiState.ShippingWidgets)
                     .Concat(UiState.OtherWidgets).Concat(UiState.EnergyWidgets).Concat(UiState.FavouriteWidgets)
                     .Where(w => w.CategoryKey == categoryKey))
        {
            w.IsFavourite = isFavourite;
        }

        if (isFavourite)
        {
            if (!UiState.FavouriteWidgets.Any(w => w.CategoryKey == categoryKey))
            {
                UiState.FavouriteWidgets.Add(new KpiWidgetInstance(categoryKey)
                {
                    IsFavourite = true,
                    Position = NextPosition(UiState.FavouriteWidgets),
                });
            }
        }
        else
        {
            UiState.FavouriteWidgets.RemoveAll(w => w.CategoryKey == categoryKey);
        }
    }

    /// <summary>
    /// Explicitly placed grid items overlap instead of reflowing, so after a widget was moved or resized
    /// every widget it now overlaps is pushed down to just below it, cascading as needed.
    /// </summary>
    private void ResolveOverlaps(KpiWidgetInstance anchor)
    {
        var widgets = ActiveWidgets;
        var pending = new Queue<KpiWidgetInstance>();
        pending.Enqueue(anchor);

        while (pending.Count > 0)
        {
            var pusher = pending.Dequeue().Position;
            foreach (var other in widgets)
            {
                var o = other.Position;
                if (ReferenceEquals(o, pusher) || !Overlaps(pusher, o)) continue;
                o.Y = pusher.Y + pusher.H;
                pending.Enqueue(other);
            }
        }
    }

    private static bool Overlaps(KpiWidgetLayout a, KpiWidgetLayout b) =>
        a.X < b.X + b.W && b.X < a.X + a.W && a.Y < b.Y + b.H && b.Y < a.Y + a.H;

    /// <summary>First default slot that no existing widget in <paramref name="list"/> occupies.</summary>
    private static KpiWidgetLayout NextPosition(List<KpiWidgetInstance> list)
    {
        for (var index = 0; ; index++)
        {
            var candidate = KpiWidgetLayout.ForIndex(index);
            if (!list.Any(w => Overlaps(candidate, w.Position))) return candidate;
        }
    }

    // ── Country selector (every tab but Ecology, whose KPIs are global-only: we don't want to suggest
    // that species belong to a country). Null = "My country" (the Unity client's default), 0 = all countries. ──
    private int? ActiveSelectedCountryId
    {
        get => _activeTab switch
        {
            KpiTab.Shipping   => UiState.SelectedShippingCountryId,
            KpiTab.Energy     => UiState.SelectedEnergyCountryId,
            KpiTab.Other      => UiState.SelectedOtherCountryId,
            KpiTab.Favourites => UiState.SelectedFavouritesCountryId,
            _                 => null,
        };
        set
        {
            switch (_activeTab)
            {
                case KpiTab.Shipping:   UiState.SelectedShippingCountryId = value; break;
                case KpiTab.Energy:     UiState.SelectedEnergyCountryId = value; break;
                case KpiTab.Other:      UiState.SelectedOtherCountryId = value; break;
                case KpiTab.Favourites: UiState.SelectedFavouritesCountryId = value; break;
            }
        }
    }

    private bool HasCountrySelector => _activeTab != KpiTab.Ecology;

    /// <summary>The country id widgets should view; 0 or less means "all countries" (also used for Ecology, which has no selector).</summary>
    private int ViewingCountryId => !HasCountrySelector ? -1 : ActiveSelectedCountryId switch
    {
        null => OwnCountryId,
        0    => -1,
        var id => id.Value,
    };

    private string SelectedCountryIdString => ActiveSelectedCountryId switch
    {
        null => "own",
        0    => "all",
        var id => id.Value.ToString(),
    };

    private void OnCountryChanged(ChangeEventArgs e)
    {
        var raw = e.Value?.ToString();
        ActiveSelectedCountryId = raw switch
        {
            null or "" or "own" => null,
            "all"               => 0,
            _                   => int.Parse(raw),
        };
    }
}
