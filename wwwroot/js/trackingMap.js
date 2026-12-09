/*
 * trackingMap.js - MapLibre GL JS wrapper used by Tracker.razor and Monitor.razor.
 *
 * Loaded as an ES module through Blazor JS interop:
 *     var module = await JS.InvokeAsync<IJSObjectReference>("import", "./js/trackingMap.js");
 *
 * Requires the global `maplibregl` (CDN script tag in App.razor).
 * One map per page, so state lives in module-level variables.
 * All coordinates crossing the interop boundary are [longitude, latitude] pairs (GeoJSON order).
 */

const OSM_STYLE = {
    version: 8,
    sources: {
        osm: {
            type: 'raster',
            tiles: ['https://tile.openstreetmap.org/{z}/{x}/{y}.png'],
            tileSize: 256,
            maxzoom: 19,
            attribution: '&copy; <a href="https://www.openstreetmap.org/copyright">OpenStreetMap</a> contributors'
        }
    },
    layers: [
        {
            id: 'osm',
            type: 'raster',
            source: 'osm',
            // Mute the bright OSM tiles so the route lines stand out on the dark UI.
            paint: {
                'raster-saturation': -0.55,
                'raster-contrast': 0.1,
                'raster-brightness-max': 0.55
            }
        }
    ]
};

const EMPTY = { type: 'FeatureCollection', features: [] };

const LAYER_GROUPS = {
    raw: ['raw'],
    snapped: ['snapped-glow', 'snapped'],
    ghost: ['ghost']
};

let map = null;
let dotNet = null;           // DotNetObjectReference for map click callbacks
let geoRef = null;           // DotNetObjectReference for geolocation callbacks
let geoWatchId = null;
let trackCoords = [];        // raw GPS track held in JS so playback never re-sends the whole array
let vehicle = null;          // { marker, el, arrow, label, lng, lat, heading }
let startPin = null;
let endPin = null;
let tweenId = 0;
let follow = false;

// ---------------------------------------------------------------------------
// Helpers
// ---------------------------------------------------------------------------

function lineData(coords) {
    if (!coords || coords.length < 2) return EMPTY;
    return { type: 'Feature', properties: {}, geometry: { type: 'LineString', coordinates: coords } };
}

function multiLineData(segments) {
    if (!segments || segments.length === 0) return EMPTY;
    return { type: 'Feature', properties: {}, geometry: { type: 'MultiLineString', coordinates: segments } };
}

function setSource(id, data) {
    const source = map && map.getSource(id);
    if (source) source.setData(data);
}

function addLayers() {
    for (const id of ['ghost', 'route', 'raw', 'snapped']) {
        map.addSource(id, { type: 'geojson', data: EMPTY });
    }

    const round = { 'line-cap': 'round', 'line-join': 'round' };

    // Whole saved trip as a faint guide while a DVR scrub is in progress.
    map.addLayer({
        id: 'ghost', type: 'line', source: 'ghost', layout: round,
        paint: { 'line-color': '#9fb3c8', 'line-width': 3, 'line-opacity': 0.35 }
    });

    // Planned route (Tracker page).
    map.addLayer({
        id: 'route-casing', type: 'line', source: 'route', layout: round,
        paint: { 'line-color': '#04121a', 'line-width': 9, 'line-opacity': 0.65 }
    });
    map.addLayer({
        id: 'route', type: 'line', source: 'route', layout: round,
        paint: { 'line-color': '#38d0ff', 'line-width': 4, 'line-opacity': 0.95 }
    });

    // Raw (jittery) GPS trace: dashed orange.
    map.addLayer({
        id: 'raw', type: 'line', source: 'raw',
        layout: { 'line-cap': 'butt', 'line-join': 'round' },
        paint: { 'line-color': '#ff9f1c', 'line-width': 3, 'line-dasharray': [2, 1.4] }
    });

    // Snapped-to-road trace: solid emerald with a soft glow.
    map.addLayer({
        id: 'snapped-glow', type: 'line', source: 'snapped', layout: round,
        paint: { 'line-color': '#19e6a0', 'line-width': 12, 'line-opacity': 0.2, 'line-blur': 5 }
    });
    map.addLayer({
        id: 'snapped', type: 'line', source: 'snapped', layout: round,
        paint: { 'line-color': '#19e6a0', 'line-width': 4 }
    });
}

function createVehicle() {
    const el = document.createElement('div');
    el.className = 'veh';
    el.innerHTML =
        '<div class="veh-pulse"></div>' +
        '<svg class="veh-arrow" viewBox="0 0 24 24" aria-hidden="true">' +
        '<path d="M12 2 L20 21 L12 16.5 L4 21 Z"></path></svg>' +
        '<div class="veh-label">0 km/h</div>';

    const marker = new maplibregl.Marker({ element: el, anchor: 'center' });

    return {
        marker,
        el,
        arrow: el.querySelector('.veh-arrow'),
        label: el.querySelector('.veh-label'),
        lng: 0,
        lat: 0,
        heading: 0
    };
}

function createPin(kind, letter) {
    const el = document.createElement('div');
    el.className = `pin pin-${kind}`;
    el.innerHTML = `<span>${letter}</span>`;
    return new maplibregl.Marker({ element: el, anchor: 'bottom' });
}

/**
 * The arrow shows the vehicle's compass heading. The marker is a screen-space element, so when the user rotates
 * the map the arrow must turn by (heading - map bearing) to keep pointing the real-world direction of travel.
 */
function applyArrowRotation() {
    if (!vehicle || !map) return;
    vehicle.arrow.style.transform = `rotate(${vehicle.heading - map.getBearing()}deg)`;
}

function setVehiclePosition(lng, lat) {
    vehicle.lng = lng;
    vehicle.lat = lat;
    vehicle.marker.setLngLat([lng, lat]);
}

// ---------------------------------------------------------------------------
// Lifecycle
// ---------------------------------------------------------------------------

/**
 * Creates the map inside the element with the given id and resolves once it has loaded.
 * options: { center: [lng, lat], zoom: number, clickable: boolean }
 * When clickable, map clicks call dotNetRef.OnMapClicked(lat, lng).
 */
export function initMap(elementId, dotNetRef, options) {
    destroy();

    const opts = options || {};
    dotNet = dotNetRef || null;

    map = new maplibregl.Map({
        container: elementId,
        style: OSM_STYLE,
        center: opts.center || [32.5599, 15.5007],
        zoom: opts.zoom ?? 13,
        attributionControl: { compact: true }
    });

    map.addControl(new maplibregl.NavigationControl({ visualizePitch: false }), 'top-right');
    map.addControl(new maplibregl.ScaleControl({ unit: 'metric' }), 'bottom-left');

    return new Promise((resolve) => {
        map.on('load', () => {
            addLayers();

            if (opts.clickable && dotNet) {
                map.getCanvas().style.cursor = 'crosshair';
                map.on('click', (e) => {
                    dotNet.invokeMethodAsync('OnMapClicked', e.lngLat.lat, e.lngLat.lng).catch(() => { });
                });
            }

            // Keep the arrow pointing the real direction of travel while the user rotates the map.
            // The CSS transition is switched off during the gesture so the arrow does not lag behind the map.
            map.on('rotatestart', () => { if (vehicle) vehicle.arrow.style.transition = 'none'; });
            map.on('rotate', applyArrowRotation);
            map.on('rotateend', () => { if (vehicle) vehicle.arrow.style.transition = ''; });

            map.resize();
            resolve(true);
        });
    });
}

export function destroy() {
    stopGeolocation();

    if (tweenId) cancelAnimationFrame(tweenId);
    tweenId = 0;

    if (vehicle) vehicle.marker.remove();
    if (startPin) startPin.remove();
    if (endPin) endPin.remove();
    vehicle = startPin = endPin = null;

    if (map) map.remove();
    map = null;
    dotNet = null;
    trackCoords = [];
    follow = false;
}

export function resize() {
    if (map) map.resize();
}

// ---------------------------------------------------------------------------
// Tracker page: start / destination pins and the planned route
// ---------------------------------------------------------------------------

/** start / end are [lng, lat] or null. */
export function setPlannedPoints(start, end) {
    if (!map) return;

    if (startPin) { startPin.remove(); startPin = null; }
    if (endPin) { endPin.remove(); endPin = null; }

    if (start) {
        startPin = createPin('start', 'A');
        startPin.setLngLat(start).addTo(map);
    }
    if (end) {
        endPin = createPin('end', 'B');
        endPin.setLngLat(end).addTo(map);
    }
}

export function setRoute(coords) {
    setSource('route', lineData(coords));
}

export function clearRoute() {
    setSource('route', EMPTY);
}

export function fitBounds(coords, padding) {
    if (!map || !coords || coords.length === 0) return;

    if (coords.length === 1) {
        map.flyTo({ center: coords[0], zoom: Math.max(map.getZoom(), 15) });
        return;
    }

    const bounds = coords.reduce(
        (b, c) => b.extend(c),
        new maplibregl.LngLatBounds(coords[0], coords[0]));

    map.fitBounds(bounds, { padding: padding ?? 70, maxZoom: 17, duration: 700 });
}

// ---------------------------------------------------------------------------
// Monitor page: raw GPS track, snapped track, vehicle marker
// ---------------------------------------------------------------------------

/** Replaces the raw track. When showGhost is true the whole track is also drawn faintly (DVR mode). */
export function loadTrack(coords, showGhost) {
    trackCoords = (coords || []).slice();
    setSource('raw', lineData(trackCoords));
    setSource('ghost', showGhost ? lineData(trackCoords) : EMPTY);
}

/** Live mode: adds one fix to the growing raw polyline. */
export function appendPoint(lng, lat) {
    trackCoords.push([lng, lat]);
    setSource('raw', lineData(trackCoords));
}

/** DVR mode: draws the raw polyline up to and including the given point index. */
export function setProgress(index) {
    const n = Math.max(0, Math.min(index + 1, trackCoords.length));
    setSource('raw', lineData(trackCoords.slice(0, n)));
}

/** segments: array of polylines, each an array of [lng, lat]. */
export function setSnapped(segments) {
    setSource('snapped', multiLineData(segments));
}

export function clearSnapped() {
    setSource('snapped', EMPTY);
}

/** kind: 'raw' | 'snapped' | 'ghost' */
export function setLayerVisibility(kind, visible) {
    if (!map) return;
    for (const id of LAYER_GROUPS[kind] || []) {
        if (map.getLayer(id)) map.setLayoutProperty(id, 'visibility', visible ? 'visible' : 'none');
    }
}

/** Removes the raw, ghost and snapped lines and the vehicle marker. */
export function clearTrack() {
    trackCoords = [];
    setSource('raw', EMPTY);
    setSource('ghost', EMPTY);
    setSource('snapped', EMPTY);

    if (tweenId) cancelAnimationFrame(tweenId);
    tweenId = 0;
    if (vehicle) { vehicle.marker.remove(); vehicle = null; }
}

export function setFollow(on) {
    follow = !!on;
}

/**
 * Moves the vehicle marker (creating it on first use), rotates it to the heading and updates its speed label.
 * durationMs > 0 glides to the new position; 0 jumps.
 */
export function moveMarker(lng, lat, heading, speedKmh, durationMs) {
    if (!map) return;

    let first = false;
    if (!vehicle) {
        vehicle = createVehicle();
        vehicle.marker.setLngLat([lng, lat]).addTo(map);
        vehicle.lng = lng;
        vehicle.lat = lat;
        first = true;
    }

    // Rotate the short way round (350 -> 10 degrees should turn 20 degrees, not 340).
    const target = Number.isFinite(heading) ? ((heading % 360) + 360) % 360 : vehicle.heading;
    const current = ((vehicle.heading % 360) + 360) % 360;
    const delta = ((target - current + 540) % 360) - 180;
    vehicle.heading += delta;
    applyArrowRotation();

    const speed = Number.isFinite(speedKmh) ? speedKmh : 0;
    vehicle.label.textContent = `${Math.round(speed)} km/h`;
    vehicle.el.classList.toggle('is-idle', speed < 2);

    if (tweenId) cancelAnimationFrame(tweenId);
    tweenId = 0;

    const ms = durationMs > 0 ? durationMs : 0;
    if (first || ms === 0) {
        setVehiclePosition(lng, lat);
    } else {
        const fromLng = vehicle.lng;
        const fromLat = vehicle.lat;
        const startTime = performance.now();

        const step = (now) => {
            if (!vehicle) return;
            const t = Math.min(1, (now - startTime) / ms);
            setVehiclePosition(fromLng + (lng - fromLng) * t, fromLat + (lat - fromLat) * t);
            tweenId = t < 1 ? requestAnimationFrame(step) : 0;
        };
        tweenId = requestAnimationFrame(step);
    }

    if (follow) {
        if (first) {
            map.jumpTo({ center: [lng, lat], zoom: Math.max(map.getZoom(), 15) });
        } else {
            map.easeTo({ center: [lng, lat], duration: ms, easing: (t) => t });
        }
    }
}

// ---------------------------------------------------------------------------
// Device GPS (navigator.geolocation)
// ---------------------------------------------------------------------------

/**
 * Starts watchPosition and forwards each fix to dotNetRef.OnDeviceGps(lat, lng, speedMs, heading, accuracy).
 * Errors go to dotNetRef.OnDeviceGpsError(code, message). Returns false when geolocation is unsupported.
 * Needs a secure context: https, or http://localhost.
 */
export function startGeolocation(dotNetRef) {
    if (!('geolocation' in navigator)) return false;

    stopGeolocation();
    geoRef = dotNetRef;

    geoWatchId = navigator.geolocation.watchPosition(
        (pos) => {
            const c = pos.coords;
            geoRef && geoRef.invokeMethodAsync(
                'OnDeviceGps', c.latitude, c.longitude, c.speed, c.heading, c.accuracy).catch(() => { });
        },
        (err) => {
            geoRef && geoRef.invokeMethodAsync('OnDeviceGpsError', err.code, err.message).catch(() => { });
        },
        { enableHighAccuracy: true, maximumAge: 0, timeout: 15000 });

    return true;
}

export function stopGeolocation() {
    if (geoWatchId !== null) navigator.geolocation.clearWatch(geoWatchId);
    geoWatchId = null;
    geoRef = null;
}

// ---------------------------------------------------------------------------
// Network helper
// ---------------------------------------------------------------------------

/**
 * GETs a URL from the browser and returns the body text. Used for OSRM because the browser's TLS stack
 * works on machines where .NET's HttpClient cannot reach the server. OSRM sends CORS headers.
 * OSRM answers 400 with a JSON body for errors like NoMatch, so the body is returned whatever the status.
 */
export async function fetchText(url) {
    const response = await fetch(url, { headers: { Accept: 'application/json' } });
    return await response.text();
}