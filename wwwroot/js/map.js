// MSP Challenge OpenLayers interop module
// Requires: ol (OpenLayers global) and proj4 (global) loaded before this module.

import { makeDraggable } from './draggable.js';
import { formatSiValue } from './units.js';

// Register EPSG:3035 (ETRS89 / LAEA Europe) with proj4 and tell OpenLayers about it.
proj4.defs('EPSG:3035',
    '+proj=laea +lat_0=52 +lon_0=10 +x_0=4321000 +y_0=3210000 ' +
    '+ellps=GRS80 +towgs84=0,0,0,0,0,0,0 +units=m +no_defs');
ol.proj.proj4.register(proj4);

let map = null;
const vectorLayers = {};  // layerId -> ol.layer.Vector
const rasterLayers = {};  // layerId -> ol.layer.Image
// Stores the original (pre-colormap) greyscale canvas per raster layer for click hit-testing.
const rasterRawCanvases = {};  // layerId -> { canvas: OffscreenCanvas, extent: [minX,minY,maxX,maxY] }

// Energy geometry id -> "capacity / maxcapacity" label text. Looked up while styling (rather than
// stored on the features) because layers and projected features are rebuilt often.
let energyOutputLabels = new Map();
// Map resolution (metres per pixel) below which energy labels are drawn; zoomed out, hundreds of
// cable and source labels would overlap.
const ENERGY_LABEL_MAX_RESOLUTION = 50;

// Decode a data URL into an OffscreenCanvas (preserving the raw pixel data).
function decodeToOffscreenCanvas(dataUrl) {
    return new Promise((resolve, reject) => {
        const img = new Image();
        img.onload = () => {
            try {
                const oc = new OffscreenCanvas(img.width, img.height);
                oc.getContext('2d').drawImage(img, 0, 0);
                resolve(oc);
            } catch (e) { reject(e); }
        };
        img.onerror = reject;
        img.src = dataUrl;
    });
}

// ── Public exports ───────────────────────────────────────────────────────────

/**
 * Initialise the OpenLayers map bound to the given element.
 * The view starts at a neutral EPSG:3035 centre and is immediately
 * overridden by fitToPlayArea() (cold start) or setView() (warm return).
 * @param {string} elementId - id of the container div
 */
export function initMap(elementId) {
    if (map) { map.setTarget(null); map = null; }

    map = new ol.Map({
        target: elementId,
        controls: [],
        layers: [],
        // A click may move the mouse a few pixels; without this it drags (and moves geometry) instead.
        moveTolerance: 5,
        view: new ol.View({
            projection: 'EPSG:3035',
            // Neutral centre of the EPSG:3035 suggested extent.
            // This placeholder is always overridden within the same render cycle:
            //   cold start  → fitToPlayArea()  fits to the _PLAYAREA layer extent
            //   warm return → setView()        restores the saved camera position
            center: [4321000, 3210000],
            zoom: 4
        })
    });
}

/**
 * Add a vector layer from MSP geometry objects (api/Layer/Get payload).
 * Coordinates are in EPSG:3035 — fed directly to OpenLayers without reprojection.
 * Polygon holes are resolved via the subtractive id array.
 *
 * @param {string} layerId        - unique layer id
 * @param {string} geometriesJson - JSON string of the payload array
 * @param {string} geoType        - layer_geotype (polygon, line, point, …)
 * @param {string} color          - hex colour string
 */
export function addVectorLayer(layerId, geometriesJson, geoType, typeColors, visible = true, labelKey = null) {
    removeLayer(layerId);

    const geometries = JSON.parse(geometriesJson);
    const gt = (geoType || 'polygon').toLowerCase();
    // Normalise: single string → single-element array
    const colors = Array.isArray(typeColors) ? typeColors : [typeColors || '#3388ff'];

    // Build id → coordinates lookup so subtractive holes can be resolved
    const coordsById = {};
    for (const g of geometries) {
        if (Array.isArray(g.geometry)) coordsById[g.id] = g.geometry;
    }

    const features = [];
    for (const g of geometries) {
        if (!Array.isArray(g.geometry) || g.geometry.length === 0) continue;

        let olGeom;
        if (gt === 'polygon' || gt === 'polygons') {
            // Exterior ring + subtractive interior rings (holes)
            const rings = [g.geometry];
            if (Array.isArray(g.subtractive)) {
                for (const holeId of g.subtractive) {
                    if (coordsById[holeId]) rings.push(coordsById[holeId]);
                }
            }
            olGeom = new ol.geom.Polygon(rings);
        } else if (gt === 'line' || gt === 'lines') {
            olGeom = new ol.geom.LineString(g.geometry);
        } else {
            olGeom = new ol.geom.Point(g.geometry[0] ?? [0, 0]);
        }

        const labelVal = (labelKey && g.data && typeof g.data === 'object')
            ? String(g.data[labelKey] ?? '')
            : '';

        features.push(new ol.Feature({ geometry: olGeom, mspId: g.id, mspType: (parseInt(g.type, 10) || 0), mspTypes: String(g.type ?? 0), mspCountry: (parseInt(g.country, 10) || 0), mspLabel: labelVal, mspData: g.data ?? {} }));
    }

    // Register the (possibly empty) layer even when the base dataset has no features yet — e.g.
    // "Energy Cables" layers that only ever contain plan-added geometry. applyPlanProjection/
    // showPlanGeometry need vectorLayers[layerId] to exist so they can add features onto it later.
    const labelFontPx = fontSizePx('--font-size-small');

    const styleFunction = (feature, resolution) => {
        if (feature.get('_projHidden')) return null;
        if (_drawTargetLayerId !== null && layerId !== _drawTargetLayerId && _planLayerIds.includes(layerId)) {
            return otherLayerBaseStyle;
        }
        const idx = feature.get('mspType') ?? 0;
        const hex = colors[idx] ?? colors[0] ?? '#3388ff';
        const energyLabel = resolution < ENERGY_LABEL_MAX_RESOLUTION
            ? energyOutputLabels.get(String(feature.get('mspId')))
            : undefined;
        const label = energyLabel ?? ((labelKey && resolution < 5000) ? (feature.get('mspLabel') || '') : '');
        const isPoint = feature.getGeometry()?.getType() === 'Point';
        return new ol.style.Style({
            fill:   new ol.style.Fill({ color: hexToRgba(hex, 0.45) }),
            stroke: new ol.style.Stroke({ color: hexToRgba(hex, 0.9), width: 1.5 }),
            image:  new ol.style.Circle({
                radius: 5,
                fill:   new ol.style.Fill({ color: hexToRgba(hex, 0.45) }),
                stroke: new ol.style.Stroke({ color: hexToRgba(hex, 0.9), width: 1 })
            }),
            text: label ? new ol.style.Text({
                text: label,
                font: `${labelFontPx}px/1 sans-serif`,
                fill:   new ol.style.Fill({ color: '#ffffff' }),
                stroke: new ol.style.Stroke({ color: '#333333', width: 2.5 }),
                offsetY: (isPoint || energyLabel === undefined) ? -14 : 0, // energy labels on polygons/lines sit on the shape itself
                overflow: true
            }) : null
        });
    };

    const layer = new ol.layer.Vector({
        source: new ol.source.Vector({ features }),
        style: styleFunction
    });

    layer.setVisible(visible);
    layer.getSource().on('change', scheduleShippingZones);
    map.addLayer(layer);
    vectorLayers[layerId] = layer;
    scheduleShippingZones();
}

/**
 * Replaces the per-geometry energy output used for "capacity / maxcapacity" map labels and
 * restyles the vector layers. Only features whose mspId has an entry are labelled.
 * @param {string} outputJson - JSON: [{ id, capacity, maxCapacity }] in Watts
 */
export function setEnergyOutputLabels(outputJson) {
    energyOutputLabels = new Map(JSON.parse(outputJson).map(o => [
        String(o.id),
        `${formatSiValue(o.capacity, 'W')} / ${formatSiValue(o.maxCapacity, 'W')}`
    ]));
    for (const layer of Object.values(vectorLayers)) {
        if (typeof layer.getSource === 'function') layer.changed();
    }
}

/**
 * Linearly interpolate between two RGBA arrays.
 */
function lerpColor(c1, c2, t) {
    return [
        Math.round(c1[0] + (c2[0] - c1[0]) * t),
        Math.round(c1[1] + (c2[1] - c1[1]) * t),
        Math.round(c1[2] + (c2[2] - c1[2]) * t),
        Math.round(c1[3] + (c2[3] - c1[3]) * t)
    ];
}

/**
 * Remap greyscale pixels using a colour map, with optional smooth interpolation.
 * @param {string}      dataUrl     - data: URL of the source PNG
 * @param {Array|null}  colorMap    - [{value: number, rgba: [r,g,b,a]}, ...] sorted ascending by value (0-255 scale)
 * @param {number|null} minCutoff   - grey value (0-255); pixels <= this become fully transparent
 * @param {boolean}     interpolate - true = smooth lerp between stops; false = hard step at each stop
 * @returns {Promise<string>} - data: URL of the recoloured PNG
 */
function applyRasterColorMap(dataUrl, colorMap, minCutoff, interpolate) {
    return new Promise((resolve) => {
        const img = new Image();
        img.onload = () => {
            const canvas = document.createElement('canvas');
            canvas.width  = img.width;
            canvas.height = img.height;
            const ctx  = canvas.getContext('2d');
            ctx.drawImage(img, 0, 0);
            const imgd = ctx.getImageData(0, 0, canvas.width, canvas.height);
            const d    = imgd.data;

            for (let i = 0; i < d.length; i += 4) {
                if (d[i + 3] === 0) continue; // preserve fully transparent pixels
                const grey = d[i]; // R channel (greyscale source: R = G = B)

                // Minimum value cutoff: make low-value pixels fully transparent
                if (minCutoff !== null && minCutoff !== undefined && grey < minCutoff) {
                    d[i + 3] = 0;
                    continue;
                }

                if (!colorMap || colorMap.length === 0) continue;

                let mapped;
                if (interpolate && colorMap.length > 1) {
                    // Smooth lerp: find the two bracketing stops and blend
                    if (grey <= colorMap[0].value) {
                        mapped = colorMap[0].rgba;
                    } else if (grey >= colorMap[colorMap.length - 1].value) {
                        mapped = colorMap[colorMap.length - 1].rgba;
                    } else {
                        for (let k = 0; k < colorMap.length - 1; k++) {
                            if (grey >= colorMap[k].value && grey <= colorMap[k + 1].value) {
                                const span = colorMap[k + 1].value - colorMap[k].value;
                                const t    = span > 0 ? (grey - colorMap[k].value) / span : 0;
                                mapped = lerpColor(colorMap[k].rgba, colorMap[k + 1].rgba, t);
                                break;
                            }
                        }
                    }
                } else {
                    // Hard step: first stop whose value >= grey
                    mapped = colorMap[colorMap.length - 1].rgba;
                    for (const entry of colorMap) {
                        if (grey <= entry.value) { mapped = entry.rgba; break; }
                    }
                }

                d[i]     = mapped[0];
                d[i + 1] = mapped[1];
                d[i + 2] = mapped[2];
                d[i + 3] = mapped[3];
            }

            ctx.putImageData(imgd, 0, 0);
            resolve(canvas.toDataURL('image/png'));
        };
        img.src = dataUrl;
    });
}

/**
 * Add a raster image layer (api/Layer/GetRaster payload).
 * @param {string}      layerId     - unique layer id
 * @param {string}      imageData   - base64-encoded PNG (with or without data-URI prefix)
 * @param {number[][]}  projBounds  - [[x1,y1],[x2,y2]] in EPSG:3035
 * @param {number}      opacity     - 0–1
 * @param {boolean}     visible
 * @param {Array|null}  colorMap    - [{value, rgba:[r,g,b,a]}, ...] sorted ascending; null = no remapping
 * @param {number|null} minCutoff   - grey value (0-255); pixels <= this become transparent
 * @param {boolean}     interpolate - smooth lerp between colour stops (default true)
 */
export async function addRasterLayer(layerId, imageData, projBounds, opacity, visible = true, colorMap = null, minCutoff = null, interpolate = true) {
    removeLayer(layerId);

    // OL ImageStatic extent: [minX, minY, maxX, maxY]
    const extent = [projBounds[0][0], projBounds[0][1], projBounds[1][0], projBounds[1][1]];
    let dataUrl = imageData.startsWith('data:')
        ? imageData
        : `data:image/png;base64,${imageData}`;

    // Decode the original greyscale data before any colour-mapping so we can
    // hit-test clicks against the raw grey value (not the colourised output).
    try {
        const rawCanvas = await decodeToOffscreenCanvas(dataUrl);
        rasterRawCanvases[layerId] = { canvas: rawCanvas, extent };
    } catch (_) { /* OffscreenCanvas not available or image failed – hit-test will be skipped */ }

    if ((colorMap && colorMap.length > 0) || minCutoff !== null) {
        dataUrl = await applyRasterColorMap(dataUrl, colorMap, minCutoff, interpolate);
    }

    const layer = new ol.layer.Image({
        source: new ol.source.ImageStatic({
            url: dataUrl,
            projection: 'EPSG:3035',
            imageExtent: extent
        }),
        opacity: opacity ?? 0.9
    });

    layer.setVisible(visible);
    map.addLayer(layer);
    rasterLayers[layerId] = layer;
}

export function setLayerZIndex(layerId, zIndex) {
    const layer = vectorLayers[layerId] ?? rasterLayers[layerId];
    if (layer) layer.setZIndex(zIndex);
    scheduleShippingZones();
}

export function setLayerVisible(layerId, visible) {
    const layer = vectorLayers[layerId] ?? rasterLayers[layerId];
    if (layer) layer.setVisible(visible);
    scheduleShippingZones();
}

export function removeLayer(layerId) {
    if (vectorLayers[layerId]) {
        map.removeLayer(vectorLayers[layerId]);
        delete vectorLayers[layerId];
        scheduleShippingZones();
    }
    if (rasterLayers[layerId]) {
        map.removeLayer(rasterLayers[layerId]);
        delete rasterLayers[layerId];
    }
    if (rasterRawCanvases[layerId]) {
        delete rasterRawCanvases[layerId];
    }
}

export function fitToLayer(layerId) {
    if (vectorLayers[layerId]) {
        const extent = vectorLayers[layerId].getSource().getExtent();
        if (!ol.extent.isEmpty(extent)) {
            map.getView().fit(extent, { padding: [20, 20, 20, 20], duration: 500 });
        }
    } else if (rasterLayers[layerId]) {
        const extent = rasterLayers[layerId].getSource().getImageExtent();
        if (extent) {
            map.getView().fit(extent, { padding: [20, 20, 20, 20], duration: 500 });
        }
    }
}

/**
 * Fit the view to the given layer with no padding so that either the horizontal
 * or vertical edges of the layer extent align exactly with the viewport edges.
 * Used for the _PLAYAREA layer to set the initial view.
 */
function fitExtentCover(extent) {
    const view     = map.getView();
    const mapSize  = map.getSize();   // [width, height] in CSS px
    const extW     = ol.extent.getWidth(extent);
    const extH     = ol.extent.getHeight(extent);
    // "cover": use the smaller resolution (higher zoom) so no empty space remains
    const res      = Math.min(extW / mapSize[0], extH / mapSize[1]);
    view.setCenter(ol.extent.getCenter(extent));
    view.setResolution(res);
}

export function fitToPlayArea(layerId) {
    if (vectorLayers[layerId]) {
        const extent = vectorLayers[layerId].getSource().getExtent();
        if (!ol.extent.isEmpty(extent)) {
            fitExtentCover(extent);
        }
    } else if (rasterLayers[layerId]) {
        const extent = rasterLayers[layerId].getSource().getImageExtent();
        if (extent) {
            fitExtentCover(extent);
        }
    }
}

export function setView(lat, lng, zoom, animate = true) {
    if (!map) return;
    const center = ol.proj.transform([lng, lat], 'EPSG:4326', 'EPSG:3035');
    const view = map.getView();
    if (animate) {
        view.animate({ center, zoom, duration: 300 });
    } else {
        view.setCenter(center);
        view.setZoom(zoom);
    }
}

export function getViewState() {
    if (!map) return null;
    const view = map.getView();
    if (!view) return null;
    const center3035 = view.getCenter();
    if (!center3035) return null;
    const [lng, lat] = ol.proj.transform(center3035, 'EPSG:3035', 'EPSG:4326');
    return { lat, lng, zoom: view.getZoom() };
}

export function invalidateSize() {
    if (map) map.updateSize();
}

export function scrollElementToBottom(selector) {
    if (!selector) return;
    const el = document.querySelector(selector);
    if (!el) return;
    el.scrollTop = el.scrollHeight;
}

let _clickHandler = null;
let _dotNetRef = null;

/**
 * Register a .NET callback invoked with click info from the topmost visible layer.
 * @param {object} dotNetRef - DotNetObjectReference with an OnMapClick(string) method
 */
export function registerClickHandler(dotNetRef) {
    if (!map) return;
    _dotNetRef = dotNetRef;
    if (_clickHandler) map.un('singleclick', _clickHandler);

    _clickHandler = (evt) => {
        // While the geometry tool is open, map clicks belong to selecting and drawing.
        if (_drawTargetLayerId !== null) return;

        let topLayerId = null;
        let topProps   = null;
        let topZIndex  = -Infinity;

        // Iterate all vector features at this pixel; track the one on the topmost layer
        map.forEachFeatureAtPixel(evt.pixel, (feature, layer) => {
            if (!layer || layer === _zoneLayer) return; // OpenLayers' own overlays have no layer
            if (feature.get('_isBadge') && !feature.get('_isRestrictionBadge')) return; // decorative icons — not clickable
            const z = layer.getZIndex() ?? 0;
            if (z > topZIndex) {
                topZIndex = z;
                // Merge mspData with internal _msp* fields so C# can access type/layer info
                const data = Object.assign({}, feature.get('mspData') ?? {});
                const mspType = feature.get('mspType');
                if (mspType !== undefined && mspType !== null) data._mspType = mspType;
                const origLayerId = feature.get('mspOriginalLayerId');
                if (origLayerId) data._mspOriginalLayerId = origLayerId;
                topProps = data;
                for (const [id, l] of Object.entries(vectorLayers)) {
                    if (l === layer) { topLayerId = id; break; }
                }
            }
        }, { hitTolerance: 4 });

        // Check raster layers — wins only if its z-index is higher than any vector hit
        const coord = evt.coordinate;
        for (const [id, layer] of Object.entries(rasterLayers)) {
            if (!layer.getVisible()) continue;
            const extent = layer.getSource().getImageExtent();
            if (ol.extent.containsCoordinate(extent, coord)) {
                const z = layer.getZIndex() ?? 0;
                if (z > topZIndex) {
                    topZIndex  = z;
                    topLayerId = id;

                    // Sample the raw grey value from the original (pre-colormap) offscreen canvas
                    // using coordinate → fractional pixel math. This avoids reading the
                    // colourised composite canvas, which would give the wrong value.
                    let greyValue = null;
                    const rawData = rasterRawCanvases[id];
                    if (rawData) {
                        const { canvas: rc, extent: re } = rawData;
                        const [minX, minY, maxX, maxY] = re;
                        const fracX = (coord[0] - minX) / (maxX - minX);
                        const fracY = (coord[1] - minY) / (maxY - minY);
                        if (fracX >= 0 && fracX <= 1 && fracY >= 0 && fracY <= 1) {
                            // Image Y is flipped relative to map Y (image origin = top-left).
                            const px = Math.min(Math.floor(fracX * rc.width),  rc.width  - 1);
                            const py = Math.min(Math.floor((1 - fracY) * rc.height), rc.height - 1);
                            const imgd = rc.getContext('2d').getImageData(px, py, 1, 1).data;
                            if (imgd[3] > 0) greyValue = imgd[0]; // R == grey in greyscale PNG
                        }
                    }

                    topProps = greyValue !== null ? { _rasterGrey: greyValue } : {};
                }
            }
        }

        if (topLayerId !== null) {
            _dotNetRef.invokeMethodAsync('OnMapClick', JSON.stringify({
                layerId: topLayerId,
                props:   topProps,
                clientX: evt.originalEvent.clientX,
                clientY: evt.originalEvent.clientY
            }));
        }
    };

    map.on('singleclick', _clickHandler);
}

export function focusOnCoordinate(x, y) {
    if (!map) return;
    const view = map.getView();
    const currentZoom = view.getZoom() ?? 6;
    const targetZoom = Math.max(currentZoom, 9);
    view.animate({ center: [x, y], zoom: targetZoom, duration: 350 });
}

// ── Issue markers ─────────────────────────────────────────────────────────────

let _issueMarkersLayer = null;

/**
 * Renders colour-coded circle markers on the map at each restriction-issue location.
 * @param {string} markersJson  JSON array of { x, y, severity } objects (EPSG:3035 coords).
 */
export function showIssueMarkers(markersJson) {
    if (!map) return;
    clearIssueMarkers();

    const markers = JSON.parse(markersJson);
    const features = markers.map(m => {
        const feature = new ol.Feature({
            geometry: new ol.geom.Point([m.x, m.y])
        });
        const isError = (m.severity || '').toUpperCase() === 'ERROR';
        feature.setStyle(new ol.style.Style({
            image: new ol.style.Circle({
                radius: 8,
                fill: new ol.style.Fill({ color: isError ? '#e74c3c' : '#f39c12' }),
                stroke: new ol.style.Stroke({ color: '#ffffff', width: 2.5 })
            })
        }));
        return feature;
    });

    const source = new ol.source.Vector({ features });
    _issueMarkersLayer = new ol.layer.Vector({ source, zIndex: 9999 });
    map.addLayer(_issueMarkersLayer);
}

/**
 * Removes all restriction-issue markers added by showIssueMarkers().
 */
export function clearIssueMarkers() {
    if (_issueMarkersLayer && map) {
        map.removeLayer(_issueMarkersLayer);
        _issueMarkersLayer = null;
    }
}

export function unregisterClickHandler() {
    if (map && _clickHandler) {
        map.un('singleclick', _clickHandler);
        _clickHandler = null;
    }
    _dotNetRef = null;
}

// ── Legend drag-to-reorder ───────────────────────────────────────────────────
// All drag logic runs client-side; only the final from→to indices are sent
// to Blazor via invokeMethodAsync, avoiding SignalR flooding from dragover.

let _legendDotNetRef = null;
let _legendDragFromIdx = null;
let _legendListenersAttached = false;

export function initLegendDrag(dotNetRef) {
    _legendDotNetRef = dotNetRef; // always update — stale ref after hot reload would silently fail
    if (_legendListenersAttached) return;
    _legendListenersAttached = true;

    document.addEventListener('dragstart', e => {
        const row = e.target.closest('.legend-layer[data-legend-idx]');
        if (!row) return;
        _legendDragFromIdx = parseInt(row.dataset.legendIdx, 10);
        // Firefox requires setData to be called or drag won't fire drop
        e.dataTransfer.setData('text/plain', String(_legendDragFromIdx));
        e.dataTransfer.effectAllowed = 'move';
    });

    document.addEventListener('dragover', e => {
        const row = e.target.closest('.legend-layer[data-legend-idx]');
        if (row) {
            e.preventDefault();
            e.dataTransfer.dropEffect = 'move';
        }
    });

    document.addEventListener('drop', e => {
        const row = e.target.closest('.legend-layer[data-legend-idx]');
        if (!row || _legendDragFromIdx === null) { _legendDragFromIdx = null; return; }
        e.preventDefault();
        const toIdx = parseInt(row.dataset.legendIdx, 10);
        const fromIdx = _legendDragFromIdx;
        _legendDragFromIdx = null;
        if (fromIdx === toIdx) return;
        _legendDotNetRef.invokeMethodAsync('ReorderLegend', fromIdx, toIdx);
    });

    document.addEventListener('dragend', () => { _legendDragFromIdx = null; });
}

// ── Helpers ──────────────────────────────────────────────────────────────────

// Canvas text can't use CSS variables, so resolve a font-size design token (see tokens.css) to pixels.
function fontSizePx(cssVar) {
    const probe = document.createElement('span');
    probe.style.cssText = `position:absolute;visibility:hidden;font-size:var(${cssVar})`;
    document.body.appendChild(probe);
    const px = parseFloat(getComputedStyle(probe).fontSize);
    probe.remove();
    return px;
}

function hexToRgba(hex, alpha) {
    if (!hex || !hex.startsWith('#')) return `rgba(51,136,255,${alpha ?? 1})`;
    // Normalise short form #RGB → #RRGGBB
    const h = hex.length === 4
        ? '#' + hex[1] + hex[1] + hex[2] + hex[2] + hex[3] + hex[3]
        : hex;
    const r = parseInt(h.slice(1, 3), 16);
    const g = parseInt(h.slice(3, 5), 16);
    const b = parseInt(h.slice(5, 7), 16);
    // 8-char #RRGGBBAA: use embedded alpha unless caller overrides
    const a = alpha ?? (h.length === 9 ? parseInt(h.slice(7, 9), 16) / 255 : 1);
    return `rgba(${r},${g},${b},${a})`;
}

// ── Plan geometry overlay ─────────────────────────────────────────────────────

const PLAN_OVERLAY_ID = '__plan_overlay__';

const planOverlayStyle = new ol.style.Style({
    fill:   new ol.style.Fill({ color: 'rgba(255, 215, 0, 0.20)' }),
    stroke: new ol.style.Stroke({ color: '#FFD700', width: 2.5 }),
    image:  new ol.style.Circle({
        radius: 7,
        fill:   new ol.style.Fill({ color: 'rgba(255, 215, 0, 0.50)' }),
        stroke: new ol.style.Stroke({ color: '#FFD700', width: 2 })
    })
});

const hiddenStyle = new ol.style.Style({
    fill:   new ol.style.Fill({ color: 'rgba(0, 0, 0, 0)' }),
    stroke: new ol.style.Stroke({ color: 'rgba(0, 0, 0, 0)', width: 0 }),
    image:  new ol.style.Circle({
        radius: 0,
        fill:   new ol.style.Fill({ color: 'rgba(0, 0, 0, 0)' }),
        stroke: new ol.style.Stroke({ color: 'rgba(0, 0, 0, 0)', width: 0 })
    })
});

// Existing geometry of the layer being edited: an outline that leaves the base layer's type colour visible.
const editableExistingStyle = new ol.style.Style({
    fill:   new ol.style.Fill({ color: 'rgba(255, 215, 0, 0.05)' }),
    stroke: new ol.style.Stroke({ color: 'rgba(255, 215, 0, 0.55)', width: 5 }),
    image:  new ol.style.Circle({
        radius: 9,
        fill:   new ol.style.Fill({ color: 'rgba(255, 215, 0, 0.05)' }),
        stroke: new ol.style.Stroke({ color: '#FFD700', width: 2 })
    })
});

// Existing geometry of the plan's other layers while a layer is being edited (used by their base layers).
const otherLayerBaseStyle = new ol.style.Style({
    fill:   new ol.style.Fill({ color: 'rgba(108, 117, 125, 0.25)' }),
    stroke: new ol.style.Stroke({ color: '#6c757d', width: 1.5 }),
    image:  new ol.style.Circle({
        radius: 5,
        fill:   new ol.style.Fill({ color: 'rgba(173, 181, 189, 0.85)' }),
        stroke: new ol.style.Stroke({ color: '#495057', width: 1 })
    })
});

// The plan's changes to layers other than the one being edited.
const otherLayerStyle = new ol.style.Style({
    fill:   new ol.style.Fill({ color: 'rgba(108, 117, 125, 0.25)' }),
    stroke: new ol.style.Stroke({ color: '#6c757d', width: 2.5 }),
    image:  new ol.style.Circle({
        radius: 7,
        fill:   new ol.style.Fill({ color: 'rgba(173, 181, 189, 0.85)' }),
        stroke: new ol.style.Stroke({ color: '#495057', width: 2 })
    })
});

const deletionHighlightStyle = new ol.style.Style({
    fill:   new ol.style.Fill({ color: 'rgba(220, 53, 69, 0.25)' }),
    stroke: new ol.style.Stroke({ color: '#dc3545', width: 2.5, lineDash: [6, 4] }),
    image:  new ol.style.Circle({
        radius: 7,
        fill:   new ol.style.Fill({ color: 'rgba(220, 53, 69, 0.50)' }),
        stroke: new ol.style.Stroke({ color: '#dc3545', width: 2, lineDash: [4, 3] })
    })
});

/** Style of every overlay feature without a style of its own (badges have one). */
function planFeatureStyle(feature) {
    const otherLayer = _drawTargetLayerId !== null && feature.get('mspOriginalLayerId') !== _drawTargetLayerId;
    const deleted = feature.get('_isMarkedForDeletion');

    // Unchanged existing geometry is drawn by its base layer.
    if (feature.get('_worldStateId') && !feature.get('_worldStateModified') && !deleted) {
        return _drawTargetLayerId !== null && !otherLayer ? editableExistingStyle : hiddenStyle;
    }
    if (otherLayer) return otherLayerStyle;
    return deleted ? deletionHighlightStyle : planOverlayStyle;
}

/** Creates an ol.style.Icon of a green circle with a white plus sign. */
function createPlusBadgeIcon() {
    const size = 14;
    const canvas = document.createElement('canvas');
    canvas.width = size; canvas.height = size;
    const ctx = canvas.getContext('2d');
    ctx.fillStyle = '#28a745';
    ctx.beginPath();
    ctx.arc(size / 2, size / 2, size / 2, 0, 2 * Math.PI);
    ctx.fill();
    ctx.fillStyle = '#ffffff';
    ctx.fillRect(3, size / 2 - 1.5, size - 6, 3);   // horizontal bar
    ctx.fillRect(size / 2 - 1.5, 3, 3, size - 6);   // vertical bar
    return new ol.style.Icon({
        img:          canvas,
        size:         [size, size],
        anchor:       [0, 1],
        anchorXUnits: 'fraction',
        anchorYUnits: 'fraction'
    });
}

/** Creates an ol.style.Icon of an orange circle with a white pencil. */
function createEditBadgeIcon() {
    const size = 14;
    const canvas = document.createElement('canvas');
    canvas.width = size; canvas.height = size;
    const ctx = canvas.getContext('2d');
    ctx.fillStyle = '#fd7e14';
    ctx.beginPath();
    ctx.arc(size / 2, size / 2, size / 2, 0, 2 * Math.PI);
    ctx.fill();
    ctx.strokeStyle = '#ffffff';
    ctx.lineWidth   = 1.5;
    ctx.lineCap     = 'round';
    ctx.lineJoin    = 'round';
    // Pencil shaft
    ctx.beginPath();
    ctx.moveTo(10, 3.5);
    ctx.lineTo(4.5, 9);
    ctx.stroke();
    // Pencil tip (small triangle)
    ctx.beginPath();
    ctx.moveTo(4.5, 9);
    ctx.lineTo(3.5, 11);
    ctx.lineTo(5.5, 10.5);
    ctx.closePath();
    ctx.stroke();
    return new ol.style.Icon({
        img:          canvas,
        size:         [size, size],
        anchor:       [0, 1],
        anchorXUnits: 'fraction',
        anchorYUnits: 'fraction'
    });
}

/** Creates an ol.style.Icon of a red circle with a white minus bar. */
function createMinusBadgeIcon() {
    const size = 14;
    const canvas = document.createElement('canvas');
    canvas.width = size; canvas.height = size;
    const ctx = canvas.getContext('2d');
    ctx.fillStyle = '#dc3545';
    ctx.beginPath();
    ctx.arc(size / 2, size / 2, size / 2, 0, 2 * Math.PI);
    ctx.fill();
    ctx.fillStyle = '#ffffff';
    ctx.fillRect(3, size / 2 - 1.5, size - 6, 3);
    return new ol.style.Icon({
        img:            canvas,
        size:           [size, size],
        anchor:         [0, 1],        // bottom-left of icon at the point → icon appears above-right
        anchorXUnits:   'fraction',
        anchorYUnits:   'fraction'
    });
}

function restrictionRank(severity) {
    switch ((severity || '').toUpperCase()) {
        case 'ERROR': return 3;
        case 'WARNING': return 2;
        case 'INFO': return 1;
        default: return 0;
    }
}

function mostSevereRestriction(restrictions) {
    if (!Array.isArray(restrictions) || restrictions.length === 0) return null;
    let best = null;
    let bestRank = 0;
    for (const restriction of restrictions) {
        const rank = restrictionRank(restriction);
        if (rank > bestRank) {
            bestRank = rank;
            best = restriction;
        }
    }
    return best;
}

function createRestrictionBadgeIcon(severity) {
    const key = (severity || '').toUpperCase();
    const size = 14;
    const canvas = document.createElement('canvas');
    canvas.width = size;
    canvas.height = size;
    const ctx = canvas.getContext('2d');

    let fill = '#0d6efd';
    let glyph = 'i';
    if (key === 'WARNING') {
        fill = '#ffc107';
        glyph = '!';
    } else if (key === 'ERROR') {
        fill = '#dc3545';
        glyph = 'x';
    }

    ctx.fillStyle = fill;
    ctx.beginPath();
    ctx.arc(size / 2, size / 2, size / 2, 0, 2 * Math.PI);
    ctx.fill();

    ctx.fillStyle = '#ffffff';
    ctx.font = 'bold 10px sans-serif';
    ctx.textAlign = 'center';
    ctx.textBaseline = 'middle';
    ctx.fillText(glyph, size / 2, size / 2 + 0.5);

    return new ol.style.Icon({
        img: canvas,
        size: [size, size],
        anchor: [0, 1],
        anchorXUnits: 'fraction',
        anchorYUnits: 'fraction',
        displacement: [11, -9]
    });
}

export function showPlanGeometry(layersJson) {
    // Remove any existing plan overlay first
    removeLayer(PLAN_OVERLAY_ID);

    const layers = JSON.parse(layersJson);
    const features = [];
    const minusBadge = createMinusBadgeIcon();
    const plusBadge  = createPlusBadgeIcon();
    const editBadge  = createEditBadgeIcon();

    for (const layer of layers) {
        const gt = (layer.geoType || 'point').toLowerCase();

        // New/altered plan geometry — gold style, with plus or edit badge
        for (const geo of (layer.geometries ?? [])) {
            const coordSet = geo.coords;
            if (!coordSet || coordSet.length === 0) continue;
            let olGeom;
            if (gt === 'polygon' || gt === 'polygons') {
                olGeom = new ol.geom.Polygon([coordSet]);
            } else if (gt === 'line' || gt === 'lines') {
                olGeom = new ol.geom.LineString(coordSet);
            } else {
                olGeom = new ol.geom.Point(coordSet[0]);
            }
            const planFeatId = geo.id || ('plan_' + features.length + '_' + Math.random().toString(36).slice(2));
            const planFeat = new ol.Feature({ geometry: olGeom, mspOriginalLayerId: layer.originalLayerId, mspType: (geo.mspType ?? 0), mspTypes: geo.types ?? String(geo.mspType ?? 0), mspCountry: (geo.country ?? 0), mspId: planFeatId });
            planFeat.setId(planFeatId);
            features.push(planFeat);

            // Badge placed at the bounding-box centre of the geometry
            const badge  = geo.isNew ? plusBadge : editBadge;
            const center = ol.extent.getCenter(olGeom.getExtent());
            const badgeFeature = new ol.Feature({ geometry: new ol.geom.Point(center), _isBadge: true, _badgeForFeature: String(planFeatId) });
            badgeFeature.setStyle(new ol.style.Style({ image: badge }));
            features.push(badgeFeature);

            const restrictionSeverity = mostSevereRestriction(geo.restrictions);
            const restrictionMarkers = Array.isArray(geo.restrictionMarkers) ? geo.restrictionMarkers : [];
            if (restrictionMarkers.length > 0) {
                for (const marker of restrictionMarkers) {
                    const markerCoord = Array.isArray(marker.coord) && marker.coord.length >= 2
                        ? marker.coord
                        : center;
                    const restrictionBadgeFeature = new ol.Feature({
                        geometry: new ol.geom.Point(markerCoord),
                        _isBadge: true,
                        _isRestrictionBadge: true,
                        mspData: {
                            _restrictionSeverity: marker.severity ?? '',
                            _restrictionMessage: marker.message ?? '',
                            _restrictionSourceLayer: marker.sourceLayer ?? '',
                            _restrictionTargetLayer: marker.targetLayer ?? '',
                            _restrictionChangeKind: marker.changeKind ?? ''
                        }
                    });
                    restrictionBadgeFeature.setStyle(new ol.style.Style({ image: createRestrictionBadgeIcon(marker.severity) }));
                    features.push(restrictionBadgeFeature);
                }
            } else if (restrictionSeverity) {
                const restrictionBadgeFeature = new ol.Feature({
                    geometry: new ol.geom.Point(center),
                    _isBadge: true,
                    _isRestrictionBadge: true,
                    mspData: {
                        _restrictionSeverity: restrictionSeverity,
                        _restrictionMessage: 'Restriction overlap detected'
                    }
                });
                restrictionBadgeFeature.setStyle(new ol.style.Style({ image: createRestrictionBadgeIcon(restrictionSeverity) }));
                features.push(restrictionBadgeFeature);
            }
        }

        // Deleted geometry — look up in the base layer, highlight red + minus badge
        if (Array.isArray(layer.deletedIds) && layer.deletedIds.length > 0) {
            const baseLayer = vectorLayers[layer.originalLayerId];
            if (baseLayer) {
                const source = baseLayer.getSource();
                for (const persistentId of layer.deletedIds) {
                    const baseFeature = source.getFeatures()
                        .find(f => String(f.get('mspId')) === String(persistentId));
                    if (!baseFeature) continue;

                    const geom = baseFeature.getGeometry();
                    if (!geom) continue;

                    // Red dashed highlight over the geometry
                    const deletedGeomFeature = new ol.Feature({ geometry: geom.clone() });
                    deletedGeomFeature.setId(persistentId);
                    deletedGeomFeature.set('mspId', persistentId);
                    deletedGeomFeature.set('mspOriginalLayerId', layer.originalLayerId);
                    const baseType = baseFeature.get('mspType') ?? 0;
                    const baseTypes = baseFeature.get('mspTypes') ?? String(baseType);
                    setFeatureTypes(deletedGeomFeature, baseTypes);
                    deletedGeomFeature.set('_worldStateId', String(persistentId));
                    deletedGeomFeature.set('_isMarkedForDeletion', true);
                    // Set original state fields so downstream logic recognizes this as an unmodified world-state feature
                    const origCoords = geometryToCoords(geom).map(c => [...c]);
                    deletedGeomFeature.set('_worldStateOrigCoords', origCoords);
                    deletedGeomFeature.set('_worldStateOrigTypes', baseTypes);
                    features.push(deletedGeomFeature);

                    // Minus badge placed at the geometry's bounding-box centre
                    const center = ol.extent.getCenter(geom.getExtent());
                    const badgeFeature = new ol.Feature({ geometry: new ol.geom.Point(center), _isBadge: true, _badgeForFeature: String(persistentId) });
                    badgeFeature.setStyle(new ol.style.Style({ image: minusBadge }));
                    features.push(badgeFeature);
                }
            }
        }
    }

    createPlanOverlay(features);
}

/** Badges are separate features, so they're moved along whenever their feature's geometry changes. */
function createPlanOverlay(features) {
    const source = new ol.source.Vector({ features });
    source.on('changefeature', ({ feature }) => {
        if (feature.get('_isBadge')) return;
        const id = String(feature.getId() ?? feature.get('mspId'));
        const center = ol.extent.getCenter(feature.getGeometry().getExtent());
        for (const badge of source.getFeatures()) {
            // Restriction badges mark the place of an overlap, not the feature.
            if (String(badge.get('_badgeForFeature')) !== id || badge.get('_isRestrictionBadge')) continue;
            const [x, y] = badge.getGeometry().getCoordinates();
            if (x !== center[0] || y !== center[1]) badge.getGeometry().setCoordinates(center);
        }
    });

    const overlayLayer = new ol.layer.Vector({
        source,
        style:  planFeatureStyle,
        zIndex: 99999
    });

    map.addLayer(overlayLayer);
    vectorLayers[PLAN_OVERLAY_ID] = overlayLayer;
    source.on('change', scheduleShippingZones);
    scheduleShippingZones();
}

// ── Shipping safety zones ─────────────────────────────────────────────────────

// Radius in metres per layer and "countryId:type"; owners covers geometry without a country of its own.
let _zoneSettings = { layers: {}, owners: {} };
let _zoneLayer = null;
let _zoneRedrawPending = false;

const zoneFill = new ol.style.Fill({ color: '#ffffff' });

export function setShippingZones(settingsJson) {
    _zoneSettings = JSON.parse(settingsJson);
    scheduleShippingZones();
}

/** Zones follow the shapes on the map, so they're rebuilt (at most once per frame) when those change. */
function scheduleShippingZones() {
    if (_zoneRedrawPending) return;
    _zoneRedrawPending = true;
    requestAnimationFrame(() => {
        _zoneRedrawPending = false;
        drawShippingZones();
    });
}

function zoneStyle(feature, resolution) {
    const width = 2 * (feature.get('zoneRadius') ?? 0) / resolution;
    return new ol.style.Style({
        fill:   zoneFill,
        stroke: width > 0 ? new ol.style.Stroke({ color: '#ffffff', width }) : undefined,
    });
}

/**
 * Draws the zones opaque white on one half-transparent layer, so that overlapping zones merge. Lines and
 * polygons are widened with a stroke of the zone's size; points become circles.
 */
function drawShippingZones() {
    if (!map) return;
    const onMap = map.getLayers().getArray();
    if (!_zoneLayer || !onMap.includes(_zoneLayer)) {
        _zoneLayer = new ol.layer.Vector({
            source: new ol.source.Vector(),
            style: zoneStyle,
            className: 'msp-shipping-zones', // its own canvas, so the opacity applies to the merged shape
            opacity: 0.4,
            renderBuffer: 2000,
            updateWhileAnimating: true,
            updateWhileInteracting: true,
        });
        map.addLayer(_zoneLayer);
    }

    const overlay = vectorLayers[PLAN_OVERLAY_ID];
    const overlayFeatures = overlay && onMap.includes(overlay) && overlay.getVisible()
        ? overlay.getSource().getFeatures().filter(f => !f.get('_isBadge'))
        : [];
    const deleted = new Set(overlayFeatures.filter(f => f.get('_isMarkedForDeletion')).map(f => String(f.get('_worldStateId'))));

    const zones = [];
    let lowestZIndex = Infinity;
    for (const [layerId, radii] of Object.entries(_zoneSettings.layers)) {
        const addZone = feature => {
            const country = feature.get('mspCountry') > 0
                ? feature.get('mspCountry')
                : _zoneSettings.owners[String(feature.get('_worldStateId') ?? feature.get('mspId'))];
            const radius = radii[`${country}:${feature.get('mspType') ?? 0}`];
            if (!radius) return;
            const geometry = feature.getGeometry();
            zones.push(geometry.getType() === 'Point'
                ? new ol.Feature({ geometry: new ol.geom.Circle(geometry.getCoordinates(), radius) })
                : new ol.Feature({ geometry, zoneRadius: radius }));
        };

        const layer = vectorLayers[layerId];
        if (layer && onMap.includes(layer)) {
            lowestZIndex = Math.min(lowestZIndex, layer.getZIndex() ?? 0);
            if (layer.getVisible()) {
                layer.getSource().getFeatures()
                    .filter(f => !f.get('_projHidden') && !deleted.has(String(f.get('mspId'))))
                    .forEach(addZone);
            }
        }
        // Unchanged existing geometry is only drawn by its base layer.
        overlayFeatures
            .filter(f => f.get('mspOriginalLayerId') === layerId && !f.get('_isMarkedForDeletion')
                && !(f.get('_worldStateId') && !f.get('_worldStateModified')))
            .forEach(addZone);
    }

    // Just beneath the geometry the zones belong to.
    if (lowestZIndex !== Infinity) _zoneLayer.setZIndex(lowestZIndex - 0.5);
    const source = _zoneLayer.getSource();
    source.clear(true);
    source.addFeatures(zones);
}

export function clearPlanOverlay() {
    removeLayer(PLAN_OVERLAY_ID);
}

// ── Geometry Drawing Tool ─────────────────────────────────────────────────────

let _drawDotNetRef    = null;
let _drawTargetLayerId = null;
let _planLayerIds     = [];
let _drawModify       = null;
let _drawDraw         = null;
let _drawSelect       = null;
let _editableListeners = [];
let _modifyStartCoords = {};
let _selectionDrag    = null;
let _pausedDragZooms  = [];

const SELECT_REACH_PX = 10; // Modify's default reach
const HOLD_TO_BOX_MS  = 300;

function getPlanOverlaySource() {
    const layer = vectorLayers[PLAN_OVERLAY_ID];
    return layer ? layer.getSource() : null;
}

// Ensures the plan overlay layer exists (creates an empty one if needed).
// Call this before any geometry drawing/editing operation.
function ensurePlanOverlay() {
    if (!vectorLayers[PLAN_OVERLAY_ID]) createPlanOverlay([]);
    return vectorLayers[PLAN_OVERLAY_ID].getSource();
}

function getPlanOverlayFeatureById(featureId) {
    const source = getPlanOverlaySource();
    if (!source) return null;
    const byId = source.getFeatureById(featureId);
    if (byId) return byId;
    return source.getFeatures().find(f => f.get('mspId') === featureId) ?? null;
}

/** Types are a comma-separated list as the server writes them; `mspType` keeps the first for display. */
function setFeatureTypes(feature, types) {
    feature.set('mspType', parseInt(types, 10) || 0);
    feature.set('mspTypes', String(types));
}

function geometryToCoords(geom) {
    if (geom instanceof ol.geom.Polygon)    return geom.getCoordinates()[0];
    if (geom instanceof ol.geom.LineString) return geom.getCoordinates();
    if (geom instanceof ol.geom.Point)      return [geom.getCoordinates()];
    return [];
}

function setGeometryFromCoords(geom, coords) {
    if      (geom instanceof ol.geom.Polygon)    geom.setCoordinates([coords]);
    else if (geom instanceof ol.geom.LineString) geom.setCoordinates(coords);
    else if (geom instanceof ol.geom.Point)      geom.setCoordinates(coords[0] ?? [0, 0]);
}

function olDrawType(geoType) {
    const gt = (geoType || '').toLowerCase();
    if (gt === 'polygon' || gt === 'polygons') return 'Polygon';
    if (gt === 'line'    || gt === 'lines')    return 'LineString';
    return 'Point';
}

function describeSelection() {
    const source = getPlanOverlaySource();
    if (!_drawSelect || !source) return [];
    return _drawSelect.getFeatures().getArray()
        .filter(f => source.hasFeature(f))
        .map(f => ({
            featureId:    String(f.get('mspId')),
            types:        f.get('mspTypes') ?? '0',
            country:      f.get('mspCountry') ?? 0,
            coords:       geometryToCoords(f.getGeometry()).map(c => [...c]),
            worldStateId: f.get('_worldStateId') ?? null,
        }));
}

function reportSelection() {
    _drawDotNetRef?.invokeMethodAsync('OnGeometrySelected', JSON.stringify(describeSelection()));
}

export function getGeometrySelection() {
    return describeSelection();
}

export function clearGeometrySelection() {
    _drawSelect?.getFeatures().clear();
}

/** Reports the features among these that actually moved, as one change. */
function reportMoves(features) {
    const moves = [];
    for (const f of features) {
        const id = f.get('mspId');
        const oldCoords = _modifyStartCoords[id];
        if (!id || !oldCoords) continue;
        const newCoords = geometryToCoords(f.getGeometry()).map(c => [...c]);
        if (_coordsEqual(oldCoords, newCoords)) continue;

        const worldStateId = f.get('_worldStateId');
        if (worldStateId) _refreshWorldStateModified(f);
        moves.push({ featureId: id, worldStateId: worldStateId ?? null, oldCoords, newCoords });
    }
    _modifyStartCoords = {};
    if (moves.length > 0) _drawDotNetRef?.invokeMethodAsync('OnGeometriesModified', JSON.stringify(moves));
}

/**
 * Press and hold on empty map, then drag, to box-select; an immediate drag still pans.
 * With several features selected, dragging one of them moves them all.
 */
function createSelectionDrag(source, layerId) {
    let holdTimer = null;
    let box = null;
    let group = null;
    let start = null;

    const selected = () => _drawSelect.getFeatures();
    const candidates = () => source.getFeatures()
        .filter(f => !f.get('_isBadge') && f.get('mspOriginalLayerId') === layerId);
    const isNear = (f, pixel) => {
        const closest = map.getPixelFromCoordinate(f.getGeometry().getClosestPoint(map.getCoordinateFromPixel(pixel)));
        return Math.hypot(closest[0] - pixel[0], closest[1] - pixel[1]) <= SELECT_REACH_PX;
    };

    const cancel = () => {
        clearTimeout(holdTimer);
        holdTimer = null;
        box?.remove();
        box = null;
        group = null;
    };

    const armBox = () => {
        holdTimer = null;
        box = document.createElement('div');
        box.style.cssText = 'position:absolute;box-sizing:border-box;pointer-events:none;'
            + 'border:1.5px dashed #ff6b00;background:rgba(255,165,0,0.12)';
        drawBox(start.pixel);
        map.getViewport().appendChild(box);
    };

    const drawBox = pixel => {
        box.style.left   = `${Math.min(start.pixel[0], pixel[0])}px`;
        box.style.top    = `${Math.min(start.pixel[1], pixel[1])}px`;
        // Never smaller than a dot, so it shows as soon as the hold registers.
        box.style.width  = `${Math.max(8, Math.abs(pixel[0] - start.pixel[0]))}px`;
        box.style.height = `${Math.max(8, Math.abs(pixel[1] - start.pixel[1]))}px`;
    };

    const selectInBox = coordinate => {
        const extent = ol.extent.boundingExtent([start.coordinate, coordinate]);
        const wanted = new Set(start.kept);
        for (const f of candidates()) {
            if (geometryToCoords(f.getGeometry()).some(c => ol.extent.containsCoordinate(extent, c))) wanted.add(f);
        }
        for (const f of [...selected().getArray()]) if (!wanted.has(f)) selected().remove(f);
        for (const f of wanted) if (!selected().getArray().includes(f)) selected().push(f);
    };

    const onDown = evt => {
        const { isPrimary, button, shiftKey } = evt.originalEvent;
        cancel();
        if (!isPrimary || button !== 0) return true;

        const near = candidates().filter(f => isNear(f, evt.pixel));
        const current = selected().getArray();
        if (near.length === 0) {
            start = { pixel: evt.pixel, coordinate: evt.coordinate, kept: shiftKey ? [...current] : [] };
            holdTimer = setTimeout(armBox, HOLD_TO_BOX_MS);
            return true;
        }
        if (shiftKey || current.length < 2 || !near.some(f => current.includes(f))) return true;

        group = {
            from: evt.coordinate,
            items: current.filter(f => !f.get('_isMarkedForDeletion'))
                .map(feature => ({ feature, coords: geometryToCoords(feature.getGeometry()).map(c => [...c]) })),
        };
        return false; // keeps the press from panning or reshaping
    };

    return new ol.interaction.Interaction({
        handleEvent: evt => {
            if (evt.type === 'pointerdown') return onDown(evt);

            if (evt.type === 'pointerdrag') {
                if (group) {
                    const dx = evt.coordinate[0] - group.from[0];
                    const dy = evt.coordinate[1] - group.from[1];
                    for (const { feature, coords } of group.items) {
                        _modifyStartCoords[feature.get('mspId')] = coords;
                        setGeometryFromCoords(feature.getGeometry(), coords.map(c => [c[0] + dx, c[1] + dy]));
                    }
                    return false;
                }
                if (box) {
                    drawBox(evt.pixel);
                    selectInBox(evt.coordinate);
                    return false;
                }
                cancel(); // moved before the hold registered: a normal pan
            } else if (evt.type === 'pointerup') {
                if (group) reportMoves(group.items.map(item => item.feature));
                if (box) reportSelection();
                cancel();
            }
            return true;
        },
    });
}

const preventContextMenu = evt => evt.preventDefault();

export function stopGeometryEditing() {
    if (_selectionDrag) {
        // Any pending hold or half-drawn box goes with it.
        _selectionDrag.handleEvent({ type: 'pointerup' });
        map.removeInteraction(_selectionDrag);
        map.getViewport().removeEventListener('contextmenu', preventContextMenu);
        map.getViewport().style.touchAction = '';
        _selectionDrag = null;
    }
    _pausedDragZooms.forEach(i => i.setActive(true));
    _pausedDragZooms = [];
    if (_drawModify) { map.removeInteraction(_drawModify); _drawModify = null; }
    if (_drawDraw)   { map.removeInteraction(_drawDraw);   _drawDraw   = null; }
    if (_drawSelect) { map.removeInteraction(_drawSelect); _drawSelect = null; }
    _editableListeners.forEach(key => ol.Observable.unByKey(key));
    _editableListeners = [];
    _modifyStartCoords = {};
    _drawDotNetRef     = null;
    _drawTargetLayerId = null;
    redrawPlanGeometry();
}

/** Restyles everything whose look depends on which layer is being edited. */
function redrawPlanGeometry() {
    for (const layerId of [..._planLayerIds, PLAN_OVERLAY_ID]) vectorLayers[layerId]?.changed();
}

/**
 * The overlay features of one layer, kept up to date. Modify has no filter option (it silently ignores
 * one), so this is what stops other layers' geometry from being dragged.
 */
function editableFeatures(source, layerId) {
    const isEditable = f => !f.get('_isBadge') && f.get('mspOriginalLayerId') === layerId;
    const features = new ol.Collection(source.getFeatures().filter(isEditable));
    _editableListeners = [
        source.on('addfeature', evt => { if (isEditable(evt.feature)) features.push(evt.feature); }),
        source.on('removefeature', evt => { features.remove(evt.feature); }),
    ];
    return features;
}

export function startGeometryEdit(targetLayerId, dotNetRef, planLayerIds = []) {
    stopGeometryEditing();
    _drawDotNetRef     = dotNetRef;
    _drawTargetLayerId = targetLayerId;
    _planLayerIds      = planLayerIds;
    const source = ensurePlanOverlay();
    if (!map) return;
    redrawPlanGeometry();
    _dotNetRef?.invokeMethodAsync('ClosePopup');

    // Restrict editing to features belonging to this layer only.
    _drawModify = new ol.interaction.Modify({
        features:        editableFeatures(source, targetLayerId),
        deleteCondition: () => false,
    });

    _drawModify.on('modifystart', evt => {
        for (const f of evt.features.getArray()) {
            const id = f.get('mspId');
            if (id) _modifyStartCoords[id] = geometryToCoords(f.getGeometry()).map(c => [...c]);
        }
    });

    // The event carries every editable feature, not only the dragged one.
    _drawModify.on('modifyend', evt => reportMoves(evt.features.getArray()));

    map.addInteraction(_drawModify);

    const selectedStyle = new ol.style.Style({
        fill:   new ol.style.Fill({ color: 'rgba(255, 165, 0, 0.35)' }),
        stroke: new ol.style.Stroke({ color: '#ff6b00', width: 2.5, lineDash: [6, 3] }),
        image:  new ol.style.Circle({
            radius: 8,
            fill:   new ol.style.Fill({ color: 'rgba(255, 165, 0, 0.55)' }),
            stroke: new ol.style.Stroke({ color: '#ff6b00', width: 2 }),
        }),
    });

    _drawSelect = new ol.interaction.Select({
        filter:    f => !f.get('_isBadge') && f.get('mspOriginalLayerId') === targetLayerId,
        layers:    [vectorLayers[PLAN_OVERLAY_ID]],
        style:     selectedStyle,
        // Whatever shows a drag handle can also be selected. Shift-click adds or removes.
        hitTolerance: SELECT_REACH_PX,
    });

    _drawSelect.on('select', reportSelection);

    map.addInteraction(_drawSelect);

    // Added last, so it sees each press before panning and Modify do.
    _selectionDrag = createSelectionDrag(source, targetLayerId);
    map.addInteraction(_selectionDrag);
    map.getViewport().addEventListener('contextmenu', preventContextMenu); // long press on touch
    map.getViewport().style.touchAction = 'none'; // or the browser cancels a touch drag to scroll
    // Shift adds to the selection here, so it mustn't also zoom.
    _pausedDragZooms = map.getInteractions().getArray()
        .filter(i => i instanceof ol.interaction.DragZoom && i.getActive());
    _pausedDragZooms.forEach(i => i.setActive(false));
}

export function startGeometryCreate(targetLayerId, geoType, types, dotNetRef, country, planLayerIds = []) {
    stopGeometryEditing();
    _drawDotNetRef     = dotNetRef;
    _drawTargetLayerId = targetLayerId;
    _planLayerIds      = planLayerIds;
    const source = ensurePlanOverlay();
    if (!map) return;
    redrawPlanGeometry();
    _dotNetRef?.invokeMethodAsync('ClosePopup');

    _drawDraw = new ol.interaction.Draw({
        source, type: olDrawType(geoType),
    });

    _drawDraw.on('drawend', evt => {
        const f      = evt.feature;
        const tempId = 'new_' + Date.now() + '_' + Math.random().toString(36).slice(2);
        f.set('mspId', tempId);
        f.set('mspOriginalLayerId', targetLayerId);
        setFeatureTypes(f, types);
        f.set('mspCountry', country);
        f.setId(tempId);
        const coords = geometryToCoords(f.getGeometry()).map(c => [...c]);
        _drawDotNetRef?.invokeMethodAsync('OnGeometryCreated', JSON.stringify({
            tempId, originalLayerId: targetLayerId, types, geoType, coords, country,
        }));
    });

    map.addInteraction(_drawDraw);
}

export function setFeatureCoords(featureId, coords) {
    const f = getPlanOverlayFeatureById(featureId);
    if (!f) return;
    setGeometryFromCoords(f.getGeometry(), coords);
    _refreshWorldStateModified(f);
    getPlanOverlaySource()?.changed();
}

export function setFeatureType(featureId, types) {
    const f = getPlanOverlayFeatureById(featureId);
    if (!f) return;
    setFeatureTypes(f, types);
    _refreshWorldStateModified(f);
    getPlanOverlaySource()?.changed();
}

export function setFeatureCountry(featureId, country) {
    const f = getPlanOverlayFeatureById(featureId);
    if (!f) return;
    f.set('mspCountry', country);
    _refreshWorldStateModified(f);
    getPlanOverlaySource()?.changed();
}

function _isWorldStateModified(f) {
    const origCoords = f.get('_worldStateOrigCoords');
    const origTypes = f.get('_worldStateOrigTypes');
    const origCountry = f.get('_worldStateOrigCountry');
    return (origCoords && !_coordsEqual(origCoords, geometryToCoords(f.getGeometry())))
        || (origTypes !== undefined && f.get('mspTypes') !== origTypes)
        || (origCountry !== undefined && f.get('mspCountry') !== origCountry);
}

function _refreshWorldStateModified(f) {
    if (!f.get('_worldStateId') || f.get('_isMarkedForDeletion')) return;
    f.set('_worldStateModified', !!_isWorldStateModified(f));
}

export function removeFeatureFromOverlay(featureId) {
    const source = getPlanOverlaySource();
    if (!source) return;
    const f = getPlanOverlayFeatureById(featureId);
    if (!f) return;
    _drawSelect?.getFeatures().remove(f);
    source.removeFeature(f);
}

export function addFeatureToOverlay(featureJson) {
    const source = getPlanOverlaySource();
    if (!source) return;
    const data = JSON.parse(featureJson);
    const { featureId, originalLayerId, types, geoType, coords } = data;
    const gt = (geoType || '').toLowerCase();
    let olGeom;
    if      (gt === 'polygon' || gt === 'polygons') olGeom = new ol.geom.Polygon([coords]);
    else if (gt === 'line'    || gt === 'lines')    olGeom = new ol.geom.LineString(coords);
    else                                            olGeom = new ol.geom.Point(coords[0] ?? [0, 0]);
    const f = new ol.Feature({ geometry: olGeom });
    f.set('mspId', featureId);
    f.set('mspOriginalLayerId', originalLayerId);
    setFeatureTypes(f, types ?? '0');
    f.set('mspCountry', data.country ?? 0);
    if (data.worldStateId) {
        f.set('_worldStateId', data.worldStateId);
        f.set('_worldStateOrigCoords', coords.map(c => [...c]));
    }
    f.setId(featureId);
    source.addFeature(f);
}

/**
 * Add or update a badge for a specific feature in the overlay.
 * Removes any existing badge for this feature first.
 * @param {string} featureId The feature to badge
 * @param {string} badgeType 'plus', 'edit', 'minus', or 'none' to remove badge
 */
export function updateFeatureBadge(featureId, badgeType) {
    const source = getPlanOverlaySource();
    if (!source) return;
    
    const feature = getPlanOverlayFeatureById(featureId);
    if (!feature) return;
    
    // Normalize featureId for consistent comparison
    const normalizedId = String(featureId);
    
    // Remove existing badge for this feature
    const existingBadges = source.getFeatures().filter(f => 
        f.get('_isBadge') && 
        String(f.get('_badgeForFeature')) === normalizedId &&
        !f.get('_isRestrictionBadge')
    );
    existingBadges.forEach(b => source.removeFeature(b));
    
    if (badgeType === 'none') return;
    
    // Create new badge
    let badge;
    if (badgeType === 'plus') badge = createPlusBadgeIcon();
    else if (badgeType === 'edit') badge = createEditBadgeIcon();
    else if (badgeType === 'minus') badge = createMinusBadgeIcon();
    else return;
    
    const geom = feature.getGeometry();
    if (!geom) return;
    
    const center = ol.extent.getCenter(geom.getExtent());
    const badgeFeature = new ol.Feature({ 
        geometry: new ol.geom.Point(center), 
        _isBadge: true,
        _badgeForFeature: normalizedId
    });
    badgeFeature.setStyle(new ol.style.Style({ image: badge }));
    source.addFeature(badgeFeature);
}

/**
 * Check if a feature has been modified from its original world-state coordinates or type.
 * @param {string} featureId The feature ID to check
 * @returns {boolean} True if the feature has been modified (coords or type changed)
 */
export function getFeatureModifiedStatus(featureId) {
    const feature = getPlanOverlayFeatureById(featureId);
    if (!feature) return false;
    
    // Check if coordinates were modified
    if (feature.get('_worldStateModified') === true) return true;
    
    // Also check if type or owner was modified
    const origTypes = feature.get('_worldStateOrigTypes');
    if (origTypes !== undefined && feature.get('mspTypes') !== origTypes) return true;

    const origCountry = feature.get('_worldStateOrigCountry');
    if (origCountry !== undefined && feature.get('mspCountry') !== origCountry) return true;
    
    return false;
}

/**
 * Mark a world-state feature as deleted: apply red deletion styling and add minus badge.
 * Does NOT remove the feature from the overlay.
 * @param {string} featureId The feature to mark as deleted
 */
export function markFeatureAsDeleted(featureId) {
    const source = getPlanOverlaySource();
    if (!source) return;
    
    const feature = getPlanOverlayFeatureById(featureId);
    if (!feature) return;
    
    // Mark as deleted so it's filtered from save operations; this also styles it as deleted.
    feature.set('_isMarkedForDeletion', true);
    
    // Add minus badge
    updateFeatureBadge(featureId, 'minus');
}

/**
 * Unmark a world-state feature from deletion; its style follows from its properties again.
 * The badge should be updated separately via updateFeatureBadge.
 * @param {string} featureId The feature to unmark
 */
export function unmarkFeatureAsDeleted(featureId) {
    getPlanOverlayFeatureById(featureId)?.unset('_isMarkedForDeletion');
}

/**
 * Load world-state (projected) features for a layer into the plan overlay as editable items.
 * Skips features already present in the overlay (plan's own geometry).
 * Each feature gets _worldStateId and _worldStateOrigCoords for change-detection on save.
 * @param {string} featuresJson  JSON array of {id, layerId, geoType, types, coords, country}
 */
export function loadWorldStateFeatures(featuresJson) {
    const source = ensurePlanOverlay();
    const features = JSON.parse(featuresJson);
    for (const item of features) {
        if (source.getFeatureById(String(item.id))) continue; // already present
        const gt = (item.geoType || 'polygon').toLowerCase();
        const coords = item.coords;
        if (!coords || coords.length === 0) continue;
        let olGeom;
        if      (gt === 'polygon' || gt === 'polygons') olGeom = new ol.geom.Polygon([coords]);
        else if (gt === 'line'    || gt === 'lines')    olGeom = new ol.geom.LineString(coords);
        else                                            olGeom = new ol.geom.Point(coords[0] ?? [0, 0]);
        const f = new ol.Feature({ geometry: olGeom });
        f.set('mspId',                String(item.id));
        f.set('mspOriginalLayerId',   item.layerId);
        setFeatureTypes(f, item.types ?? '0');
        f.set('_worldStateId',        String(item.id));                    // id = worldStateId for base/prior features
        f.set('_worldStateOrigCoords', coords.map(c => [...c]));          // snapshot for change detection
        f.set('_worldStateOrigTypes', item.types ?? '0');                  // original types for change detection
        f.set('mspCountry',           item.country ?? 0);
        f.set('_worldStateOrigCountry', item.country ?? 0);
        f.set('_worldStateModified',  false);                              // not modified yet
        f.setId(String(item.id));
        source.addFeature(f);
    }
}

/**
 * When the geometry tool closes, remove world-state features whose coordinates and type are unchanged.
 * Modified world-state features are kept in the overlay so they can be saved on Accept.
 * @param {string} layerId
 */
export function removeUnchangedWorldStateFeatures(layerId) {
    const source = getPlanOverlaySource();
    if (!source) return;
    const toRemove = [];
    for (const f of source.getFeatures()) {
        if (f.get('mspOriginalLayerId') !== layerId) continue;
        if (!f.get('_worldStateId')) continue; // not a world-state feature
        const origCoords = f.get('_worldStateOrigCoords');
        if (!origCoords || !_isWorldStateModified(f)) toRemove.push(f); // unchanged
        else _refreshWorldStateModified(f); // modified — keep in overlay until Accept
    }
    for (const f of toRemove) source.removeFeature(f);
}

function _coordsEqual(a, b) {
    if (a.length !== b.length) return false;
    for (let i = 0; i < a.length; i++) {
        if (!a[i] || !b[i]) return false;
        if (Math.abs(a[i][0] - b[i][0]) > 0.01) return false;
        if (Math.abs(a[i][1] - b[i][1]) > 0.01) return false;
    }
    return true;
}

/**
 * Returns JSON array of all plan-overlay features for a layer.
 * Used by AcceptEditAsync to determine geometry changes to save.
 * Each entry: { featureId, types, worldStateId, originalCoords, coords, country, originalCountry }
 */
export function getOverlayFeaturesJson(layerId) {
    const source = getPlanOverlaySource();
    if (!source) return '[]';
    const result = [];
    for (const f of source.getFeatures()) {
        if (f.get('mspOriginalLayerId') !== layerId) continue;
        if (f.get('_isBadge')) continue;
        // Exclude features marked for deletion - they're handled separately via _deletedWorldStateIds
        if (f.get('_isMarkedForDeletion')) continue;
        const coords     = geometryToCoords(f.getGeometry()).map(c => [...c]);
        const origCoords = f.get('_worldStateOrigCoords');
        result.push({
            featureId:      String(f.getId() ?? f.get('mspId') ?? ''),
            types:          f.get('mspTypes') ?? '0',
            worldStateId:   f.get('_worldStateId') ?? null,
            originalCoords: origCoords ? origCoords.map(c => [...c]) : null,
            coords,
            country:        f.get('mspCountry') ?? 0,
            originalCountry: f.get('_worldStateOrigCountry') ?? null,
        });
    }
    return JSON.stringify(result);
}

/**
 * Hide specific base-layer features that have been deleted or superseded by earlier approved plans,
 * so the map reflects the world state at the time the viewed plan would be implemented.
 * @param {string} projectionJson  JSON: { hidden: { layerId: [featureId, ...], ... }, added: [{ layerId, geoType, id, typeIndex, coords }] }
 */
export function applyPlanProjection(projectionJson) {
    const projection = JSON.parse(projectionJson);

    // Step 1 — inject geometries added or altered by prior plans into their base layers.
    // Do this BEFORE hiding so the hide pass can also catch plan-added features.
    const addedList = Array.isArray(projection.added) ? projection.added : [];
    for (const item of addedList) {
        const layer = vectorLayers[item.layerId];
        if (!layer) continue;
        const gt = (item.geoType || 'point').toLowerCase();
        const coords = item.coords;
        if (!coords || coords.length === 0) continue;

        // Skip if this projected feature is already present (e.g. a layer was toggled off
        // and back on for the same plan view, without an intervening clearPlanProjection call).
        if (layer.getSource().getFeatures().some(f => f.get('_projAdded') && String(f.get('mspId')) === String(item.id))) {
            continue;
        }

        let olGeom;
        if (gt === 'polygon' || gt === 'polygons') {
            olGeom = new ol.geom.Polygon([coords]);
        } else if (gt === 'line' || gt === 'lines') {
            olGeom = new ol.geom.LineString(coords);
        } else {
            olGeom = new ol.geom.Point(coords[0]);
        }
        const feature = new ol.Feature({
            geometry: olGeom,
            mspId: item.id,
            mspType: item.typeIndex ?? 0,
            mspCountry: item.country ?? 0,
            _projAdded: true
        });
        layer.getSource().addFeature(feature);
    }

    // Step 2 — hide deleted / superseded features (original snapshot and projection-added alike).
    const hiddenMap = projection.hidden ?? {};
    for (const [layerId, ids] of Object.entries(hiddenMap)) {
        const layer = vectorLayers[layerId];
        if (!layer) continue;
        const idSet = new Set(ids.map(String));
        for (const feature of layer.getSource().getFeatures()) {
            if (idSet.has(String(feature.get('mspId')))) {
                feature.set('_projHidden', true);
            }
        }
        layer.getSource().changed();
    }
}

/** Restore all features hidden/added by applyPlanProjection. */
export function clearPlanProjection() {
    for (const layer of Object.values(vectorLayers)) {
        if (typeof layer.getSource !== 'function') continue;
        const source = layer.getSource();
        // Remove projection-added features.
        const toRemove = source.getFeatures().filter(f => f.get('_projAdded'));
        for (const f of toRemove) source.removeFeature(f);
        // Unhide projection-hidden features.
        let changed = toRemove.length > 0;
        for (const feature of source.getFeatures()) {
            if (feature.get('_projHidden')) {
                feature.unset('_projHidden');
                changed = true;
            }
        }
        if (changed) source.changed();
    }
}

export function setPlanOverlayVisible(visible) {
    const layer = vectorLayers[PLAN_OVERLAY_ID];
    if (layer) layer.setVisible(visible);
    scheduleShippingZones();
}

/** Hide a specific base geometry feature by its ID (used when editing modifies world-state geometry). */
export function hideBaseGeometry(layerId, featureId) {
    const layer = vectorLayers[layerId];
    if (!layer) return;
    const source = layer.getSource();
    for (const feature of source.getFeatures()) {
        if (String(feature.get('mspId')) === String(featureId)) {
            feature.set('_projHidden', true);
            source.changed();
            break;
        }
    }
}

/** Unhide a specific base geometry feature by its ID (used when undo restores original state). */
export function unhideBaseGeometry(layerId, featureId) {
    const layer = vectorLayers[layerId];
    if (!layer) return;
    const source = layer.getSource();
    for (const feature of source.getFeatures()) {
        if (String(feature.get('mspId')) === String(featureId)) {
            if (feature.get('_projHidden')) {
                feature.unset('_projHidden');
                source.changed();
            }
            break;
        }
    }
}

/** Check if a feature matches its original state (both coordinates and type). */
export function isFeatureInOriginalState(featureId) {
    if (!PLAN_OVERLAY_ID || !vectorLayers[PLAN_OVERLAY_ID]) return false;
    const overlaySource = vectorLayers[PLAN_OVERLAY_ID].getSource();
    const overlayFeature = overlaySource.getFeatures().find(f => String(f.getId()) === String(featureId));
    if (!overlayFeature) return false;
    
    const worldStateId = overlayFeature.get('_worldStateId');
    if (!worldStateId) return false; // Not a world-state feature
    
    const origCoords = overlayFeature.get('_worldStateOrigCoords');
    const origTypes = overlayFeature.get('_worldStateOrigTypes');
    if (!origCoords) return false;
    
    const currentGeom = overlayFeature.getGeometry();
    if (!currentGeom) return false;
    
    // Check if type and owner match the original
    if (origTypes !== undefined && overlayFeature.get('mspTypes') !== origTypes) {
        return false;
    }
    const origCountry = overlayFeature.get('_worldStateOrigCountry');
    if (origCountry !== undefined && overlayFeature.get('mspCountry') !== origCountry) {
        return false;
    }
    
    let currentCoords;
    if (currentGeom.getType() === 'Polygon') {
        currentCoords = currentGeom.getCoordinates()[0];
    } else if (currentGeom.getType() === 'LineString') {
        currentCoords = currentGeom.getCoordinates();
    } else if (currentGeom.getType() === 'Point') {
        currentCoords = [currentGeom.getCoordinates()];
    } else {
        return false;
    }
    
    // Compare coordinates using same tolerance as _coordsEqual for consistency
    if (currentCoords.length !== origCoords.length) return false;
    
    for (let i = 0; i < currentCoords.length; i++) {
        if (Math.abs(currentCoords[i][0] - origCoords[i][0]) > 0.01 ||
            Math.abs(currentCoords[i][1] - origCoords[i][1]) > 0.01) {
            return false;
        }
    }
    
    return true;
}

/** Check if a feature's coordinates and type match original and unhide base if so. */
export function checkAndUnhideIfOriginal(layerId, featureId) {
    if (isFeatureInOriginalState(featureId)) {
        const overlaySource = vectorLayers[PLAN_OVERLAY_ID].getSource();
        const overlayFeature = overlaySource.getFeatures().find(f => String(f.getId()) === String(featureId));
        if (overlayFeature) {
            const worldStateId = overlayFeature.get('_worldStateId');
            if (worldStateId) {
                unhideBaseGeometry(layerId, worldStateId);
            }
        }
    }
}

// ── Draggable floating panels ─────────────────────────────────────────────────

/**
 * Make a panel element draggable via a handle child that has the
 * `plans-panel-drag-handle` class.  Called automatically by the
 * MutationObserver set up in initMap.
 */
function initPanelDrag(panel) {
    if (panel._dragInitialized) return;
    panel._dragInitialized = true;

    const handle = panel.querySelector('.plans-panel-drag-handle');
    if (!handle) return;

    let startLeft, startTop;

    makeDraggable(handle, {
        onStart: () => {
            // Resolve current position: if still using CSS transform centering,
            // switch to explicit left/top so dragging works predictably.
            const rect = panel.getBoundingClientRect();
            panel.style.left      = rect.left + 'px';
            panel.style.top       = rect.top  + 'px';
            panel.style.transform = 'none';
            panel.classList.add('plans-panel--dragged');
            startLeft = rect.left;
            startTop  = rect.top;
        },
        onMove: (dx, dy) => {
            // Clamp inside the viewport with a small margin
            const margin = 8;
            const newLeft = Math.max(margin, Math.min(window.innerWidth  - panel.offsetWidth  - margin, startLeft + dx));
            const newTop  = Math.max(margin, Math.min(window.innerHeight - panel.offsetHeight - margin, startTop  + dy));
            panel.style.left = newLeft + 'px';
            panel.style.top  = newTop  + 'px';
        },
    });
}

// Watch for the plans panel being added to the DOM and auto-init drag on it.
(function observeFloatingPanels() {
    const tryInit = root => {
        const panel = root.id === 'plans-panel-float' ? root
            : root.querySelector?.('#plans-panel-float');
        if (panel) initPanelDrag(panel);
    };

    const observer = new MutationObserver(mutations => {
        for (const m of mutations) {
            for (const node of m.addedNodes) {
                if (node.nodeType === 1) tryInit(node);
            }
        }
    });

    observer.observe(document.body, { childList: true, subtree: true });
}());
