using BlazorBootstrap;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Services;

namespace MSPChallenge_Client_Browser.Components.Pages.GameComponents;

public partial class ObjectivesPanel : GameComponentBase, IDisposable
{
    private ConfirmDialog _deleteDialog = null!;

    private bool    _creating;
    private int?    _selectedObjectiveId;
    private string? _createTitle;
    private string? _createDescription;
    private int     _createCountryId;
    private int     _createDeadlineMonth;
    private int     _createDeadlineYear;
    private bool    _createSaving;
    private string? _createError;

    private bool    _actionSaving;
    private string? _actionError;

    protected override void OnInitialized()
    {
        base.OnInitialized();
        GameSessionService.Changed += OnStateChanged;
    }

    public void Dispose()
    {
        GameSessionService.Changed -= OnStateChanged;
    }

    private void OnStateChanged() => InvokeAsync(StateHasChanged);

    private bool CanCreateForOtherCountries => UserSessionService.IsAdmin;

    private bool CanManage(int countryId) =>
        UserSessionService.IsAdmin || countryId == UserSessionService.User.Country.Id;

    /// <summary>The country id currently selected by the top filter, null meaning "all countries".</summary>
    private int? FilterCountryId => GameUIStateService.SelectedObjectivesCountryId switch
    {
        null   => UserSessionService.User.Country.Id,
        0      => null,
        var id => id,
    };

    private IEnumerable<Objective> FilteredObjectives =>
        (FilterCountryId is { } countryId
            ? GameSessionService.Objectives.Where(o => o.CountryId == countryId)
            : GameSessionService.Objectives)
        .OrderBy(o => o.Deadline)
        .ThenBy(o => o.Title, StringComparer.OrdinalIgnoreCase);

    private Objective? SelectedObjective =>
        _selectedObjectiveId is { } id
            ? GameSessionService.Objectives.FirstOrDefault(o => o.ObjectiveId == id)
            : null;

    private bool IsSelected(Objective objective) =>
        !_creating && _selectedObjectiveId == objective.ObjectiveId;

    private string CountryName(int countryId) =>
        GameSessionService.Countries.FirstOrDefault(c => c.Id == countryId)?.Name ?? $"Country {countryId}";

    private int CreateDeadlineLatestYear =>
        GameSessionService.GameEndYear > 0 ? GameSessionService.GameEndYear : GameSessionService.GameStartYear + 30;

    private void SelectObjective(int objectiveId)
    {
        _creating = false;
        _selectedObjectiveId = objectiveId;
        StateHasChanged();
    }

    private void OpenCreateForm()
    {
        _creating               = true;
        _createError             = null;
        _createTitle             = string.Empty;
        _createDescription       = string.Empty;
        _createCountryId         = UserSessionService.User.Country.Id;
        var current              = GameSessionService.GameStartYear > 0
            ? new DateTime(GameSessionService.GameStartYear, 1, 1).AddMonths(GameSessionService.GameCurrentMonth)
            : DateTime.Now;
        _createDeadlineYear      = current.Year;
        _createDeadlineMonth     = current.Month;
        _selectedObjectiveId     = null;
        StateHasChanged();
    }

    private void CancelCreate()
    {
        _creating = false;
        StateHasChanged();
    }

    private async Task CreateObjectiveAsync()
    {
        if (_createSaving || string.IsNullOrWhiteSpace(_createTitle)) return;

        _createSaving = true;
        _createError  = null;
        StateHasChanged();

        var countryId = CanCreateForOtherCountries ? _createCountryId : UserSessionService.User.Country.Id;
        var deadline  = (_createDeadlineYear - GameSessionService.GameStartYear) * 12 + (_createDeadlineMonth - 1);

        try
        {
            await ApiClient.PostFormAsync("Objective/Post",
                new[]
                {
                    new KeyValuePair<string, string>("country",     countryId.ToString()),
                    new KeyValuePair<string, string>("title",       _createTitle),
                    new KeyValuePair<string, string>("description", _createDescription ?? string.Empty),
                    new KeyValuePair<string, string>("deadline",    deadline.ToString()),
                });
            _creating = false;
        }
        catch (MspApiException ex)
        {
            _createError = ex.Message;
        }
        catch (Exception ex)
        {
            _createError = $"Could not create objective: {ex.Message}";
        }
        finally
        {
            _createSaving = false;
            StateHasChanged();
        }
    }

    private async Task ToggleCompleteAsync(Objective objective)
    {
        if (_actionSaving || !CanManage(objective.CountryId)) return;

        _actionSaving = true;
        _actionError  = null;
        StateHasChanged();

        try
        {
            await ApiClient.PostFormAsync("Objective/SetCompleted",
                new[]
                {
                    new KeyValuePair<string, string>("objective_id", objective.ObjectiveId.ToString()),
                    new KeyValuePair<string, string>("completed",    objective.Complete ? "0" : "1"),
                });
        }
        catch (MspApiException ex)
        {
            _actionError = ex.Message;
        }
        catch (Exception ex)
        {
            _actionError = $"Could not update objective: {ex.Message}";
        }
        finally
        {
            _actionSaving = false;
            StateHasChanged();
        }
    }

    private async Task DeleteObjectiveAsync(Objective objective)
    {
        if (_actionSaving || !CanManage(objective.CountryId)) return;

        var confirmation = await _deleteDialog.ShowAsync(
            title: "Are you sure you want to delete this objective?",
            message1: $"This will permanently delete \"{objective.Title}\".",
            message2: "Do you want to proceed?");
        if (!confirmation) return;

        _actionSaving = true;
        _actionError  = null;
        StateHasChanged();

        try
        {
            await ApiClient.PostFormAsync("Objective/Delete",
                new[]
                {
                    new KeyValuePair<string, string>("id", objective.ObjectiveId.ToString()),
                });
        }
        catch (MspApiException ex)
        {
            _actionError = ex.Message;
        }
        catch (Exception ex)
        {
            _actionError = $"Could not delete objective: {ex.Message}";
        }
        finally
        {
            _actionSaving = false;
            StateHasChanged();
        }
    }
}
