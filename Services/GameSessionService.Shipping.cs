using System.Text.Json;
using MSPChallenge_Client_Browser.Models;
using MSPChallenge_Client_Browser.Utils;

namespace MSPChallenge_Client_Browser.Services;

/// <summary>
/// Partial class file for shipping safety zones. The values come solely from the "shipping" policies of plans.
/// </summary>
public partial class GameSessionService
{
    private static IEnumerable<PlanShippingSafetyZone> ParsePlanShippingSafetyZones(JsonElement policy)
    {
        if (!policy.TryGetProperty("shipping", out var shippingEl) || shippingEl.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var el in shippingEl.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;

            var layerId = ConversionUtils.GetNullableIntProp(el, "layer_id");
            var typeId = ConversionUtils.GetNullableIntProp(el, "entity_type_id");
            var countryId = ConversionUtils.GetNullableIntProp(el, "team_id");
            if (layerId is null || typeId is null || countryId is null || !el.TryGetProperty("restriction_size", out var sizeEl))
                continue;

            double size;
            if (sizeEl.ValueKind == JsonValueKind.Number)
                size = sizeEl.GetDouble();
            else if (sizeEl.ValueKind != JsonValueKind.String ||
                     !double.TryParse(sizeEl.GetString(), System.Globalization.NumberStyles.Any,
                         System.Globalization.CultureInfo.InvariantCulture, out size))
                continue;

            yield return new PlanShippingSafetyZone(layerId.Value, typeId.Value, countryId.Value, Math.Max(0, size));
        }
    }
}
