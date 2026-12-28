using Microsoft.AspNetCore.Components;

namespace MSPChallenge_Client_Browser.Components.Shared;

/// <summary>
/// Reusable country filter dropdown. Encodes the selection as: null = the viewer's own country
/// (the default, as in the Unity client), 0 = all countries, otherwise a specific country id.
/// Used by the KPI dashboard and the Objectives panel; callers own their own surrounding layout
/// (this component only renders the &lt;label&gt;+&lt;select&gt; pair, no wrapper).
/// </summary>
public partial class CountrySelector : ComponentBase
{
    [Parameter] public int? SelectedCountryId { get; set; }
    [Parameter] public EventCallback<int?> SelectedCountryIdChanged { get; set; }

    /// <summary>Whether to offer an "All countries" option (hidden where only own/other makes sense).</summary>
    [Parameter] public bool ShowAllOption { get; set; } = true;

    /// <summary>Whether to offer the viewer's own team.</summary>
    [Parameter] public bool ShowOwnOption { get; set; } = true;

    /// <summary>CSS classes added to the &lt;select&gt;, e.g. to set its width.</summary>
    [Parameter] public string SelectClass { get; set; } = "w-25";

    [Parameter] public string Label { get; set; } = "Country";

    /// <summary>HTML id shared by the &lt;label for&gt;/&lt;select id&gt; pair. Override if rendered more than once per page.</summary>
    [Parameter] public string Id { get; set; } = "country-select";

    private int OwnCountryId => UserSessionService.User.Country.Id;
    private string OwnCountryName => UserSessionService.User.Country.Name;

    private string SelectedCountryIdString => SelectedCountryId switch
    {
        null   => "own",
        0      => "all",
        var id => id.Value.ToString(),
    };

    private async Task OnChanged(ChangeEventArgs e)
    {
        var raw = e.Value?.ToString();
        var value = raw switch
        {
            null or "" or "own" => (int?)null,
            "all"                => 0,
            _                    => int.Parse(raw),
        };
        SelectedCountryId = value;
        await SelectedCountryIdChanged.InvokeAsync(value);
    }
}
