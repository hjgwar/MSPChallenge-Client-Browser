namespace MSPChallenge_Client_Browser.Models;

/// <summary>
/// A country-specific objective received via the Game/Latest WebSocket message's
/// "objectives" array. That array is an append-only delta (like PlanMessage, unlike the
/// full-snapshot "plan" array): each entry upserts by <see cref="ObjectiveId"/>, except
/// an entry with <c>active:"0"</c>, which means the objective was deleted and is removed
/// from the stored list entirely (so "deleted" is never represented as a flag here).
/// </summary>
public sealed record Objective(
    int    ObjectiveId,
    int    CountryId,
    string Title,
    string Description,
    int    Deadline,
    bool   Complete);
