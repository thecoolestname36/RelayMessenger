// Google Maps module for the Map tab (GoogleMapsInterop.cs).
//
// One node store drives three marker layers:
//  - 2D map:      Advanced Markers styled as node "chips" (short name on a colour derived from the
//                 node number, as in the Meshtastic Android app).
//  - Street View: classic Markers bound to the panorama (panoramas only render classic Markers),
//                 drawn as the same chip via an SVG icon.
//  - 3D map:      Photorealistic 3D (maps3d library, loaded only when 3D is first opened). Nodes that
//                 report an altitude float at it (ABSOLUTE = metres above mean sea level, the same
//                 reference as Meshtastic Position.altitude) with a line down to the ground.
// Updates are diffed so unchanged nodes cost nothing, and 2D viewport fitting is deferred while the
// container is hidden (the Map tab stays mounted with display:none).
window.relayMessenger = window.relayMessenger || {};

(function () {
    const STALE_MS = 2 * 60 * 60 * 1000; // nodes not heard for 2 h are drawn faded
    const FOCUS_ZOOM = 14;
    const SINGLE_NODE_ZOOM = 12;
    const LOAD_TIMEOUT_MS = 30000;
    const ME_KEY = 'me';

    // ---- Google Maps API loading -------------------------------------------------------------
    // The Maps script is injected on first use with the key from appsettings ("GoogleMaps:ApiKey"),
    // with callback=window.relayMessenger.googleMaps.onMapsLoaded.
    let resolveApi, rejectApi;
    const apiReady = new Promise((res, rej) => { resolveApi = res; rejectApi = rej; });
    const apiAlreadyLoaded = () => !!(window.google && google.maps && google.maps.Map);
    let scriptRequested = false;

    function loadApi(apiKey) {
        if (scriptRequested || apiAlreadyLoaded()) return;
        if (!apiKey) throw new Error('No Google Maps API key configured (set "GoogleMaps:ApiKey" in appsettings.json).');
        scriptRequested = true;
        const script = document.createElement('script');
        script.async = true;
        script.onerror = () => { scriptRequested = false; rejectApi(new Error('Could not load the Google Maps script (blocked or offline?).')); };
        script.src = 'https://maps.googleapis.com/maps/api/js?key=' + encodeURIComponent(apiKey) +
            '&loading=async&callback=window.relayMessenger.googleMaps.onMapsLoaded&libraries=maps,marker';
        document.head.appendChild(script);
    }

    // Called by the Maps API when the key is invalid or not authorised for this site.
    window.gm_authFailure = function () {
        rejectApi(new Error('Google Maps rejected the API key (check key restrictions and billing).'));
    };

    // ---- Helpers -----------------------------------------------------------------------------
    const hexId = (id) => '!' + (Number(id) >>> 0).toString(16).padStart(8, '0');
    const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const shortLabel = (m) => (m.shortName || hexId(m.id).slice(-4)).substring(0, 4);
    const titleOf = (m, isMe) => (m.longName || hexId(m.id)) + (isMe ? ' (you)' : '');
    const hasAltitude = (m) => m.altitude !== null && m.altitude !== undefined;
    const isStale = (m) => !!m.lastHeardMs && Date.now() - m.lastHeardMs > STALE_MS;
    const dataKey = (m) => `${m.latitude},${m.longitude},${m.shortName},${m.longName},${m.lastHeardMs},${m.altitude}`;
    const MESH_GREEN = '#67ea94';

    // Port of Meshtastic-Android core/model NodeColors.nodeColorsFromNum: background = node num RGB,
    // foreground black/white by perceived brightness.
    function nodeColors(id) {
        const n = Number(id) >>> 0;
        const r = (n >> 16) & 0xff, g = (n >> 8) & 0xff, b = n & 0xff;
        const brightness = (r * 0.299 + g * 0.587 + b * 0.114) / 255;
        return { bg: `rgb(${r},${g},${b})`, fg: brightness > 0.5 ? '#000' : '#fff' };
    }

    function ago(ms) {
        if (!ms) return 'unknown';
        const s = Math.max(0, Math.round((Date.now() - ms) / 1000));
        if (s < 60) return 'just now';
        if (s < 3600) return Math.floor(s / 60) + ' min ago';
        if (s < 86400) return Math.floor(s / 3600) + ' h ago';
        return Math.floor(s / 86400) + ' d ago';
    }

    // Great-circle distance (m) and initial bearing (deg) between two lat/lng points.
    function distanceM(a, b) {
        const R = 6371000, toRad = Math.PI / 180;
        const dLat = (b.lat - a.lat) * toRad, dLng = (b.lng - a.lng) * toRad;
        const h = Math.sin(dLat / 2) ** 2 + Math.cos(a.lat * toRad) * Math.cos(b.lat * toRad) * Math.sin(dLng / 2) ** 2;
        return 2 * R * Math.asin(Math.sqrt(h));
    }
    function bearingDeg(a, b) {
        const toRad = Math.PI / 180;
        const y = Math.sin((b.lng - a.lng) * toRad) * Math.cos(b.lat * toRad);
        const x = Math.cos(a.lat * toRad) * Math.sin(b.lat * toRad) - Math.sin(a.lat * toRad) * Math.cos(b.lat * toRad) * Math.cos((b.lng - a.lng) * toRad);
        return (Math.atan2(y, x) / toRad + 360) % 360;
    }
    const fmtDistance = (m) => m < 1000 ? `${Math.round(m)} m` : `${(m / 1000).toFixed(m < 10000 ? 2 : 1)} km`;

    // Chip drawn as an SVG data URL for classic Markers (Street View).
    function chipIcon(m, isMe) {
        const { bg, fg } = nodeColors(m.id);
        const text = esc(shortLabel(m));
        const w = Math.max(38, 12 + text.length * 9), h = 24;
        const stroke = isMe ? MESH_GREEN : '#fff';
        const opacity = !isMe && isStale(m) ? 0.55 : 1;
        const svg = `<svg xmlns="http://www.w3.org/2000/svg" width="${w + 4}" height="${h + 4}" opacity="${opacity}">`
            + `<rect x="2" y="2" rx="12" ry="12" width="${w}" height="${h}" fill="${bg}" stroke="${stroke}" stroke-width="${isMe ? 3 : 2}"/>`
            + `<text x="${(w + 4) / 2}" y="${h / 2 + 6}" font-family="system-ui,sans-serif" font-size="12" font-weight="700" fill="${fg}" text-anchor="middle">${text}</text>`
            + `</svg>`;
        return {
            url: 'data:image/svg+xml;charset=UTF-8,' + encodeURIComponent(svg),
            anchor: new google.maps.Point((w + 4) / 2, (h + 4) / 2),
        };
    }

    function applyChip(el, m, isMe) {
        const { bg, fg } = nodeColors(m.id);
        el.textContent = shortLabel(m);
        el.style.background = bg;
        el.style.color = fg;
        el.classList.toggle('map-node-chip-stale', !isMe && isStale(m));
    }

    function chipElement(m, isMe) {
        const el = document.createElement('div');
        el.className = 'map-node-chip' + (isMe ? ' map-node-chip-me' : '');
        applyChip(el, m, isMe);
        return el;
    }

    // KML GroundOverlay: an image over a lat/lon box, rotated about its centre. google.maps.GroundOverlay
    // cannot rotate, so this is an OverlayView positioned from the projection (below markers, above tiles).
    // Created lazily because google.maps.OverlayView only exists once the API has loaded.
    let overlayClass = null;
    function RotatedGroundOverlay(o) {
        if (!overlayClass) {
            overlayClass = class extends google.maps.OverlayView {
                constructor(o) { super(); this.o = o; this.div = null; }
                onAdd() {
                    this.div = document.createElement('div');
                    this.div.className = 'map-ground-overlay';
                    const img = document.createElement('img');
                    img.src = this.o.imageUrl;
                    img.alt = '';
                    img.draggable = false;
                    img.style.opacity = this.o.opacity ?? 1;
                    this.div.appendChild(img);
                    this.getPanes().overlayLayer.appendChild(this.div);
                }
                draw() {
                    const proj = this.getProjection();
                    if (!proj || !this.div) return;
                    // Work in screen vectors so the image stays on the ground when the map itself is rotated
                    // (vector maps with rotation): east and north as the screen sees them, then the image is
                    // centred, sized in those units, and turned by the KML rotation seen from the screen.
                    const o = this.o, clat = (o.south + o.north) / 2, clng = (o.west + o.east) / 2, d = 1e-4;
                    const c = proj.fromLatLngToDivPixel(new google.maps.LatLng(clat, clng));
                    const pe = proj.fromLatLngToDivPixel(new google.maps.LatLng(clat, clng + d));
                    const pn = proj.fromLatLngToDivPixel(new google.maps.LatLng(clat + d, clng));
                    if (!c || !pe || !pn) return;
                    const ex = (pe.x - c.x) / d, ey = (pe.y - c.y) / d;   // screen px per degree east
                    const nx = (pn.x - c.x) / d, ny = (pn.y - c.y) / d;   // screen px per degree north
                    const w = Math.abs(o.east - o.west) * Math.hypot(ex, ey);
                    const h = Math.abs(o.north - o.south) * Math.hypot(nx, ny);
                    // Screen direction of the image's right edge: east turned counter-clockwise by the KML rotation.
                    const th = (o.rotation || 0) * Math.PI / 180;
                    const eu = [ex / Math.hypot(ex, ey), ey / Math.hypot(ex, ey)], nu = [nx / Math.hypot(nx, ny), ny / Math.hypot(nx, ny)];
                    const ax = Math.cos(th) * eu[0] + Math.sin(th) * nu[0], ay = Math.cos(th) * eu[1] + Math.sin(th) * nu[1];
                    const s = this.div.style;
                    s.left = (c.x - w / 2) + 'px';
                    s.top = (c.y - h / 2) + 'px';
                    s.width = w + 'px';
                    s.height = h + 'px';
                    s.transform = `rotate(${Math.atan2(ay, ax)}rad)`;
                }
                onRemove() { if (this.div) { this.div.remove(); this.div = null; } }
            };
        }
        return new overlayClass(o);
    }

    // Heatmap: google.maps.visualization.HeatmapLayer is deprecated/removed, so draw our own. Soft alpha blobs
    // are accumulated on a canvas, then alpha is mapped through a colour ramp. Created lazily like the above.
    let heatClass = null;
    const HEAT_RADIUS_PX = 36;
    let heatRamp = null;
    function heatRampColors() {
        if (heatRamp) return heatRamp;
        const c = document.createElement('canvas'); c.width = 1; c.height = 256;
        const g = c.getContext('2d'), grad = g.createLinearGradient(0, 0, 0, 256);
        [[0, 'rgba(0,0,255,0)'], [0.2, 'rgb(0,0,255)'], [0.4, 'rgb(0,255,255)'], [0.6, 'rgb(0,255,0)'], [0.8, 'rgb(255,255,0)'], [1, 'rgb(255,0,0)']]
            .forEach(([o, col]) => grad.addColorStop(o, col));
        g.fillStyle = grad; g.fillRect(0, 0, 1, 256);
        heatRamp = g.getImageData(0, 0, 1, 256).data;
        return heatRamp;
    }
    function HeatOverlay(points) {
        if (!heatClass) {
            heatClass = class extends google.maps.OverlayView {
                constructor(points) { super(); this.points = points; this.canvas = null; this.idle = null; }
                onAdd() {
                    this.canvas = document.createElement('canvas');
                    this.canvas.className = 'map-heat-canvas';
                    this.getPanes().overlayLayer.appendChild(this.canvas);
                    // Panning moves the pane, but the canvas only covers the viewport it was drawn for.
                    this.idle = google.maps.event.addListener(this.getMap(), 'idle', () => this.draw());
                }
                draw() {
                    const proj = this.getProjection(), map = this.getMap();
                    if (!proj || !map || !this.canvas) return;
                    const div = map.getDiv(), w = div.clientWidth, h = div.clientHeight, b = map.getBounds();
                    if (!b || !w || !h) return;
                    const origin = proj.fromLatLngToDivPixel(new google.maps.LatLng(b.getNorthEast().lat(), b.getSouthWest().lng()));
                    if (!origin) return;
                    const cv = this.canvas;
                    cv.width = w; cv.height = h;
                    cv.style.left = origin.x + 'px'; cv.style.top = origin.y + 'px';
                    const shade = document.createElement('canvas'); shade.width = w; shade.height = h;
                    const sg = shade.getContext('2d');
                    for (const p of this.points) {
                        const px = proj.fromLatLngToDivPixel(new google.maps.LatLng(p.latitude, p.longitude));
                        if (!px) continue;
                        const x = px.x - origin.x, y = px.y - origin.y;
                        if (x < -HEAT_RADIUS_PX || y < -HEAT_RADIUS_PX || x > w + HEAT_RADIUS_PX || y > h + HEAT_RADIUS_PX) continue;
                        const g = sg.createRadialGradient(x, y, 0, x, y, HEAT_RADIUS_PX);
                        const a = Math.max(0.15, Math.min(1, p.weight)) * 0.5;
                        g.addColorStop(0, `rgba(0,0,0,${a})`); g.addColorStop(1, 'rgba(0,0,0,0)');
                        sg.fillStyle = g; sg.fillRect(x - HEAT_RADIUS_PX, y - HEAT_RADIUS_PX, HEAT_RADIUS_PX * 2, HEAT_RADIUS_PX * 2);
                    }
                    const img = sg.getImageData(0, 0, w, h), d = img.data, ramp = heatRampColors();
                    for (let i = 0; i < d.length; i += 4) {
                        const a = d[i + 3];
                        if (!a) continue;
                        const k = a * 4;
                        d[i] = ramp[k]; d[i + 1] = ramp[k + 1]; d[i + 2] = ramp[k + 2]; d[i + 3] = Math.min(220, ramp[k + 3] ? a * 1.6 : 0);
                    }
                    cv.getContext('2d').putImageData(img, 0, 0);
                }
                onRemove() {
                    if (this.idle) google.maps.event.removeListener(this.idle);
                    if (this.canvas) { this.canvas.remove(); this.canvas = null; }
                }
            };
        }
        return new heatClass(points);
    }

    // ---- Map module ----------------------------------------------------------------------------
    function createMapModule(mapElement, host3d, options) {
        const useAdvanced = !!(google.maps.marker && google.maps.marker.AdvancedMarkerElement);
        const map = new google.maps.Map(mapElement, {
            center: { lat: 0, lng: 0 },
            zoom: 2,
            // Advanced markers require a map ID; DEMO_MAP_ID works for any key (set a real one in appsettings).
            mapId: options.mapId || 'DEMO_MAP_ID',
            // Light or dark map to match the user's system theme (needs a vector map ID, as above).
            colorScheme: (google.maps.ColorScheme && google.maps.ColorScheme.FOLLOW_SYSTEM) || 'FOLLOW_SYSTEM',
            gestureHandling: 'greedy',     // one-finger pan on phones; the map fills the tab
            clickableIcons: false,         // no Google POI popups competing with node info windows
            streetViewControl: true,       // pegman: drop into Street View, where node markers are shown too
            fullscreenControl: false,
            mapTypeControl: false,
        });
        const pano = map.getStreetView();
        const infoWindow = new google.maps.InfoWindow({ headerDisabled: true }); // our own close button lives in the content (see framed)
        const listeners = [];
        // The map can be rotated (vector map ID with rotation): keep image overlays on the ground, and give a way back to north.
        const compass = document.createElement('button');
        compass.type = 'button';
        compass.title = 'North up';
        compass.setAttribute('aria-label', 'Point the map north');
        compass.style.cssText = 'display:none;margin:10px;width:40px;height:40px;border-radius:50%;border:0;padding:0;cursor:pointer;background:#fff;box-shadow:0 1px 4px rgba(0,0,0,.4);';
        compass.innerHTML = '<svg viewBox="0 0 24 24" width="40" height="40"><path d="M12 3l4 9h-8z" fill="#d64545"/><path d="M12 21l-4-9h8z" fill="#666"/></svg>';
        compass.addEventListener('click', () => map.setHeading(0));
        map.controls[google.maps.ControlPosition.TOP_RIGHT].push(compass);
        listeners.push(map.addListener('heading_changed', () => {
            const h = map.getHeading() || 0;
            compass.style.display = Math.abs(h) > 0.5 && Math.abs(h) < 359.5 ? 'block' : 'none';
            compass.firstChild.style.transform = `rotate(${-h}deg)`;
            layers.forEach(l => l.views.forEach(v => v.draw()));
        }));

        // Node store: key (node id, or ME_KEY for my node) -> entry
        // entry = { data, isMe, key, m2d, el2d, mPano, m3d, pin3d }
        const nodes = new Map();
        let openKey = null;                // node whose info window is open
        let callbacks = null;              // .NET (GoogleMapsInterop) for "Node details"
        let interacted = false;            // user moved the 2D map: never auto-refit over their view
        let fitPending = false;            // a 2D fit was requested while the container had no size
        let autoFitted = false;            // first automatic 2D fit done

        // Node-data overlays; sig = last-drawn JSON per section, so unchanged sections are not rebuilt.
        const ov = { circles: [], lines: [], waypoints: [], heat: null, sig: {} };
        // SNR (dB) -> colour: good green, marginal amber, poor red.
        const snrColor = (snr) => snr >= 5 ? '#2e9d4f' : snr >= 0 ? '#9ac23c' : snr >= -7.5 ? '#e0a100' : '#d64545';

        // KML layers: id -> { data: google.maps.Data }
        const layers = new Map();

        function layerStyle(feature) {
            const p = (k) => feature.getProperty(k);
            const type = feature.getGeometry().getType();
            if (type === 'Point' || type === 'MultiPoint') {
                return {
                    title: p('name') || undefined,
                    icon: { path: google.maps.SymbolPath.CIRCLE, scale: 6, fillColor: p('iconColor') || '#e8710a', fillOpacity: 1, strokeColor: '#fff', strokeWeight: 2 },
                };
            }
            const isArea = type === 'Polygon' || type === 'MultiPolygon';
            return {
                strokeColor: p('stroke') || '#3388ff',
                strokeOpacity: p('noOutline') ? 0 : (p('strokeOpacity') ?? 1),
                strokeWeight: p('strokeWidth') ?? 2,
                fillColor: p('fill') || '#3388ff',
                fillOpacity: isArea ? (p('noFill') ? 0 : (p('fillOpacity') ?? 0.3)) : 0,
                clickable: true,
            };
        }

        // A parsed layer kept in IndexedDB (layerStore.js): read here, so its GeoJSON never passes through .NET.
        const layerVisible = new Map(), layersLoading = new Set();
        async function loadCachedLayer(l) {
            if (layersLoading.has(l.id)) return;
            layersLoading.add(l.id);
            try {
                const e = await window.relayMessenger.layerStore.getCached(l.id);
                if (!e || layers.has(l.id)) return;
                const layer = createLayer({ ...l, geoJson: e.layer?.geoJson, overlays: e.layer?.overlays || [] });
                if (layer) layer.setMap(layerVisible.get(l.id) ? map : null);
            } catch (err) {
                console.warn('Cached layer could not be read', l.name, err);
            } finally {
                layersLoading.delete(l.id);
            }
        }

        function createLayer(l) {
            const data = new google.maps.Data({ map: null, style: layerStyle });
            try { if (l.geoJson) data.addGeoJson(JSON.parse(l.geoJson)); } catch (e) { console.warn('Bad layer GeoJSON', l.name, e); }
            data.addListener('click', (ev) => {
                const name = ev.feature.getProperty('name'), desc = ev.feature.getProperty('description');
                if (!name && !desc) return;
                openKey = null;
                infoWindow.setContent(framed(`<div class="map-info"><b>${esc(name || l.name)}</b>${desc ? '<br>' + esc(desc) : ''}<br><small>${esc(l.name)}</small></div>`));
                infoWindow.setPosition(ev.latLng);
                infoWindow.open({ map });
            });
            const overlays = (l.overlays || []).filter(o => o && o.imageUrl);
            const views = overlays.map(o => new RotatedGroundOverlay(o));
            const layer = {
                data, overlays, views,
                setMap(m) { data.setMap(m); views.forEach(v => v.setMap(m)); },
            };
            layers.set(l.id, layer);
            return layer;
        }

        // 3D state (created lazily)
        let map3d = null, lib3d = null, is3d = false, card3d = null, fitted3d = false;

        // User intent comes from real input events, so programmatic moves never count as interaction.
        const markInteracted = () => { interacted = true; };
        mapElement.addEventListener('pointerdown', markInteracted, { passive: true });
        mapElement.addEventListener('wheel', markInteracted, { passive: true });
        listeners.push(map.addListener('click', () => { infoWindow.close(); openKey = null; }));

        // ---- Long press (touch) or right-click (mouse) on the 2D map: make a waypoint there ---------
        // (.NET: GoogleMapsInterop.OnMapLongPress opens the waypoint editor.) A bare OverlayView lends us the
        // projection that turns a screen point into a position.
        const projector = new (class extends google.maps.OverlayView { onAdd() { } draw() { } onRemove() { } })();
        projector.setMap(map);
        const LONG_PRESS_MS = 550, PRESS_SLOP_PX = 10;
        let press = null, pressHandledUntil = 0;
        const cancelPress = () => { if (press) { clearTimeout(press.timer); press = null; } };
        const onMapChrome = (t) => !!(t && t.closest && t.closest('gmp-advanced-marker, .map-waypoint, .gm-style-iw-c, .gm-style-cc, .gmnoprint, button, a'));
        function requestWaypoint(latLng) {
            // Android fires both our timer and a contextmenu for one press: only the first counts.
            if (Date.now() < pressHandledUntil) return;
            pressHandledUntil = Date.now() + 1000;
            if (!callbacks || !latLng || pano.getVisible()) return;
            infoWindow.close(); openKey = null;
            callbacks.invokeMethodAsync('OnMapLongPress', latLng.lat(), latLng.lng()).catch(err => console.warn('Could not open the waypoint editor', err));
        }
        // Some browsers (iOS Safari) still send a click when a long press ends. The editor has opened under the finger
        // by then, so that click would land on its backdrop and close it: swallow the click that ends the press.
        let swallowNextClick = false, swallowClickUntil = 0;
        const onPressDown = (ev) => {
            cancelPress();
            // Mouse users right-click instead; a second finger is a pinch, not a press.
            if (ev.pointerType === 'mouse' || !ev.isPrimary || onMapChrome(ev.target)) return;
            const rect = mapElement.getBoundingClientRect();
            const point = new google.maps.Point(ev.clientX - rect.left, ev.clientY - rect.top);
            press = {
                x: ev.clientX, y: ev.clientY,
                timer: setTimeout(() => {
                    press = null;
                    swallowNextClick = true;
                    const proj = projector.getProjection();
                    if (navigator.vibrate) { try { navigator.vibrate(15); } catch { /* not allowed */ } }
                    requestWaypoint(proj && proj.fromContainerPixelToLatLng(point));
                }, LONG_PRESS_MS),
            };
        };
        const onPressMove = (ev) => {
            if (press && Math.hypot(ev.clientX - press.x, ev.clientY - press.y) > PRESS_SLOP_PX) cancelPress();
        };
        const onPressUp = () => {
            cancelPress();
            if (swallowNextClick) { swallowNextClick = false; swallowClickUntil = Date.now() + 500; }
        };
        const onClickCapture = (ev) => {
            if (Date.now() < swallowClickUntil) { swallowClickUntil = 0; ev.preventDefault(); ev.stopPropagation(); }
        };
        const onContextMenu = (ev) => ev.preventDefault(); // no browser menu over the map
        mapElement.addEventListener('pointerdown', onPressDown, { passive: true });
        mapElement.addEventListener('pointermove', onPressMove, { passive: true });
        mapElement.addEventListener('pointercancel', cancelPress, { passive: true });
        window.addEventListener('pointerup', onPressUp, { capture: true, passive: true }); // the finger may lift over the editor
        window.addEventListener('click', onClickCapture, true);
        mapElement.addEventListener('contextmenu', onContextMenu);
        const removePressHandlers = () => {
            cancelPress();
            mapElement.removeEventListener('pointerdown', onPressDown);
            mapElement.removeEventListener('pointermove', onPressMove);
            mapElement.removeEventListener('pointercancel', cancelPress);
            window.removeEventListener('pointerup', onPressUp, { capture: true });
            window.removeEventListener('click', onClickCapture, true);
            mapElement.removeEventListener('contextmenu', onContextMenu);
            projector.setMap(null);
        };
        listeners.push(map.addListener('contextmenu', (ev) => {
            const fromPress = !!press;
            cancelPress();
            if (fromPress) swallowNextClick = true; // the press opened the editor: its closing click must not dismiss it
            if (fromPress || !ev.domEvent || ev.domEvent.pointerType !== 'touch') requestWaypoint(ev.latLng);
        }));

        listeners.push(infoWindow.addListener('closeclick', () => { openKey = null; }));

        // Street View: show node markers only while the panorama is visible; flag the view for CSS.
        const viewRoot = mapElement.parentElement;
        listeners.push(pano.addListener('visible_changed', () => {
            const visible = pano.getVisible();
            viewRoot && viewRoot.classList.toggle('is-streetview', visible);
            nodes.forEach(e => syncPanoMarker(e, visible));
            if (!visible && openKey !== null) { infoWindow.close(); openKey = null; }
        }));

        const isVisible = () => mapElement.offsetWidth > 0 && mapElement.offsetHeight > 0;
        // The map's box changes when the chat is docked beside it or taken away: tell Maps (it keeps the centre).
        const resizeObserver = new ResizeObserver(() => {
            if (!isVisible()) return;
            google.maps.event.trigger(map, 'resize');
            if (fitPending) fitAll2d();
        });
        resizeObserver.observe(mapElement);

        const positionOf = (e) => ({ lat: e.data.latitude, lng: e.data.longitude });
        const meEntry = () => nodes.get(ME_KEY) || null;

        // ---- Info content (built on open so "last heard"/distance are current) -----------------
        function infoContent(e) {
            const m = e.data;
            const div = document.createElement('div');
            div.className = 'map-info';
            const me = meEntry();
            let extra = '';
            if (hasAltitude(m)) extra += `<br/>Altitude: ${esc(Math.round(m.altitude))} m MSL`;
            if (me && me !== e) {
                const d = distanceM(positionOf(me), positionOf(e));
                extra += `<br/>${esc(fmtDistance(d))} away, bearing ${Math.round(bearingDeg(positionOf(me), positionOf(e)))}°`;
                if (hasAltitude(m) && hasAltitude(me.data)) {
                    const dAlt = m.altitude - me.data.altitude;
                    extra += ` · ${dAlt >= 0 ? '+' : ''}${Math.round(dAlt)} m`;
                }
            }
            div.innerHTML = `<strong>${esc(titleOf(m, e.isMe))}</strong><br/>`
                + `<code>${esc(hexId(m.id))}</code><br/>`
                + `${m.latitude.toFixed(5)}, ${m.longitude.toFixed(5)}${extra}<br/>`
                + `Last heard: ${esc(ago(m.lastHeardMs))}`;
            const actions = document.createElement('div');
            actions.className = 'map-info-actions';
            // Opens a DM with the node (.NET: GoogleMapsInterop.OnMessageNode): in the chat docked on the map, else in
            // Conversations. Needs the node's public key, as the Nodes page does.
            if (callbacks && !e.isMe) {
                const msg = button('bi-chat-left-text', 'Message', () => {
                    infoWindow.close();
                    if (card3d) card3d.hidden = true;
                    callbacks.invokeMethodAsync('OnMessageNode', m.id).catch(err => console.warn('Could not open the conversation', err));
                });
                if (!m.canMessage) { msg.disabled = true; msg.title = "Needs this node's public key (waiting for its NodeInfo)"; }
                actions.appendChild(msg);
            }
            // Opens the node on the Nodes page (.NET: GoogleMapsInterop.OnOpenNode). Street View stays on the pegman.
            if (callbacks) actions.appendChild(button('bi-person-vcard', 'Node details', () => {
                infoWindow.close();
                if (card3d) card3d.hidden = true;
                callbacks.invokeMethodAsync('OnOpenNode', m.id).catch(err => console.warn('Could not open node details', err));
            }));
            if (actions.childElementCount) div.appendChild(actions);
            return div;
        }

        // Waypoint popup: name, description, who made it, expiry, and Edit when we may change it.
        function waypointContent(w) {
            const div = document.createElement('div');
            div.className = 'map-info';
            const exp = w.expiresMs ? `<br><small>Expires ${esc(new Date(w.expiresMs).toLocaleString())}</small>` : '';
            const by = w.by ? `<br><small>By ${esc(w.by)}${w.locked ? ' · <i class="bi bi-lock-fill"></i> locked' : ''}</small>` : '';
            div.innerHTML = `<b>${esc(w.icon || '📍')} ${esc(w.name || 'Waypoint')}</b>${w.description ? '<br>' + esc(w.description) : ''}${by}${exp}`;
            if (callbacks && w.editable) {
                const actions = document.createElement('div');
                actions.className = 'map-info-actions';
                actions.appendChild(button('bi-pencil', 'Edit', () => {
                    infoWindow.close();
                    callbacks.invokeMethodAsync('OnEditWaypoint', w.id).catch(err => console.warn('Could not open the waypoint editor', err));
                }));
                div.appendChild(actions);
            }
            return div;
        }

        // InfoWindow body: the content plus a close button (the built-in header is disabled; it left an empty gap).
        function framed(content) {
            const wrap = document.createElement('div');
            wrap.className = 'map-info-frame';
            if (typeof content === 'string') wrap.innerHTML = content; else wrap.appendChild(content);
            const close = document.createElement('button');
            close.type = 'button';
            close.className = 'map-info-close';
            close.setAttribute('aria-label', 'Close');
            close.innerHTML = '<i class="bi bi-x-lg"></i>';
            close.addEventListener('click', (ev) => { ev.stopPropagation(); infoWindow.close(); openKey = null; });
            wrap.prepend(close);
            return wrap;
        }

        function button(icon, text, onClick) {
            const b = document.createElement('button');
            b.type = 'button';
            b.className = 'btn btn-sm btn-outline-secondary';
            b.innerHTML = `<i class="bi ${icon}"></i> ${esc(text)}`;
            b.addEventListener('click', (ev) => { ev.stopPropagation(); onClick(); });
            return b;
        }

        function openInfo(key) {
            const e = nodes.get(key);
            if (!e) return;
            openKey = key;
            const inPano = pano.getVisible();
            infoWindow.setContent(framed(infoContent(e)));
            infoWindow.open(inPano ? { map: pano, anchor: e.mPano } : { map, anchor: e.m2d });
        }

        // ---- 2D markers ---------------------------------------------------------------------------
        function create2d(e) {
            const m = e.data, position = positionOf(e);
            if (useAdvanced) {
                e.el2d = chipElement(m, e.isMe);
                e.m2d = new google.maps.marker.AdvancedMarkerElement({ map, position, content: e.el2d, gmpClickable: true, title: titleOf(m, e.isMe), zIndex: e.isMe ? 1000 : undefined });
            } else {
                e.m2d = new google.maps.Marker({ map, position, title: titleOf(m, e.isMe), zIndex: e.isMe ? 1000 : undefined, icon: chipIcon(m, e.isMe) });
            }
            const open = () => openInfo(e.isMe ? ME_KEY : m.id);
            // Advanced markers take DOM-style 'gmp-click' events (addListener is deprecated for them).
            if (useAdvanced) e.m2d.addEventListener('gmp-click', open);
            else e.m2d.addListener('click', open);
        }

        function update2d(e) {
            const m = e.data, position = positionOf(e);
            if (useAdvanced) {
                e.m2d.position = position;
                e.m2d.title = titleOf(m, e.isMe);
                applyChip(e.el2d, m, e.isMe);
            } else {
                e.m2d.setPosition(position);
                e.m2d.setIcon(chipIcon(m, e.isMe));
            }
        }

        // ---- Street View markers --------------------------------------------------------------------
        function syncPanoMarker(e, visible) {
            if (!visible) {
                if (e.mPano) { e.mPano.setMap(null); e.mPano = null; }
                return;
            }
            if (!e.mPano) {
                e.mPano = new google.maps.Marker({ map: pano, position: positionOf(e), title: titleOf(e.data, e.isMe), icon: chipIcon(e.data, e.isMe), zIndex: e.isMe ? 1000 : undefined });
                e.mPano.addListener('click', () => openInfo(e.isMe ? ME_KEY : e.data.id));
            } else {
                e.mPano.setPosition(positionOf(e));
                e.mPano.setTitle(titleOf(e.data, e.isMe));
                e.mPano.setIcon(chipIcon(e.data, e.isMe));
            }
        }

        // ---- 3D markers -----------------------------------------------------------------------------
        // A large chip with a pointer, in the node's colour with a white (you: green) outline and a shadow, so it
        // stands out on satellite imagery. Marker3D elements take custom content as a <template> holding an <img>.
        function chip3dSvg(m, isMe) {
            const { bg, fg } = nodeColors(m.id);
            const text = esc(shortLabel(m));
            const w = Math.max(56, 24 + text.length * 12), h = 36, tail = 11, pad = 5, sw = isMe ? 4 : 3;
            const W = w + pad * 2, H = h + tail + pad * 2, cx = W / 2;
            const stroke = isMe ? MESH_GREEN : '#fff';
            const opacity = !isMe && isStale(m) ? 0.6 : 1;
            return `<svg xmlns="http://www.w3.org/2000/svg" width="${W}" height="${H}" viewBox="0 0 ${W} ${H}" opacity="${opacity}">`
                + `<defs><filter id="s" x="-20%" y="-20%" width="140%" height="160%"><feDropShadow dx="0" dy="2" stdDeviation="2" flood-color="#000" flood-opacity=".55"/></filter></defs>`
                + `<g filter="url(#s)">`
                + `<path d="M${cx - 8} ${pad + h - 1} L${cx} ${pad + h + tail} L${cx + 8} ${pad + h - 1} Z" fill="${stroke}"/>`
                + `<rect x="${pad}" y="${pad}" rx="${h / 2}" ry="${h / 2}" width="${w}" height="${h}" fill="${bg}" stroke="${stroke}" stroke-width="${sw}"/>`
                + `</g>`
                + `<text x="${cx}" y="${pad + h / 2 + 6}" font-family="system-ui,sans-serif" font-size="17" font-weight="800" fill="${fg}" text-anchor="middle">${text}</text>`
                + `</svg>`;
        }
        function chip3dTemplate(svg) {
            const img = document.createElement('img');
            img.src = 'data:image/svg+xml;charset=UTF-8,' + encodeURIComponent(svg);
            const tpl = document.createElement('template');
            tpl.content.append(img);
            return tpl;
        }
        function setChip3d(e) {
            const svg = chip3dSvg(e.data, e.isMe);
            if (svg === e.chip3d) return; // unchanged: keep the element
            e.chip3d = svg;
            e.m3d.replaceChildren(chip3dTemplate(svg));
        }

        function marker3dOptions(e) {
            const m = e.data, alt = hasAltitude(m);
            return {
                position: { lat: m.latitude, lng: m.longitude, altitude: alt ? m.altitude : 0 },
                altitudeMode: alt ? 'ABSOLUTE' : 'CLAMP_TO_GROUND',
                extruded: alt,                 // line from the node down to the ground
                drawsWhenOccluded: true,       // keep nodes visible behind buildings/terrain
                sizePreserved: true,
                label: m.longName || hexId(m.id),
            };
        }

        function sync3d(e) {
            if (!map3d) return;
            if (!e.m3d) {
                e.m3d = new lib3d.Marker3DInteractiveElement(marker3dOptions(e));
                setChip3d(e);
                e.m3d.addEventListener('gmp-click', () => showCard3d(e));
                map3d.append(e.m3d);
            } else {
                Object.assign(e.m3d, marker3dOptions(e));
                setChip3d(e);
            }
        }

        function remove3d(e) {
            if (e.m3d) { e.m3d.remove(); e.m3d = null; e.chip3d = null; }
        }

        function showCard3d(e) {
            if (!card3d) {
                card3d = document.createElement('div');
                card3d.className = 'map-3d-card';
                host3d.appendChild(card3d);
            }
            card3d.replaceChildren(infoContent(e));
            const close = button('bi-x-lg', '', () => { card3d.hidden = true; });
            close.classList.add('map-3d-card-close');
            card3d.prepend(close);
            card3d.hidden = false;
        }

        function cameraFor(entries) {
            if (entries.length === 0) return null;
            const lat = entries.reduce((s, e) => s + e.data.latitude, 0) / entries.length;
            const lng = entries.reduce((s, e) => s + e.data.longitude, 0) / entries.length;
            const center = { lat, lng };
            const spread = Math.max(...entries.map(e => distanceM(center, positionOf(e))));
            const alts = entries.filter(e => hasAltitude(e.data)).map(e => e.data.altitude);
            const altitude = alts.length ? alts.reduce((a, b) => a + b, 0) / alts.length : 0;
            return { center: { lat, lng, altitude }, range: Math.max(1500, spread * 3), tilt: 60, heading: 0 };
        }

        function fit3d() {
            const camera = cameraFor([...nodes.values()]);
            if (camera) map3d.flyCameraTo({ endCamera: camera, durationMillis: 1500 });
        }

        // Camera looking at a location (the user's position). With a known altitude the camera can sit
        // close; without one stay higher so the camera is not placed inside terrain.
        function cameraAt(loc) {
            const known = loc.altitude !== null && loc.altitude !== undefined;
            return {
                center: { lat: loc.latitude, lng: loc.longitude, altitude: known ? loc.altitude : 0 },
                range: known ? 900 : 2500,
                tilt: known ? 65 : 55,
                heading: 0,
            };
        }

        function focus3d(e) {
            if (!map3d) return;
            const m = e.data;
            map3d.flyCameraTo({
                endCamera: { center: { lat: m.latitude, lng: m.longitude, altitude: hasAltitude(m) ? m.altitude : 0 }, range: 600, tilt: 65, heading: map3d.heading || 0 },
                durationMillis: 1500,
            });
            showCard3d(e);
        }

        async function ensure3d(startAt) {
            if (map3d) return;
            const maps3d = await google.maps.importLibrary('maps3d');
            lib3d = { Map3DElement: maps3d.Map3DElement, Marker3DInteractiveElement: maps3d.Marker3DInteractiveElement };
            const start = (startAt && cameraAt(startAt))
                || cameraFor([...nodes.values()])
                || { center: { lat: map.getCenter().lat(), lng: map.getCenter().lng(), altitude: 0 }, range: 5000, tilt: 60, heading: 0 };
            map3d = new lib3d.Map3DElement({ ...start, mode: 'HYBRID' });
            map3d.classList.add('map-3d');
            host3d.prepend(map3d);
            fitted3d = !!startAt || nodes.size > 0; // don't auto-fit away from the user's location
            nodes.forEach(sync3d);
        }

        // ---- 2D fitting -----------------------------------------------------------------------------
        function fitAll2d() {
            const all = [...nodes.values()];
            if (all.length === 0) return false;
            if (!isVisible()) { fitPending = true; return true; } // fitting a 0x0 map gives a bogus zoom
            fitPending = false;
            if (all.length === 1) {
                map.setCenter(positionOf(all[0]));
                map.setZoom(SINGLE_NODE_ZOOM);
            } else {
                const bounds = new google.maps.LatLngBounds();
                all.forEach(e => bounds.extend(positionOf(e)));
                map.fitBounds(bounds, 48);
            }
            return true;
        }

        // ---- Store updates --------------------------------------------------------------------------
        function upsert(key, data, isMe) {
            let e = nodes.get(key);
            if (!e) {
                e = { data, isMe, key: dataKey(data) };
                nodes.set(key, e);
                create2d(e);
                syncPanoMarker(e, pano.getVisible());
                sync3d(e);
                return;
            }
            const k = dataKey(data);
            if (e.key === k) return; // unchanged
            e.data = data;
            e.key = k;
            update2d(e);
            if (e.mPano) syncPanoMarker(e, true);
            sync3d(e);
            if (openKey === key) openInfo(key);
        }

        function remove(key) {
            const e = nodes.get(key);
            if (!e) return;
            if (useAdvanced) e.m2d.map = null; else e.m2d.setMap(null);
            syncPanoMarker(e, false);
            remove3d(e);
            nodes.delete(key);
            if (openKey === key) { infoWindow.close(); openKey = null; }
        }

        const api = {
            setCallbacks: function (ref) { callbacks = ref; },

            // list: [{ id, shortName, longName, latitude, longitude, altitude, lastHeardMs }] (excluding me)
            syncMarkers: function (list) {
                const seen = new Set();
                for (const m of list || []) {
                    if (!m || !m.id || (!m.latitude && !m.longitude)) continue;
                    seen.add(m.id);
                    upsert(m.id, m, false);
                }
                for (const key of [...nodes.keys()]) {
                    if (key !== ME_KEY && !seen.has(key)) remove(key);
                }
                if (!autoFitted && !interacted && nodes.size > 0) autoFitted = fitAll2d();
                if (map3d && !fitted3d && nodes.size > 0) { fitted3d = true; fit3d(); }
            },

            // me: same shape as a marker, or null to remove
            setMe: function (m) {
                if (!m) remove(ME_KEY); else upsert(ME_KEY, m, true);
            },

            // The tab became visible: run any deferred fit and refresh time-based ("stale") styling.
            refresh: function () {
                nodes.forEach(e => { if (useAdvanced) applyChip(e.el2d, e.data, e.isMe); });
                if (fitPending || (!interacted && !autoFitted)) autoFitted = fitAll2d() || autoFitted;
            },

            fitAll: function () {
                if (is3d) { fit3d(); return; }
                if (pano.getVisible()) pano.setVisible(false);
                interacted = false;
                fitAll2d();
            },

            focusNode: function (id) {
                const me = meEntry();
                const e = nodes.get(id) || (me && me.data.id === id ? me : null);
                if (!e) return;
                if (is3d) { focus3d(e); return; }
                if (pano.getVisible()) pano.setVisible(false);
                interacted = true; // the user asked for this view; keep it
                fitPending = false;
                map.panTo(positionOf(e));
                if ((map.getZoom() || 0) < FOCUS_ZOOM) map.setZoom(FOCUS_ZOOM);
                openInfo(e.isMe ? ME_KEY : id);
            },

            // Switches between the 2D map and the photorealistic 3D map. Resolves false if 3D is unavailable.
            // startAt ({ latitude, longitude, altitude }) positions the 3D camera there; otherwise it fits all nodes.
            set3d: async function (enabled, startAt) {
                if (enabled === is3d) return true;
                const created = enabled && !map3d;
                if (enabled) {
                    try {
                        await ensure3d(startAt);
                    } catch (err) {
                        console.warn('3D map unavailable', err);
                        return false;
                    }
                    if (pano.getVisible()) pano.setVisible(false);
                    infoWindow.close(); openKey = null;
                }
                is3d = enabled;
                host3d.hidden = !enabled;
                mapElement.hidden = enabled;
                viewRoot && viewRoot.classList.toggle('is-3d', enabled);
                if (!enabled && card3d) card3d.hidden = true;
                // Move the camera once the 3D view is visible. A newly created map already starts at startAt
                // (or fitted to the nodes), so only an existing one needs to fly.
                if (enabled && map3d && !created) {
                    if (startAt) map3d.flyCameraTo({ endCamera: cameraAt(startAt), durationMillis: 1200 });
                    else fit3d();
                }
                return true;
            },

            // Node-data overlays: precision circles, neighbour links, waypoints and a heatmap. .NET sends only
            // what is switched on; each section is rebuilt only when it changed.
            setOverlays: function (o) {
                o = o || {};
                const sig = (v) => JSON.stringify(v || []);
                const s = { precision: sig(o.precision), links: sig(o.links), waypoints: sig(o.waypoints), heat: sig(o.heat) };

                if (s.precision !== ov.sig.precision) {
                    ov.circles.forEach(c => c.setMap(null));
                    ov.circles = (o.precision || []).map(p => new google.maps.Circle({
                        map, center: { lat: p.latitude, lng: p.longitude }, radius: p.radiusMeters,
                        fillColor: nodeColors(p.nodeId).bg, fillOpacity: 0.2, strokeColor: nodeColors(p.nodeId).bg, strokeOpacity: 0.6, strokeWeight: 1,
                        clickable: false, zIndex: Math.max(1, 1e7 - Math.round(p.radiusMeters)),
                    }));
                }
                if (s.links !== ov.sig.links) {
                    ov.lines.forEach(l => l.setMap(null));
                    ov.lines = (o.links || []).map(l => {
                        const line = new google.maps.Polyline({
                            map, path: [{ lat: l.fromLatitude, lng: l.fromLongitude }, { lat: l.toLatitude, lng: l.toLongitude }],
                            strokeColor: snrColor(l.snr), strokeOpacity: 0.85, strokeWeight: 3, zIndex: 5,
                        });
                        line.addListener('click', (ev) => {
                            openKey = null;
                            infoWindow.setContent(framed(`<div class="map-info"><b>${esc(l.fromName)}</b> → <b>${esc(l.toName)}</b><br>SNR ${Number(l.snr).toFixed(1)} dB</div>`));
                            infoWindow.setPosition(ev.latLng);
                            infoWindow.open({ map });
                        });
                        return line;
                    });
                }
                if (s.waypoints !== ov.sig.waypoints) {
                    ov.waypoints.forEach(m => { m.map = null; });
                    ov.waypoints = (o.waypoints || []).map(w => {
                        const el = document.createElement('div');
                        el.className = 'map-waypoint';
                        el.textContent = w.icon || '📍';
                        const m = useAdvanced
                            ? new google.maps.marker.AdvancedMarkerElement({ map, position: { lat: w.latitude, lng: w.longitude }, content: el, gmpClickable: true, title: w.name || 'Waypoint', zIndex: 20 })
                            : null;
                        if (m) {
                            m.addEventListener('gmp-click', () => {
                                openKey = null;
                                infoWindow.setContent(framed(waypointContent(w)));
                                infoWindow.open({ map, anchor: m });
                            });
                        }
                        return m;
                    }).filter(Boolean);
                }
                if (s.heat !== ov.sig.heat) {
                    if (ov.heat) { ov.heat.setMap(null); ov.heat = null; }
                    if ((o.heat || []).length) { ov.heat = new HeatOverlay(o.heat); ov.heat.setMap(map); }
                }
                ov.sig = s;
            },

            // KML/KMZ layers (already converted to GeoJSON by .NET). One google.maps.Data per layer so a
            // layer can be hidden or removed on its own. geoJson is null when the layer is already here.
            syncLayers: function (list) {
                const keep = new Set((list || []).map(l => l.id));
                for (const [id, layer] of layers) {
                    if (!keep.has(id)) { layer.setMap(null); layers.delete(id); }
                }
                for (const l of list || []) {
                    layerVisible.set(l.id, l.visible);
                    let layer = layers.get(l.id);
                    if (!layer && l.cached) { loadCachedLayer(l); continue; }
                    if (!layer && (l.geoJson || (l.overlays && l.overlays.length))) layer = createLayer(l);
                    if (layer) layer.setMap(l.visible ? map : null);
                }
            },

            fitLayer: function (id) {
                const layer = layers.get(id);
                if (!layer) return;
                const bounds = new google.maps.LatLngBounds();
                let any = false;
                layer.data.forEach(f => f.getGeometry().forEachLatLng(ll => { bounds.extend(ll); any = true; }));
                for (const o of layer.overlays) { bounds.extend({ lat: o.north, lng: o.east }); bounds.extend({ lat: o.south, lng: o.west }); any = true; }
                if (!any) return;
                interacted = true;
                map.fitBounds(bounds, 48);
            },

            setCenter: function (lat, lng) { interacted = true; map.panTo({ lat, lng }); },
            setZoom: function (zoom) { interacted = true; map.setZoom(zoom); },

            dispose: function () {
                resizeObserver.disconnect();
                removePressHandlers();
                mapElement.removeEventListener('pointerdown', markInteracted);
                mapElement.removeEventListener('wheel', markInteracted);
                listeners.forEach(l => google.maps.event.removeListener(l));
                infoWindow.close();
                [...nodes.keys()].forEach(remove);
                layers.forEach(layer => layer.setMap(null)); layers.clear();
                ov.circles.forEach(c => c.setMap(null)); ov.lines.forEach(l => l.setMap(null));
                ov.waypoints.forEach(m => { m.map = null; }); if (ov.heat) ov.heat.setMap(null);
                if (map3d) { map3d.remove(); map3d = null; }
                if (card3d) { card3d.remove(); card3d = null; }
            },
        };
        return api;
    }

    window.relayMessenger.googleMaps = {
        onMapsLoaded: function () { resolveApi(); },

        // Resolves with the map module once the Maps API is loaded and #map exists.
        // Returns the plain object: Blazor wraps it as an IJSObjectReference because the .NET call
        // expects one (wrapping it here too would hand .NET a reference to the wrapper).
        initSafe: async function (options) {
            loadApi((options || {}).apiKey);
            const timeout = new Promise((_, rej) => setTimeout(
                () => rej(new Error('Timed out loading Google Maps (blocked or offline?).')), LOAD_TIMEOUT_MS));
            if (!apiAlreadyLoaded()) await Promise.race([apiReady, timeout]);
            const mapElement = document.getElementById('map');
            const host3d = document.getElementById('map3d');
            if (!mapElement || !host3d) throw new Error('Map elements not found.');
            return createMapModule(mapElement, host3d, options || {});
        },
    };
})();
