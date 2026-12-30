using System.Text.Json;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Partial class file for shipping safety zones. The values come solely from the "shipping" policies of plans.
/// </summary>
public partial class GameSessionService
{
    public ShippingSafetyZones GetShippingSafetyZones(Plan? plan, ShippingSafetyZoneDraft? draft)
    {
        // make temp list of all countries included in this plan's shipping safety zones
        // make another temp list of all layers included in this plan's shipping safety zones
        // get shipping safety zone definitions from all previous plans not on DRAFT or DELETED
        // foreach found previous plan, check if its shipping safety zones concern this plan's countries and layers
        // if so, add the restriction sizes of any layer types defined to Baseline

        // if there aren't any unsaved edits (draft) nor saved edits (this service), then it's simple: just use the baseline from previous plans or 0
        // so use this order to define Planned: draft, service, baseline, 0 

        // end result: big dictionary of baseline and draft shipping safety zones, where draft values can be from this component or a websocket message
        return new ShippingSafetyZones(
            Baseline: new Dictionary<int, Dictionary<string, Dictionary<int, double>>>(),
            Planned: new Dictionary<int, Dictionary<string, Dictionary<int, double>>>()
        );
    }
    
    private static IEnumerable<PlanShippingSafetyZone> ParsePlanShippingSafetyZones(JsonElement policy)
    {
        if (!policy.TryGetProperty("restriction_settings", out var shippingEl) || shippingEl.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var el in shippingEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;

            var layerId = ConversionUtils.GetStringProp(el, "layer_id");
            var typeId = ConversionUtils.GetIntProp(el, "entity_type_id");
            var countryId = ConversionUtils.GetIntProp(el, "team_id");
            if (string.IsNullOrEmpty(layerId) || countryId == 0 || !el.TryGetProperty("restriction_size", out var sizeEl))
                continue;
            
            double size;
            if (sizeEl.ValueKind == JsonValueKind.Number)
                size = sizeEl.GetDouble();
            else if (sizeEl.ValueKind != JsonValueKind.String ||
                     !double.TryParse(sizeEl.GetString(), System.Globalization.NumberStyles.Any,
                         System.Globalization.CultureInfo.InvariantCulture, out size))
                continue;

            yield return new PlanShippingSafetyZone(countryId, layerId, typeId, Math.Max(0, size));
        }
    }
}
