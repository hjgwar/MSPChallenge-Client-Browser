using Microsoft.AspNetCore.Components;
using MSPChallenge_Client_Browser.Models;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents.PlanComponents;

public partial class PlanStartDate : GameComponentBase
{
    [Parameter] public Plan? Plan { get; set; }
    [Parameter] public bool EditSaving { get; set; }
    [Parameter] public int ConstructionTime { get; set; }
    /// <summary>The date being edited; owned by PlanDetails, which is what gets saved.</summary>
    [Parameter] public int StartYear { get; set; }
    [Parameter] public int StartMonth { get; set; }
    [Parameter] public EventCallback<(int Year, int Month)> StartDateChanged { get; set; }

    // Set while the date shown was moved here automatically, so the player is told about it.
    private (int? PlanId, int ConstructionTime)? _movedFor;

    protected override async Task OnParametersSetAsync()
    {
        if (!GameUIStateService.EditMode || (_movedFor is { } moved && moved != (Plan?.PlanId, ConstructionTime)))
            _movedFor = null;

        var earliest = EditEarliestStart;
        // A date past the end of the game can't be offered, so that case stays an error.
        if (!GameUIStateService.EditMode || EditSaving || EditStartDateValid || earliest.Year > GameSessionService.GameEndYear)
            return;

        _movedFor = (Plan?.PlanId, ConstructionTime);
        await StartDateChanged.InvokeAsync((earliest.Year, earliest.Month));
    }

    private Task OnMonthSelectedAsync(ChangeEventArgs e) => SelectAsync(StartYear, int.Parse((string)e.Value!));

    private Task OnYearSelectedAsync(ChangeEventArgs e) => SelectAsync(int.Parse((string)e.Value!), StartMonth);

    private Task SelectAsync(int year, int month)
    {
        _movedFor = null;
        return StartDateChanged.InvokeAsync((year, month));
    }

    private DateTime EditEarliestStart =>
        new DateTime(GameSessionService.GameStartYear, 1, 1).AddMonths(GameSessionService.GameCurrentMonth + Math.Max(ConstructionTime, 1));

    private bool EditStartDateValid =>
        StartYear > EditEarliestStart.Year ||
        (StartYear == EditEarliestStart.Year && StartMonth >= EditEarliestStart.Month);

    // For the month <select>: months 1-12, but disable months before minimum when on the earliest year
    private bool EditMonthDisabled(int m) =>
        StartYear == EditEarliestStart.Year && m < EditEarliestStart.Month;
}