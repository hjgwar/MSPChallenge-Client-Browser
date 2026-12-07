// KPI Dashboard widget rendering (bar chart + time-range slider) using D3 v7.
// Loaded as an ES module via Blazor JS interop. Multiple widgets can be mounted at once,
// so state is tracked per container id rather than via module-level singletons.
import * as d3 from 'https://cdn.jsdelivr.net/npm/d3@7/+esm';
import { makeDraggable } from './draggable.js';
import { formatValue, formatSiValue, pickSiPrefix } from './units.js';

const _widgetLayouts = new Map(); // widgetId -> cleanup fn
const _charts  = new Map(); // containerId -> cleanup fn
const _chartTokens = new Map(); // containerId -> latest scheduled render token
const _sliders = new Map(); // containerId -> { cleanup }

function sanitizeClass(name) {
    return String(name).replace(/[^a-zA-Z0-9]/g, '_');
}

// ── Bar tooltip ──────────────────────────────────────────────────────────────
// One shared element on <body> (not inside the widget, whose overflow would clip it).
// Blazor's enhanced navigation rebuilds <body>'s children and drops it, while this module (and
// the reference below) survives, so showTooltip() recreates the element whenever it was detached.

let _tooltipEl = null;

function prettyUnit(unit) {
    return unit ? unit.replace(/(\w)2\b/g, '$1\u00B2') : ''; // km2 -> km²
}

function escapeHtml(str) {
    return String(str).replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

/** @param {boolean} [isHtml] - true to set innerHTML (caller must escape any untrusted text itself); default sets plain textContent. */
function showTooltip(event, content, isHtml) {
    if (!_tooltipEl?.isConnected) {
        _tooltipEl = document.createElement('div');
        _tooltipEl.className = 'kpi-chart-tooltip';
        document.body.appendChild(_tooltipEl);
    }
    if (isHtml) _tooltipEl.innerHTML = content;
    else _tooltipEl.textContent = content;
    _tooltipEl.style.display = 'block';

    const gap = 14;
    const { width, height } = _tooltipEl.getBoundingClientRect();
    const fitsRight = event.clientX + gap + width <= window.innerWidth;
    _tooltipEl.style.left = (fitsRight ? event.clientX + gap : event.clientX - gap - width) + 'px';
    _tooltipEl.style.top  = Math.max(0, event.clientY - height / 2) + 'px';
}

function hideTooltip() {
    if (_tooltipEl) _tooltipEl.style.display = 'none';
}

// ── Plan-implementation map-pin markers ───────────────────────────────────────
// Shared by renderChart (one pin per month, above the bars) and renderPlanTimeline (one pin per
// row per month). A pin's apex always points down at (cx, apexY); its head/hole extend upward
// from there, so the same geometry works whether apexY sits in a chart's top margin or on a
// timeline row's baseline.

const NEUTRAL_PIN_COLOR = '#adb5bd'; // several plans/teams sharing one pin; matches --ui-text-muted

/** Groups marker objects by keyFn(marker), preserving each group's own items for later (e.g. a shared tooltip/click list). */
function groupPlanMarkers(markers, keyFn) {
    const map = new Map();
    for (const marker of markers) {
        const key = keyFn(marker);
        if (!map.has(key)) map.set(key, []);
        map.get(key).push(marker);
    }
    return map;
}

/** One row per plan: a team-coloured dot (matching .user-dot elsewhere in the app) + name + "(month label)". */
function planTooltipHtml(plans) {
    return plans.map(p =>
        `<div class="kpi-plan-marker-tooltip-row"><span class="user-dot" style="background:${p.color}"></span>${escapeHtml(p.name)} (${p.monthLabel})</div>`
    ).join('');
}

/**
 * Appends one map-pin icon (a <g class="kpi-plan-marker"> containing a tip triangle, head circle
 * and a punched-out "hole" circle) to `parent`, apex pointing down at (cx, apexY). `plans` is the
 * group of implemented plans this pin represents — colour follows the usual single-team-vs-several rule.
 */
function appendPlanPin(parent, cx, apexY, plans, dotNetRef) {
    const headR = 5, holeR = 2, tipLen = 9;
    const headCy = apexY - tipLen;
    const color = plans.length === 1 ? plans[0].color : NEUTRAL_PIN_COLOR;

    const pin = parent.append('g')
        .attr('class', 'kpi-plan-marker')
        .on('mouseenter mousemove', event => showTooltip(event, planTooltipHtml(plans), true))
        .on('mouseleave', hideTooltip)
        .on('click', event => {
            event.stopPropagation();
            hideTooltip();
            dotNetRef.invokeMethodAsync('OnPlanMarkersClicked',
                plans.map(p => p.planId), event.clientX, event.clientY, window.innerWidth);
        });

    // Tip merges into the head's lower half (same fill, no visible seam), then the head, then a
    // translucent "hole" tinted like the widget's own glass panel, for the classic map-pin look.
    pin.append('path')
        .attr('d', `M ${cx - headR * 0.9} ${headCy} L ${cx} ${apexY} L ${cx + headR * 0.9} ${headCy} Z`)
        .attr('fill', color);
    pin.append('circle')
        .attr('cx', cx).attr('cy', headCy).attr('r', headR)
        .attr('fill', color).attr('stroke', 'rgba(255,255,255,0.35)').attr('stroke-width', 1);
    pin.append('circle')
        .attr('cx', cx).attr('cy', headCy).attr('r', holeR)
        .attr('fill', 'rgba(33, 37, 41, 0.65)'); // matches --glass-bg

    return pin;
}

// ── Chart ────────────────────────────────────────────────────────────────────

/**
 * Renders a grouped, stacked or averaged bar chart for one KPI widget, plus (if any) small
 * plan-implementation markers above it, bound to the same per-month band scale as the bars.
 * @param {string} containerId
 * @param {string} seriesDataJson - JSON: { unit, siScale, mode: 'grouped'|'stacked'|'averaged', averageColor, series: [{ name, color, points: [{ month, label, value|null }] }], planMarkers: [{ month, planId, name, color, monthLabel }] }
 * @param dotNetRef - invoked as OnPlanMarkersClicked(planIds, clientX, clientY, viewportWidth) when a marker is clicked.
 */
export function renderWidget(containerId, seriesDataJson, dotNetRef) {
    const container = document.getElementById(containerId);
    if (!container) return;
    disposeChart(containerId);
    container.innerHTML = '';

    const data = JSON.parse(seriesDataJson);
    if (!data?.series?.length) {
        container.innerHTML = '<div class="kpi-widget-empty">No bars selected</div>';
        return;
    }

    // Guard against a stale scheduled frame drawing after a newer renderWidget() call for
    // the same container (which would append a second, overlapping SVG since renderChart
    // doesn't know about earlier in-flight calls).
    const token = (_chartTokens.get(containerId) || 0) + 1;
    _chartTokens.set(containerId, token);

    // Allow one animation frame so the container is fully laid out before measuring.
    requestAnimationFrame(() => {
        if (_chartTokens.get(containerId) !== token) return;
        renderChart(container, data, dotNetRef);
    });
    // Redraws on any size change of the container (widget resize/snap as well as window resize).
    const observer = new ResizeObserver(() => {
        requestAnimationFrame(() => {
            if (_chartTokens.get(containerId) !== token) return;
            renderChart(container, data, dotNetRef);
        });
    });
    observer.observe(container);
    _charts.set(containerId, () => { observer.disconnect(); container.innerHTML = ''; });
}

function renderChart(container, data, dotNetRef) {
    container.innerHTML = ''; // defensive: never stack multiple SVGs in the same container
    hideTooltip(); // the hovered bar may be about to be replaced, which fires no mouseleave
    const W = container.clientWidth  || 300;
    const H = container.clientHeight || 180;
    const margin = { top: 28, right: 8, bottom: 22, left: 42 };
    const innerW = Math.max(10, W - margin.left - margin.right);
    const innerH = Math.max(10, H - margin.top - margin.bottom);


    const months = Array.from(new Set(data.series.flatMap(s => s.points.map(p => p.month)))).sort((a, b) => a - b);
    if (months.length === 0) return;

    const mode = data.mode ?? 'grouped';
    const formatTooltipValue = v => data.siScale
        ? formatSiValue(v, data.unit)
        : formatValue(v) + (data.unit ? ' ' + prettyUnit(data.unit) : '');
    const bars = buildBars(data, months, mode, formatTooltipValue);

    const x = d3.scaleBand().domain(months).range([0, innerW]).padding(0.25);
    const xSub = d3.scaleBand().domain(bars.map(b => b.name)).range([0, x.bandwidth()]).padding(0.1);

    const maxValue = d3.max(bars.flatMap(b => b.points.map(p => p.y1))) || 1;
    const y = d3.scaleLinear().domain([0, maxValue * 1.1]).range([innerH, 0]).nice();

    const svg = d3.create('svg').attr('width', W).attr('height', H);
    const g = svg.append('g').attr('transform', `translate(${margin.left},${margin.top})`);

    // Label width budget decides how many ticks fit, so labels never overlap at any widget width.
    const tickLabelWidth = 62;
    const maxTicks = Math.max(1, Math.floor(innerW / tickLabelWidth));
    const tickStep = Math.ceil(months.length / maxTicks);
    const labelByMonth = new Map(data.series.flatMap(s => s.points.map(p => [p.month, p.label])));

    g.append('g')
        .attr('transform', `translate(0,${innerH})`)
        .call(d3.axisBottom(x)
            .tickValues(months.filter((_, i) => i % tickStep === 0))
            .tickFormat(m => labelByMonth.get(m) ?? m))
        .attr('font-family', null) // d3-axis forces sans-serif; inherit the app font instead
        .selectAll('text').attr('fill', '#f8f9fa').style('font-size', 'var(--font-size-small)');

    // With SI scaling, one prefix is chosen from the axis maximum and shown in the axis title
    // (e.g. "GW"), so the tick labels themselves only need to show plain numbers.
    const siPrefix = data.siScale ? pickSiPrefix(y.domain()[1]) : null;

    g.append('g')
        .call(d3.axisLeft(y).ticks(4).tickFormat(v => siPrefix ? formatValue(v / siPrefix.threshold) : v))
        .attr('font-family', null)
        .selectAll('text').attr('fill', '#f8f9fa').style('font-size', 'var(--font-size-small)');

    g.selectAll('.domain, .tick line').attr('stroke', '#6c757d');

    if (data.unit) {
        svg.append('text')
            .attr('x', 4).attr('y', 11)
            .attr('fill', '#adb5bd').style('font-size', 'var(--font-size-small)')
            .text(siPrefix ? `${siPrefix.suffix}${data.unit}` : prettyUnit(data.unit));
    }

    // Grouped bars share a month's band side by side; stacked and averaged bars fill it.
    const grouped = mode === 'grouped';
    for (const bar of bars) {
        g.selectAll(`rect.bar-${sanitizeClass(bar.name)}`)
            .data(bar.points)
            .join('rect')
            .attr('class', `bar-${sanitizeClass(bar.name)}`)
            .attr('x', d => x(d.month) + (grouped ? xSub(bar.name) : 0))
            .attr('width', grouped ? xSub.bandwidth() : x.bandwidth())
            .attr('y', d => y(Math.max(d.y0, d.y1)))
            .attr('height', d => Math.abs(y(d.y1) - y(d.y0)))
            .attr('fill', bar.color)
            .on('mouseenter mousemove', (event, d) => showTooltip(event, d.tooltip))
            .on('mouseleave', hideTooltip);
    }

    // Plan-implementation markers: one map-pin icon per month that has implemented plans, bound to
    // the same per-month band scale as the bars above, drawn in the unused top margin (negative
    // g-local y, which still maps to a positive, visible SVG y since margin.top is larger than the
    // pin height). This ties marker density to whatever range the player has zoomed the chart to —
    // the same scale bars already use — rather than the whole session timeline. Several plans
    // sharing a month still draw as a single pin (not one per plan) to avoid clutter.
    if (data.planMarkers?.length) {
        const apexY = -2; // apex sits just above the plot area
        const markersByMonth = groupPlanMarkers(data.planMarkers, m => m.month);
        const markerG = g.append('g').attr('class', 'kpi-plan-markers');
        for (const plans of markersByMonth.values()) {
            const month = plans[0].month;
            if (!months.includes(month)) continue; // outside the band scale's domain (shouldn't happen; defensive)
            const cx = x(month) + x.bandwidth() / 2;
            appendPlanPin(markerG, cx, apexY, plans, dotNetRef);
        }
    }

    container.appendChild(svg.node());
}


/**
 * Turns the widget's series into drawable bar segments { month, y0, y1, tooltip } per mode:
 *  - grouped:  one bar per series per month (a missing value draws as 0);
 *  - stacked:  the series stacked in order, so each month's bar reaches the sum of its values;
 *  - averaged: a single bar per month with the mean of the series that have a value.
 */
function buildBars(data, months, mode, formatValueText) {
    if (mode === 'averaged') {
        const points = [];
        for (const month of months) {
            const values = data.series
                .map(s => s.points.find(p => p.month === month)?.value)
                .filter(v => v !== null && v !== undefined);
            if (values.length === 0) continue;
            const mean = d3.mean(values);
            points.push({ month, y0: 0, y1: mean, tooltip: `Average of ${values.length} bars: ${formatValueText(mean)}` });
        }
        return [{ name: 'Average', color: data.averageColor ?? '#3388ff', points }];
    }

    const running = new Map(months.map(m => [m, 0])); // per month: top of the stack so far
    const totals = new Map();
    if (mode === 'stacked') {
        for (const s of data.series)
            for (const p of s.points) totals.set(p.month, (totals.get(p.month) ?? 0) + (p.value ?? 0));
    }

    return data.series.map(s => ({
        name: s.name,
        color: s.color,
        points: s.points.map(p => {
            const value = p.value ?? 0;
            const y0 = mode === 'stacked' ? running.get(p.month) : 0;
            const y1 = y0 + value;
            if (mode === 'stacked') running.set(p.month, y1);
            const tooltip = mode === 'stacked'
                ? `${s.name}: ${formatValueText(value)} (total: ${formatValueText(totals.get(p.month))})`
                : `${s.name}: ${formatValueText(value)}`;
            return { month: p.month, y0, y1, tooltip };
        }),
    }));
}

// ── Plan implementation timeline ──────────────────────────────────────────────

/**
 * Renders a "plan implementation timeline": one horizontal row per country/team (plus the Admin
 * and Region Manager pseudo-teams), with a map-pin marker (shared with renderChart's own markers)
 * at each month that team implemented a plan. The currently-viewed country's row is highlighted.
 * Uses a continuous time scale with year gridlines (unlike the bar chart, there's no per-month
 * banded data to align against here) bound to the slider's own currently-displayed range, so
 * marker density follows the player's zoom level rather than the whole session timeline.
 * @param {string} containerId
 * @param {string} payloadJson - JSON: { startMonth, endMonth, yearTicks: [{month, label}], rows: [{countryId, color, highlighted}], plans: [{countryId, month, planId, name, color, monthLabel}] }
 * @param dotNetRef - invoked as OnPlanMarkersClicked(planIds, clientX, clientY, viewportWidth) when a marker is clicked.
 */
export function renderPlanTimeline(containerId, payloadJson, dotNetRef) {
    const container = document.getElementById(containerId);
    if (!container) return;
    disposeChart(containerId); // reuses the bar chart's own per-container cleanup/token bookkeeping
    container.innerHTML = '';

    const data = JSON.parse(payloadJson);
    if (!data?.rows?.length) {
        container.innerHTML = '<div class="kpi-widget-empty">No teams in this session</div>';
        return;
    }

    const token = (_chartTokens.get(containerId) || 0) + 1;
    _chartTokens.set(containerId, token);

    requestAnimationFrame(() => {
        if (_chartTokens.get(containerId) !== token) return;
        drawPlanTimeline(container, data, dotNetRef);
    });
    const observer = new ResizeObserver(() => {
        requestAnimationFrame(() => {
            if (_chartTokens.get(containerId) !== token) return;
            drawPlanTimeline(container, data, dotNetRef);
        });
    });
    observer.observe(container);
    _charts.set(containerId, () => { observer.disconnect(); container.innerHTML = ''; });
}

function drawPlanTimeline(container, data, dotNetRef) {
    container.innerHTML = '';
    hideTooltip();
    const W = container.clientWidth  || 300;
    const H = container.clientHeight || 180;
    const margin = { top: 20, right: 8, bottom: 6, left: 8 };
    const innerW = Math.max(10, W - margin.left - margin.right);
    const innerH = Math.max(10, H - margin.top - margin.bottom);

    const domainMax = data.endMonth > data.startMonth ? data.endMonth : data.startMonth + 1;
    const x = d3.scaleLinear().domain([data.startMonth, domainMax]).range([0, innerW]).clamp(true);
    const rowH = innerH / data.rows.length;

    const svg = d3.create('svg').attr('width', W).attr('height', H);
    const g = svg.append('g').attr('transform', `translate(${margin.left},${margin.top})`);

    // Year gridlines + labels along the top, thinned to fit the available width (same tick-budget
    // approach as the bar chart's own x-axis).
    const tickLabelWidth = 50;
    const maxTicks = Math.max(1, Math.floor(innerW / tickLabelWidth));
    const tickStep = Math.ceil((data.yearTicks?.length || 1) / maxTicks);
    const shownTicks = (data.yearTicks || []).filter((_, i) => i % tickStep === 0);
    for (const tick of shownTicks) {
        const tx = x(tick.month);
        g.append('line')
            .attr('class', 'kpi-plan-timeline-gridline')
            .attr('x1', tx).attr('x2', tx).attr('y1', 0).attr('y2', innerH);
        g.append('text')
            .attr('class', 'kpi-plan-timeline-year-label')
            .attr('x', tx).attr('y', -6)
            .text(tick.label);
    }

    // Row highlight (selected country) + a subtle baseline each pin's apex sits on.
    data.rows.forEach((row, i) => {
        const rowTop = i * rowH;
        if (row.highlighted) {
            g.append('rect')
                .attr('class', 'kpi-plan-timeline-row-highlight')
                .attr('x', 0).attr('y', rowTop).attr('width', innerW).attr('height', rowH);
        }
        g.append('line')
            .attr('class', 'kpi-plan-timeline-row-baseline')
            .attr('x1', 0).attr('x2', innerW)
            .attr('y1', rowTop + rowH - 4).attr('y2', rowTop + rowH - 4);
    });

    // One pin per (country, month) — several plans by the same team the same month still share one pin.
    const rowIndexByCountry = new Map(data.rows.map((r, i) => [r.countryId, i]));
    const groups = groupPlanMarkers(data.plans, p => `${p.countryId}:${p.month}`);
    const markerG = g.append('g').attr('class', 'kpi-plan-markers');
    for (const plans of groups.values()) {
        const rowIndex = rowIndexByCountry.get(plans[0].countryId);
        if (rowIndex === undefined) continue; // defensive: plan's country isn't a known row
        const cx = x(plans[0].month);
        const apexY = rowIndex * rowH + rowH - 4;
        appendPlanPin(markerG, cx, apexY, plans, dotNetRef);
    }

    container.appendChild(svg.node());
}

export function disposeChart(containerId) {
    hideTooltip();
    _charts.get(containerId)?.();
    _charts.delete(containerId);
}

/** Viewport position of an element, for placing viewport-fixed popups next to it. */
export function getElementRect(elementId) {
    const rect = document.getElementById(elementId)?.getBoundingClientRect();
    return { left: rect?.left ?? 0, bottom: rect?.bottom ?? 0, viewportWidth: window.innerWidth };
}

// ── Time-range slider (d3-brush) ──────────────────────────────────────────────

/**
 * Renders a two-handle horizontal range slider spanning [minMonth, maxMonth], with the selected
 * start and end month shown below the edges of the selection. It redraws itself whenever its
 * container changes size.
 * monthLabels[i] is the display text of month (minMonth + i).
 * Invokes dotNetRef.OnRangeChanged(startMonth, endMonth) when the player has dragged a handle.
 */
export function renderRangeSlider(containerId, minMonth, maxMonth, selectedStart, selectedEnd, monthLabels, dotNetRef) {
    const container = document.getElementById(containerId);
    if (!container) return;
    disposeRangeSlider(containerId);

    const clampedMax = Math.max(minMonth, maxMonth);
    // A zero-width domain (e.g. session still at month 0) makes scaleLinear divide by zero
    // and return NaN, which breaks brush.move() and throws inside this function.
    const domainMax = clampedMax > minMonth ? clampedMax : minMonth + 1;
    const state = { start: selectedStart ?? minMonth, end: selectedEnd ?? clampedMax };
    const labelOf = month => monthLabels?.[month - minMonth] ?? String(month);


    const margin = 10;        // room for the handles, which straddle the ends of the track
    const trackH = 8, handleH = 20, trackY = 11;
    const labelGap = 6;
    const clamp = (v, lo, hi) => Math.max(lo, Math.min(hi, v));

    let drawnSize = '';
    const draw = () => {
        const W = container.clientWidth || 240;
        const H = container.clientHeight || 44;
        drawnSize = `${W}x${H}`;
        container.innerHTML = '';

        const innerW = Math.max(10, W - margin * 2);
        const scale = d3.scaleLinear().domain([minMonth, domainMax]).range([0, innerW]).clamp(true);
        const toMonth = x => Math.round(scale.invert(x));

        const svg = d3.create('svg').attr('width', W).attr('height', H);
        const g = svg.append('g').attr('transform', `translate(${margin},0)`);

        g.append('rect').attr('class', 'kpi-slider-track')
            .attr('x', 0).attr('y', trackY - trackH / 2).attr('width', innerW).attr('height', trackH).attr('rx', trackH / 2);
        const fill = g.append('rect').attr('class', 'kpi-slider-fill')
            .attr('y', trackY - trackH / 2).attr('height', trackH);

        const labelStart = svg.append('text').attr('class', 'kpi-slider-label').attr('y', H - 4);
        const labelEnd   = svg.append('text').attr('class', 'kpi-slider-label').attr('y', H - 4);

        // x0/x1 are the selection edges in track pixels.
        const update = (x0, x1) => {
            fill.attr('x', x0).attr('width', Math.max(0, x1 - x0));

            const m0 = toMonth(x0), m1 = toMonth(x1);
            labelStart.text(labelOf(m0));
            labelEnd.text(m0 === m1 ? '' : labelOf(m1));

            const w0 = labelStart.node().getBBox().width;
            const w1 = m0 === m1 ? 0 : labelEnd.node().getBBox().width;
            // 1px inset: glyphs overhang their text box slightly, which would clip at the SVG edge.
            let lx = clamp(margin + x0 - w0 / 2, 1, W - w0 - 1);
            let rx = clamp(margin + x1 - w1 / 2, 1, W - w1 - 1);
            if (m0 === m1 || lx + w0 + labelGap > rx) {
                // Too close together: show the labels side by side, centred under the selection.
                const total = w0 + (w1 ? labelGap + w1 : 0);
                lx = clamp(margin + (x0 + x1) / 2 - total / 2, 1, Math.max(1, W - total - 1));
                rx = lx + w0 + labelGap;
            }
            labelStart.attr('x', lx);
            labelEnd.attr('x', rx);
        };

        // d3-brush makes its handles handleSize taller than the extent (half of it above, half below),
        // so the extent is shrunk by that amount to get handles of exactly handleH, centred on the track.
        const handleSize = 8;
        const extentH = handleH - handleSize;
        const brush = d3.brushX()
            .extent([[0, trackY - extentH / 2], [innerW, trackY + extentH / 2]])
            .handleSize(handleSize)
            .on('start brush end', event => {
                if (!event.selection) {
                    // A plain click on the track clears a brush; put the current selection back.
                    if (event.type === 'end' && event.sourceEvent)
                        brushG.call(brush.move, [scale(state.start), scale(state.end)]);
                    return;
                }
                const [x0, x1] = event.selection;
                update(x0, x1);

                // event.sourceEvent is only set for genuine user drags, so our own programmatic
                // brush.move() calls never loop between JS and .NET.
                if (event.type === 'end' && event.sourceEvent) {
                    state.start = toMonth(x0);
                    state.end   = toMonth(x1);
                    dotNetRef.invokeMethodAsync('OnRangeChanged', state.start, state.end);
                }
            });

        // The SVG must be in the DOM before brush.move(), because update() measures label widths.
        container.appendChild(svg.node());
        const brushG = g.append('g').attr('class', 'kpi-slider-brush').call(brush);
        brushG.call(brush.move, [scale(state.start), scale(state.end)]);
    };

    draw();

    let frame = 0;
    const observer = new ResizeObserver(() => {
        cancelAnimationFrame(frame);
        frame = requestAnimationFrame(() => {
            if (`${container.clientWidth || 240}x${container.clientHeight || 44}` !== drawnSize) draw();
        });
    });
    observer.observe(container);

    _sliders.set(containerId, {
        cleanup: () => { cancelAnimationFrame(frame); observer.disconnect(); container.innerHTML = ''; }
    });
}
export function disposeRangeSlider(containerId) {
    _sliders.get(containerId)?.cleanup?.();
    _sliders.delete(containerId);
}

// ── Widget layout (drag to move, native resize handle snapped to grid spans) ──

// The grid itself is the source of truth: read the resolved track sizes rather than
// duplicating the CSS (auto-fill columns, grid-auto-rows, gap) here.
function gridMetrics(grid) {
    const cs = getComputedStyle(grid);
    const rect = grid.getBoundingClientRect();
    const colWidths = cs.gridTemplateColumns.split(' ').map(parseFloat);
    return {
        columns: colWidths.length,
        colStep: colWidths[0] + parseFloat(cs.columnGap),
        rowStep: parseFloat(cs.gridAutoRows) + parseFloat(cs.rowGap),
        colGap:  parseFloat(cs.columnGap),
        rowGap:  parseFloat(cs.rowGap),
        originX: rect.left + parseFloat(cs.borderLeftWidth) + parseFloat(cs.paddingLeft),
        originY: rect.top  + parseFloat(cs.borderTopWidth)  + parseFloat(cs.paddingTop),
    };
}

const MIN_SPAN_W = 3; // narrower than this can't fit a legend row, the chart and the title bar
const MIN_SPAN_H = 2;

/**
 * Wires up moving (drag the title bar) and resizing (native CSS resize handle) of one widget.
 * Both gestures are converted to grid cells and reported to
 * dotNetRef.OnMoved(column, row, columnCount) / dotNetRef.OnResized(spanW, spanH, columnCount).
 */
export function initWidgetLayout(widgetId, dotNetRef) {
    const widgetEl = document.getElementById(widgetId);
    if (!widgetEl) return;
    disposeWidgetLayout(widgetId);

    const cleanups = [];

    const handle = widgetEl.querySelector('.kpi-widget-title');
    if (handle) {
        cleanups.push(makeDraggable(handle, {
            onStart: () => widgetEl.classList.add('kpi-widget--dragging'),
            onMove: (dx, dy) => { widgetEl.style.transform = `translate(${dx}px, ${dy}px)`; },
            onEnd: (dx, dy, cancelled) => {
                // Measure while the drag transform is still applied.
                const rect = widgetEl.getBoundingClientRect();
                widgetEl.classList.remove('kpi-widget--dragging');
                widgetEl.style.transform = '';
                if (cancelled || (Math.abs(dx) < 3 && Math.abs(dy) < 3)) return;

                const m = gridMetrics(widgetEl.parentElement);
                const column = Math.round((rect.left - m.originX) / m.colStep);
                const row    = Math.round((rect.top  - m.originY) / m.rowStep);
                dotNetRef.invokeMethodAsync('OnMoved', column, row, m.columns);
            },
        }));
    }

    // The browser's resize handle sets inline width/height on the element. Once the gesture
    // settles, convert that to grid spans and clear it so the grid placement takes over again.
    let timer;
    const observer = new ResizeObserver(() => {
        if (!widgetEl.style.width && !widgetEl.style.height) return; // grid-driven change, not a user resize
        clearTimeout(timer);
        timer = setTimeout(() => {
            const m = gridMetrics(widgetEl.parentElement);
            const w = Math.max(MIN_SPAN_W, Math.round((widgetEl.offsetWidth  + m.colGap) / m.colStep));
            const h = Math.max(MIN_SPAN_H, Math.round((widgetEl.offsetHeight + m.rowGap) / m.rowStep));
            widgetEl.style.width = widgetEl.style.height = '';
            dotNetRef.invokeMethodAsync('OnResized', w, h, m.columns);
        }, 150);
    });
    observer.observe(widgetEl);
    cleanups.push(() => { clearTimeout(timer); observer.disconnect(); });

    _widgetLayouts.set(widgetId, () => cleanups.forEach(fn => fn()));
}

export function disposeWidgetLayout(widgetId) {
    _widgetLayouts.get(widgetId)?.();
    _widgetLayouts.delete(widgetId);
}