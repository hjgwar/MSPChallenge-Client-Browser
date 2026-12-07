// Number/unit formatting shared by the KPI dashboard charts and the map's energy labels.

export function formatValue(value) {
    // Small values (e.g. bycatch) keep three significant digits instead of rounding to 0.
    const options = Math.abs(value) < 1 ? { maximumSignificantDigits: 3 } : { maximumFractionDigits: 3 };
    return value.toLocaleString(undefined, options);
}

// Metric prefixes, largest first, so the first one whose threshold the value clears wins.
const SI_PREFIXES = [
    { threshold: 1e9, suffix: 'G' },
    { threshold: 1e6, suffix: 'M' },
    { threshold: 1e3, suffix: 'k' },
];

/**
 * Picks the metric prefix (k/M/G) for an axis maximum; no prefix (threshold 1) below the smallest.
 * @returns {{ threshold: number, suffix: string }}
 */
export function pickSiPrefix(maxValue) {
    const abs = Math.abs(maxValue);
    return SI_PREFIXES.find(p => abs >= p.threshold) ?? { threshold: 1, suffix: '' };
}

/**
 * Formats a value with an auto-scaled metric prefix (k/M/G) applied to baseUnit, e.g.
 * 2537343999 W -> "2.54 GW". Falls back to formatValue()+baseUnit below the smallest prefix.
 * Used for Energy KPI tooltips and the map's energy capacity labels (raw Watts).
 */
export function formatSiValue(value, baseUnit) {
    const abs = Math.abs(value);
    for (const { threshold, suffix } of SI_PREFIXES) {
        if (abs >= threshold) {
            const scaled = (value / threshold).toLocaleString(undefined, { maximumFractionDigits: 2 });
            return `${scaled} ${suffix}${baseUnit ?? ''}`;
        }
    }
    return `${formatValue(value)}${baseUnit ? ' ' + baseUnit : ''}`;
}
