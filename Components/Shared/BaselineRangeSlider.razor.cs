using System.Globalization;
using Microsoft.AspNetCore.Components;

namespace MSPChallenge_Client_Browser.Components.Shared;

public partial class BaselineRangeSlider : ComponentBase
{
    [Parameter] public double Value { get; set; }
    [Parameter] public string ValueUnit { get; set; } = "";
    [Parameter] public EventCallback<double> ValueChanged { get; set; }
    [Parameter] public double? BaselineValue { get; set; }
    [Parameter] public double Min { get; set; } = 0;
    [Parameter] public double Max { get; set; } = 100;
    [Parameter] public double Step { get; set; } = 0.01;
    [Parameter] public bool Disabled { get; set; }
    [Parameter] public string? AriaLabel { get; set; }
    [Parameter] public string? BaselineLabel { get; set; }

    private double Range => Max > Min ? Max - Min : 1;
    private double ClampedValue => Math.Clamp(Value, Min, Max);
    private double ValuePct => (ClampedValue - Min) / Range * 100.0;
    private double? BaselinePct => BaselineValue.HasValue
        ? (Math.Clamp(BaselineValue.Value, Min, Max) - Min) / Range * 100.0
        : null;

    private bool HasDelta => BaselineValue.HasValue && Math.Abs(ClampedValue - Math.Clamp(BaselineValue.Value, Min, Max)) > 0.005;

    private string BaselineTooltip => BaselineLabel
        ?? (BaselineValue.HasValue ? $"Current: {BaselineValue.Value:0.##}%" : string.Empty);

    private string CssVars
    {
        get
        {
            var valPct = ValuePct;
            var valPctStr = FormatInvariant(valPct);
            if (!BaselinePct.HasValue)
                return $"--slider-pct: {valPctStr};";

            var basePct = BaselinePct.Value;
            var deltaStart = Math.Min(valPct, basePct);
            var deltaEnd = Math.Max(valPct, basePct);
            return $"--slider-pct: {valPctStr}; --baseline-pct: {FormatInvariant(basePct)}; --delta-start: {FormatInvariant(deltaStart)}; --delta-end: {FormatInvariant(deltaEnd)};";
        }
    }

    private async Task HandleInputAsync(ChangeEventArgs e)
    {
        if (double.TryParse(e.Value?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
        {
            await ValueChanged.InvokeAsync(Math.Clamp(parsed, Min, Max));
        }
    }

    private static string FormatInvariant(double value) =>
        value.ToString("0.####", CultureInfo.InvariantCulture);
}
