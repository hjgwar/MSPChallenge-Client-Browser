using System.Globalization;
using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents.PlanPanelComponents;

public partial class PlanPanelFishingEffort : GameComponentBase
{
    [Parameter] public Plan? Plan { get; set; }
    [Parameter] public FishingEffortDraft Draft { get; set; } = new();
    [Parameter] public EventCallback OnClose { get; set; }

    private FishingEfforts GetEfforts() =>
        GameSessionService.GetFishingEfforts(Plan, GameUIStateService.EditMode ? Draft : null);

    private void OnNumericInputChanged(int gearType, int countryId, ChangeEventArgs e)
    {
        if (double.TryParse(e.Value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var pct))
            OnEffortPercentChanged(gearType, countryId, pct);
    }

    private void OnEffortPercentChanged(int gearType, int countryId, double newPercent)
    {
        if (!GetEfforts().Planned.TryGetValue(gearType, out var currentEfforts))
            return;

        var fleetEfforts = new Dictionary<int, double>(currentEfforts);
        var newWeight = Math.Clamp(newPercent / 100.0, 0.0, 1.0);
        fleetEfforts[countryId] = newWeight;

        // Matches Unity DistributionGroupEcology.NormalizeValues(): when total exceeds 100% on
        // shared fleets, proportionally scale down the other countries so the sum stays <= 100%.
        if (!GameSessionService.FishingNationalFleets)
        {
            var totalSum = fleetEfforts.Values.Sum();
            if (totalSum > 1.0)
            {
                var othersSum = totalSum - newWeight;
                var remaining = 1.0 - newWeight;
                var multiplier = othersSum > 0 ? remaining / othersSum : 0;

                foreach (var key in fleetEfforts.Keys.ToList())
                {
                    if (key == countryId) continue;
                    fleetEfforts[key] = othersSum > 0 ? fleetEfforts[key] * multiplier : 0;
                }
            }
        }

        if (!Draft.Changes.TryGetValue(gearType, out var changes))
            Draft.Changes[gearType] = changes = [];

        foreach (var (id, weight) in fleetEfforts)
        {
            if (id == countryId || weight != currentEfforts.GetValueOrDefault(id))
                changes[id] = weight;
        }

        StateHasChanged();
    }

    private string GetCountryName(int countryId) =>
        GameSessionService.Countries.FirstOrDefault(c => c.Id == countryId)?.Name ?? $"Country {countryId}";

    private string GetCountryColor(int countryId) =>
        GameSessionService.Countries.FirstOrDefault(c => c.Id == countryId)?.Color ?? "var(--bs-secondary)";

    private static string FormatPercent(double pct) =>
        Math.Round(pct, 2).ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatInputValue(double pct) =>
        Math.Round(pct, 2).ToString("0.##", CultureInfo.InvariantCulture);

    private static string FormatCssPercent(double pct) =>
        Math.Clamp(pct, 0.0, 100.0).ToString("0.####", CultureInfo.InvariantCulture);
}
