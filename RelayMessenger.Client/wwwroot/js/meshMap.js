// Map module for the Map tab (.NET side: Interops/MeshMapInterop.cs), built on MapLibre GL with OpenFreeMap tiles.
//
// MapLibre is not part of the startup download: it is loaded on first use (lib/maplibre-gl-6.21.0/, a folder
// named by version so browsers keep it cached across our releases). Node chips and waypoints are DOM markers
// (always above the map's own layers); KML layers, precision circles, neighbour links and the heatmap are
// GeoJSON sources with layers. A style switch (light/dark) drops every custom source and layer, so all of them
// are rebuilt from the data kept here after each style load.
// Updates are diffed so unchanged nodes cost nothing, and viewport fitting is deferred while the container is
// hidden (the Map tab stays mounted with display:none).
window.relayMessenger = window.relayMessenger || {};

(function () {
    const STALE_MS = 2 * 60 * 60 * 1000; // nodes not heard for 2 h are drawn faded
    const FOCUS_ZOOM = 14;
    const SINGLE_NODE_ZOOM = 12;
    const FIT_PADDING = 48;
    const LOAD_TIMEOUT_MS = 30000;
    const ME_KEY = 'me';
    // Crowded pins, as in the Meshtastic Android app (NodeStack.kt, NodeClusterMarkers.kt).
    const STACK_M = 5;            // nodes closer than this share one pin with a count
    const CLUSTER_PX = 50;        // pins within this many pixels...
    const CLUSTER_MIN = 10;       // ...become one bubble when there are at least this many
    const CLUSTER_MAX_ZOOM = 20;  // and not when zoomed in further than this
    const LIB_DIR = 'lib/maplibre-gl-6.21.0/';

    // ---- MapLibre loading ----------------------------------------------------------------------
    // Loaded lazily and shared: concurrent callers wait on one load, and a failed load can be retried.
    let libPromise = null, cssPromise = null, loadAttempts = 0;

    function hasWebGl2() {
        try {
            const gl = document.createElement('canvas').getContext('webgl2');
            if (!gl) return false;
            const lose = gl.getExtension('WEBGL_lose_context'); // give the context back; the map makes its own
            if (lose) lose.loseContext();
            return true;
        } catch { return false; }
    }

    function loadCss(href) {
        if (cssPromise) return cssPromise;
        // The node mini map (miniMap.js) loads the same stylesheet; never add it twice.
        if ([...document.querySelectorAll('link[rel=stylesheet]')].some(l => l.href === href)) return (cssPromise = Promise.resolve());
        cssPromise = new Promise((resolve, reject) => {
            const link = document.createElement('link');
            link.rel = 'stylesheet';
            link.href = href;
            link.onload = () => resolve();
            link.onerror = () => { link.remove(); cssPromise = null; reject(new Error('css')); };
            document.head.appendChild(link);
        });
        return cssPromise;
    }

    function loadLib() {
        if (libPromise) return libPromise;
        const attempt = loadAttempts++;
        const p = (async () => {
            if (!hasWebGl2()) throw new Error("This browser can't show the map: WebGL 2 is turned off or not supported.");
            const base = new URL(LIB_DIR, document.baseURI);
            // A failed import() may be remembered by the browser, so a retry asks for a different URL.
            const moduleUrl = new URL('maplibre-gl.mjs', base).href + (attempt ? '?retry=' + attempt : '');
            let timer;
            const timeout = new Promise((_, rej) => { timer = setTimeout(() => rej(new Error('timeout')), LOAD_TIMEOUT_MS); });
            try {
                const [mod] = await Promise.race([
                    Promise.all([import(moduleUrl), loadCss(new URL('maplibre-gl.css', base).href)]),
                    timeout,
                ]);
                return mod.default || mod;
            } catch (err) {
                console.warn('MapLibre could not be loaded', err);
                throw new Error(err && err.message === 'timeout'
                    ? 'Timed out loading the map (offline?).'
                    : 'Could not load the map (offline?).');
            } finally {
                clearTimeout(timer);
            }
        })();
        libPromise = p;
        p.catch(() => { if (libPromise === p) libPromise = null; });
        return p;
    }

    // ---- Helpers -----------------------------------------------------------------------------
    const hexId = (id) => '!' + (Number(id) >>> 0).toString(16).padStart(8, '0');
    const esc = (s) => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
    const shortLabel = (m) => (m.shortName || hexId(m.id).slice(-4)).substring(0, 4);
    const titleOf = (m, isMe) => (m.longName || hexId(m.id)) + (isMe ? ' (you)' : '');
    const hasAltitude = (m) => m.altitude !== null && m.altitude !== undefined;
    const isStale = (m) => !!m.lastHeardMs && Date.now() - m.lastHeardMs > STALE_MS;
    const dataKey = (m) => `${m.latitude},${m.longitude},${m.shortName},${m.longName},${m.lastHeardMs},${m.altitude},${m.positionMs},${m.channel},${m.source},${m.broadcastMs}`;

    // The age of a position on a pin: now, 12m, 3h, 2d. Computed here from the report's time and refreshed each minute, so
    // .NET does not have to sync the map just because time passed.
    function ageShort(ms) {
        if (!ms) return '';
        const s = Math.max(0, Math.round((Date.now() - ms) / 1000));
        if (s < 60) return 'now';
        if (s < 3600) return Math.floor(s / 60) + 'm';
        if (s < 86400) return Math.floor(s / 3600) + 'h';
        return Math.floor(s / 86400) + 'd';
    }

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

    // Closed ring of `steps` points on the ground, `radiusM` from the centre (spherical destination point).
    function circleRing(lat, lng, radiusM, steps) {
        const toRad = Math.PI / 180, d = radiusM / 6371000, la = lat * toRad;
        const ring = [];
        for (let i = 0; i < steps; i++) {
            const th = (i / steps) * 2 * Math.PI;
            const la2 = Math.asin(Math.sin(la) * Math.cos(d) + Math.cos(la) * Math.sin(d) * Math.cos(th));
            const lo2 = lng * toRad + Math.atan2(Math.sin(th) * Math.sin(d) * Math.cos(la), Math.cos(d) - Math.sin(la) * Math.sin(la2));
            ring.push([lo2 / toRad, la2 / toRad]);
        }
        ring.push(ring[0]);
        return ring;
    }

    // KML LatLonBox: the corners [TL, TR, BR, BL] of the north/south/east/west box turned counter-clockwise by
    // `rotation` degrees about its centre. Turned in ground-equal units (longitude scaled by cos(latitude)).
    function groundCorners(o) {
        const clat = (o.south + o.north) / 2, clng = (o.west + o.east) / 2;
        const k = Math.max(0.01, Math.cos(clat * Math.PI / 180));
        const hw = (o.east - o.west) / 2 * k, hh = (o.north - o.south) / 2;
        const th = (o.rotation || 0) * Math.PI / 180, c = Math.cos(th), s = Math.sin(th);
        return [[-hw, hh], [hw, hh], [hw, -hh], [-hw, -hh]].map(([x, y]) => [clng + (x * c - y * s) / k, clat + (x * s + y * c)]);
    }

    // Calls fn([lng, lat]) for every coordinate of a GeoJSON geometry.
    function eachCoord(g, fn) {
        if (!g) return;
        if (g.type === 'GeometryCollection') { (g.geometries || []).forEach(x => eachCoord(x, fn)); return; }
        const walk = (c) => { if (typeof c[0] === 'number') fn(c); else c.forEach(walk); };
        if (g.coordinates) walk(g.coordinates);
    }

    // SNR (dB) -> colour: good green, marginal amber, poor red.
    const snrColor = (snr) => snr >= 5 ? '#2e9d4f' : snr >= 0 ? '#9ac23c' : snr >= -7.5 ? '#e0a100' : '#d64545';

    // A pin is a wrapper (the marker element) holding the node chip and a second line: for other nodes a clock and the age
    // of the position, for us a broadcast icon and the time since we last broadcast our position (hidden until the first
    // broadcast of this visit). The line hangs below the chip, so the chip stays centred on the position.
    function pinElement(isMe) {
        const el = document.createElement('div');
        el.className = 'map-node-pin';
        const chip = document.createElement('div');
        chip.className = 'map-node-chip' + (isMe ? ' map-node-chip-me' : '');
        el.appendChild(chip);
        const age = document.createElement('div');
        age.className = 'map-node-age';
        age.innerHTML = isMe ? '<i class="bi bi-broadcast"></i><span></span>' : '<i class="bi bi-clock"></i><span></span>';
        if (isMe) age.title = 'Last position broadcast';
        el.appendChild(age);
        const count = document.createElement('span'); // how many nodes share this spot, when more than one
        count.className = 'map-node-count';
        count.hidden = true;
        el.appendChild(count);
        return { el, chip, age, count };
    }

    function updateAge(e) {
        if (!e.age) return;
        const t = ageShort(e.isMe ? e.data.broadcastMs : e.data.positionMs);
        e.age.hidden = !t;
        if (t) e.age.lastChild.textContent = t;
    }

    function applyChip(e) {
        const { bg, fg } = nodeColors(e.data.id);
        e.chip.textContent = shortLabel(e.data);
        e.chip.style.background = bg;
        e.chip.style.color = fg;
        e.chip.classList.toggle('map-node-chip-stale', !e.isMe && isStale(e.data));
        updateAge(e);
    }

    // Groups nodes within STACK_M of each other: one pin per spot, showing us if we are there, else the lowest node number (it
    // stays put as packets arrive). Anchors are kept in latitude bands, so a node is compared with those near it only.
    function stackNodes(entries) {
        const stacks = [], bands = new Map();
        for (const e of entries) {
            const at = { lat: e.data.latitude, lng: e.data.longitude };
            const band = Math.floor(at.lat * 111320 / STACK_M);
            let home = null;
            for (let b = band - 1; b <= band + 1 && !home; b++) home = (bands.get(b) || []).find(s => distanceM(s.anchor, at) < STACK_M) || null;
            if (home) { home.members.push(e); continue; }
            const s = { anchor: at, members: [e] };
            stacks.push(s);
            if (bands.has(band)) bands.get(band).push(s); else bands.set(band, [s]);
        }
        for (const s of stacks) {
            s.members.sort((a, b) => (b.isMe - a.isMe) || ((Number(a.data.id) >>> 0) - (Number(b.data.id) >>> 0)));
            s.top = s.members[0];
            s.lng = s.top.data.longitude; s.lat = s.top.data.latitude;
        }
        return stacks;
    }

    // Groups pins closer than CLUSTER_PX at this zoom into bubbles of CLUSTER_MIN or more; the rest stay pins. Our own pin always does.
    function clusterStacks(stacks, zoom) {
        if (zoom > CLUSTER_MAX_ZOOM) return { clusters: [], pins: stacks };
        const world = 512 * 2 ** zoom, cells = new Map(), points = [];
        const cellKey = (cx, cy) => cx + ':' + cy;
        for (const s of stacks) {
            if (s.top.isMe) continue;
            const lat = Math.max(-85, Math.min(85, s.lat)) * Math.PI / 180;
            const p = { s, x: (s.lng + 180) / 360 * world, y: (1 - Math.log(Math.tan(lat) + 1 / Math.cos(lat)) / Math.PI) / 2 * world, done: false };
            p.cx = Math.floor(p.x / CLUSTER_PX); p.cy = Math.floor(p.y / CLUSTER_PX);
            points.push(p);
            const k = cellKey(p.cx, p.cy);
            if (cells.has(k)) cells.get(k).push(p); else cells.set(k, [p]);
        }
        const clusters = [], taken = new Set();
        for (const p of points) {
            if (p.done) continue;
            const near = [];
            for (let cx = p.cx - 1; cx <= p.cx + 1; cx++) for (let cy = p.cy - 1; cy <= p.cy + 1; cy++)
                for (const q of cells.get(cellKey(cx, cy)) || []) if (!q.done && Math.hypot(q.x - p.x, q.y - p.y) <= CLUSTER_PX) near.push(q);
            if (near.length < CLUSTER_MIN) continue;
            for (const q of near) { q.done = true; taken.add(q.s); }
            clusters.push({
                stacks: near.map(q => q.s),
                count: near.reduce((n, q) => n + q.s.members.length, 0),
                lng: near.reduce((n, q) => n + q.s.lng, 0) / near.length,
                lat: near.reduce((n, q) => n + q.s.lat, 0) / near.length,
            });
        }
        return { clusters, pins: stacks.filter(s => !taken.has(s)) };
    }

    // Google's marker clustering colours, which the Android app uses: blue for a few, through green and orange, to red from 300 nodes.
    const clusterColor = (count) => `hsl(${Math.round(((300 - Math.min(count, 300)) / 300) ** 2 * 220)}, 100%, 30%)`;
    const clusterSize = (count) => count >= 200 ? 64 : count >= 50 ? 52 : 40;
    const clusterLabel = (count) => count >= 1000 ? (count / 1000).toFixed(1).replace(/\.0$/, '') + 'k' : String(count);

    // Our own layers carry a draw rank in their id (rm-<rank>-...), so each kind goes in under the ones above it:
    // ground images, then KML, then precision circles, heat and links, all below the DOM markers.
    const RANK_IMAGE = 0, RANK_KML = 1, RANK_PRECISION = 2, RANK_HEAT = 3, RANK_LINKS = 4;
    const PREC_SRC = 'rm-prec', HEAT_SRC = 'rm-heat', LINKS_SRC = 'rm-links';

    // ---- Map module ----------------------------------------------------------------------------
    function createMapModule(maplibregl, mapElement, options) {
        const lightStyle = options.styleUrl || options.darkStyleUrl;
        if (!lightStyle) throw new Error('No map style is configured.');
        const darkQuery = window.matchMedia('(prefers-color-scheme: dark)');
        // The map follows the system light/dark setting until the user picks one with the toolbar button (kept on this device).
        const THEME_KEY = 'map_theme';
        let themeOverride = null;
        try { const t = localStorage.getItem(THEME_KEY); themeOverride = t === 'light' || t === 'dark' ? t : null; } catch { /* no storage */ }
        const isDark = () => themeOverride ? themeOverride === 'dark' : darkQuery.matches;
        const styleFor = () => (isDark() && options.darkStyleUrl) || lightStyle;

        // The operator's default view (.NET passes it only while this browser never moved the map): the map starts there and
        // does not fit itself to the nodes until the user moves it.
        const sv = options.startView && Number.isFinite(options.startView.latitude) && Number.isFinite(options.startView.longitude) ? options.startView : null;
        let defaultActive = !!sv;
        const map = new maplibregl.Map({
            container: mapElement,
            style: styleFor(),
            center: sv ? [sv.longitude, sv.latitude] : [0, 20],
            zoom: sv && Number.isFinite(sv.zoom) ? sv.zoom : sv ? 10 : 1.5,
            maxPitch: 60,                          // tilt by two-finger drag, but no terrain
            attributionControl: { compact: true }, // OpenFreeMap / OpenStreetMap require attribution
            dragRotate: true,
            touchPitch: true,
        });
        // The compass turns the map back to north; rotating is by right-drag or two fingers.
        map.addControl(new maplibregl.NavigationControl({ showCompass: true, showZoom: true, visualizePitch: true }), 'top-right');
        const popup = new maplibregl.Popup({ closeButton: false, closeOnClick: false, maxWidth: '300px', focusAfterOpen: false }); // our own close button lives in the content (see framed)
        map.on('error', (e) => console.debug('Map', e && e.error && e.error.message)); // missing tiles when offline are not news

        let disposed = false;
        let styleReady = false;            // custom sources and layers can only be added to a loaded style
        // Node store: key (node id, or ME_KEY for my node) -> entry { data, isMe, key, marker, el }
        const nodes = new Map();
        let openKey = null;                // node whose popup is open
        let callbacks = null;              // .NET (MeshMapInterop) for "Node details"
        let interacted = false;            // user moved the map: never auto-refit over their view
        let fitPending = false;            // a fit was requested while the container had no size
        let autoFitted = false;            // first automatic fit done

        // Node-data overlays. src* = what .NET last sent (kept to redraw after a style switch), sig = last-sent JSON
        // per section, drawnSig = what is on the current style, so unchanged sections are not rebuilt.
        const ov = { precision: [], links: [], heat: [], waypoints: [], waypointMarkers: [], sig: {}, drawnSig: {} };
        // KML layers: id -> { id, name, geo, overlays, visible, drawn, layerIds, sourceIds, source }
        const layers = new Map();
        const kmlBySource = new Map();     // GeoJSON source id -> layer record (for clicks)

        // User intent comes from real input events, so programmatic moves never count as interaction.
        const markInteracted = () => { interacted = true; };
        // The user moved the map (drag, zoom, rotate, "Me", zoom to a layer): the default view stops applying, here and, once
        // .NET has saved it, on every later load. Only user-caused map events count (they carry the browser's event).
        let movedReported = false;
        const reportMoved = () => {
            interacted = true;
            defaultActive = false;
            if (movedReported || !callbacks) return;
            movedReported = true;
            callbacks.invokeMethodAsync('OnUserMoved').catch(() => { movedReported = false; });
        };
        const onUserMove = (ev) => { if (ev && ev.originalEvent) reportMoved(); };
        map.on('movestart', onUserMove);
        map.on('dragstart', onUserMove);
        map.on('zoomstart', onUserMove);
        mapElement.addEventListener('pointerdown', markInteracted, { passive: true });
        mapElement.addEventListener('wheel', markInteracted, { passive: true });

        const isVisible = () => mapElement.offsetWidth > 0 && mapElement.offsetHeight > 0;
        const positionOf = (e) => ({ lat: e.data.latitude, lng: e.data.longitude });
        const lngLatOf = (e) => [e.data.longitude, e.data.latitude];
        const meEntry = () => nodes.get(ME_KEY) || null;
        const fitPadding = () => Math.max(0, Math.min(FIT_PADDING, Math.floor(Math.min(mapElement.clientWidth, mapElement.clientHeight) / 4)));

        // ---- Layer plumbing -----------------------------------------------------------------------
        // Inserts a layer below the first of ours that has a higher rank (all of ours sit above the base map).
        function addOwnLayer(spec, rank) {
            let before;
            for (const l of map.getStyle().layers) {
                const m = /^rm-(\d)-/.exec(l.id);
                if (m && Number(m[1]) > rank) { before = l.id; break; }
            }
            map.addLayer(spec, before);
        }
        function dropFromMap(layerIds, sourceIds) {
            for (const id of layerIds || []) if (map.getLayer(id)) map.removeLayer(id);
            for (const id of sourceIds || []) if (map.getSource(id)) map.removeSource(id);
        }
        const emptyOr = (features) => ({ type: 'FeatureCollection', features });

        // ---- Popup ----------------------------------------------------------------------------------
        popup.on('close', () => { openKey = null; });
        function closeInfo() { openKey = null; popup.remove(); }
        // Popup body: the content plus a close button (the built-in one is off so it matches the app).
        function framed(content) {
            const wrap = document.createElement('div');
            wrap.className = 'map-info-frame';
            if (typeof content === 'string') wrap.innerHTML = content; else wrap.appendChild(content);
            const close = document.createElement('button');
            close.type = 'button';
            close.className = 'map-info-close';
            close.setAttribute('aria-label', 'Close');
            close.innerHTML = '<i class="bi bi-x-lg"></i>';
            close.addEventListener('click', (ev) => { ev.stopPropagation(); closeInfo(); });
            wrap.prepend(close);
            // Clicks inside the popup must not reach the map (a click on the map closes the popup, a double click zooms).
            for (const t of ['click', 'dblclick']) wrap.addEventListener(t, (ev) => ev.stopPropagation());
            return wrap;
        }
        function showPopup(lngLat, content, offset) {
            popup.setOffset(offset);
            popup.setLngLat(lngLat).setDOMContent(framed(content));
            if (!popup.isOpen()) popup.addTo(map);
        }

        function button(icon, text, onClick) {
            const b = document.createElement('button');
            b.type = 'button';
            b.className = 'btn btn-sm btn-outline-secondary';
            b.innerHTML = `<i class="bi ${icon}"></i> ${esc(text)}`;
            b.addEventListener('click', (ev) => { ev.stopPropagation(); onClick(); });
            return b;
        }

        // Info content (built on open so "last heard"/distance are current)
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
            const channel = m.source ? `<br/>${esc(m.source)}` : m.channel ? `<br/>Channel: ${esc(m.channel)}` : '';
            const position = e.isMe
                ? `<br/>Last broadcast: ${m.broadcastMs ? esc(ago(m.broadcastMs)) : 'not yet'}`
                : m.positionMs ? `<br/>Position: ${esc(ago(m.positionMs))}` : '';
            div.innerHTML = `<strong>${esc(titleOf(m, e.isMe))}</strong><br/>`
                + `<code>${esc(hexId(m.id))}</code><br/>`
                + `${m.latitude.toFixed(5)}, ${m.longitude.toFixed(5)}${extra}${channel}${position}<br/>`
                + `Last heard: ${esc(ago(m.lastHeardMs))}`;
            const actions = document.createElement('div');
            actions.className = 'map-info-actions';
            // Opens a DM with the node (.NET: MeshMapInterop.OnMessageNode): in the chat docked on the map, else in
            // Conversations. Needs the node's public key, as the Nodes page does.
            if (callbacks && !e.isMe) {
                const msg = button('bi-chat-left-text', 'Message', () => {
                    closeInfo();
                    callbacks.invokeMethodAsync('OnMessageNode', m.id).catch(err => console.warn('Could not open the conversation', err));
                });
                if (!m.canMessage) { msg.disabled = true; msg.title = "Needs this node's public key (waiting for its NodeInfo)"; }
                actions.appendChild(msg);
            }
            // Opens the node on the Nodes page (.NET: MeshMapInterop.OnOpenNode).
            if (callbacks) actions.appendChild(button('bi-person-vcard', 'Node details', () => {
                closeInfo();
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
            const channel = w.channel ? `<br><small>Channel: ${esc(w.channel)}</small>` : '';
            div.innerHTML = `<b>${esc(w.icon || '📍')} ${esc(w.name || 'Waypoint')}</b>${w.description ? '<br>' + esc(w.description) : ''}${by}${channel}${exp}`;
            if (callbacks && w.editable) {
                const actions = document.createElement('div');
                actions.className = 'map-info-actions';
                actions.appendChild(button('bi-pencil', 'Edit', () => {
                    closeInfo();
                    callbacks.invokeMethodAsync('OnEditWaypoint', w.id).catch(err => console.warn('Could not open the waypoint editor', err));
                }));
                div.appendChild(actions);
            }
            return div;
        }

        const MARKER_OFFSET = [0, -16]; // above the chip, not over it
        function openInfo(key) {
            const e = nodes.get(key);
            if (!e) return;
            openKey = key;
            showPopup(lngLatOf(e), infoContent(e), MARKER_OFFSET);
        }

        // ---- Node markers --------------------------------------------------------------------------
        function create(e) {
            const m = e.data;
            const pin = pinElement(e.isMe);
            e.el = pin.el; e.chip = pin.chip; e.age = pin.age; e.count = pin.count;
            applyChip(e);
            e.el.title = titleOf(m, e.isMe);
            if (e.isMe) e.el.style.zIndex = '1000'; // my pin on top
            e.el.addEventListener('click', (ev) => { ev.stopPropagation(); if (e.stack && e.stack.length > 1) openStack(e.stack); else openInfo(e.isMe ? ME_KEY : m.id); });
            e.marker = new maplibregl.Marker({ element: e.el, anchor: 'center' }).setLngLat(lngLatOf(e)); // arrange() puts it on the map
            e.shown = false;
            arrangeSoon();
        }

        function update(e) {
            e.marker.setLngLat(lngLatOf(e));
            applyChip(e);
            arrangeSoon();
        }

        // ---- Crowded pins --------------------------------------------------------------------------
        // Which pins show, which carry a count and which make way for a bubble. Worked out again when the nodes change and at
        // each whole zoom level, once per batch of changes.
        let clusterMarkers = [], clusterSig = '', arrangedZoom = null, arranging = false;
        function arrangeSoon() {
            if (arranging) return;
            arranging = true;
            queueMicrotask(() => { arranging = false; if (!disposed) arrange(); });
        }
        function arrange() {
            arrangedZoom = Math.floor(map.getZoom());
            const { clusters, pins } = clusterStacks(stackNodes(nodes.values()), arrangedZoom);
            const tops = new Map(pins.map(s => [s.top, s.members]));
            nodes.forEach(e => {
                const members = tops.get(e) || null, count = members ? members.length : 0;
                e.stack = members;
                if (!!members !== e.shown) { e.shown = !!members; if (members) e.marker.addTo(map); else e.marker.remove(); }
                e.count.hidden = count < 2;
                e.count.textContent = count > 999 ? '999+' : String(count);
                e.el.title = count > 1 ? `${count} nodes at this location` : titleOf(e.data, e.isMe);
            });
            const sig = clusters.map(c => `${c.lng},${c.lat},${c.count}`).join(';');
            if (sig === clusterSig) { clusters.forEach((c, i) => { clusterMarkers[i].cluster = c; }); return; }
            clusterSig = sig;
            clusterMarkers.forEach(m => m.marker.remove());
            clusterMarkers = clusters.map(c => {
                const el = document.createElement('div'), size = clusterSize(c.count), item = { cluster: c };
                el.className = 'map-node-cluster';
                el.style.width = el.style.height = size + 'px';
                el.style.background = clusterColor(c.count);
                el.style.zIndex = '15';
                el.textContent = clusterLabel(c.count);
                el.title = `${c.count} nodes here. Tap to zoom in`;
                el.addEventListener('click', (ev) => { ev.stopPropagation(); zoomToCluster(item.cluster); });
                item.marker = new maplibregl.Marker({ element: el, anchor: 'center' }).setLngLat([c.lng, c.lat]).addTo(map);
                return item;
            });
        }
        map.on('zoom', () => { if (Math.floor(map.getZoom()) !== arrangedZoom) arrangeSoon(); });

        // Fits the bubble's nodes, and always at least one level closer, so a tap always gets somewhere.
        function zoomToCluster(c) {
            closeInfo();
            reportMoved();
            const bounds = new maplibregl.LngLatBounds();
            c.stacks.forEach(s => bounds.extend([s.lng, s.lat]));
            const fit = map.cameraForBounds(bounds, { padding: fitPadding(), maxZoom: CLUSTER_MAX_ZOOM + 1 });
            map.easeTo({ center: fit ? fit.center : [c.lng, c.lat], zoom: Math.min(CLUSTER_MAX_ZOOM + 1, Math.max(fit ? fit.zoom : 0, Math.floor(map.getZoom()) + 1)) });
        }

        // The nodes sharing one spot: no zoom separates them, so they are listed. A tap on one opens its details.
        function openStack(members) {
            const div = document.createElement('div');
            div.className = 'map-info map-stack';
            div.innerHTML = `<strong>Nodes at this location (${members.length})</strong>`;
            const list = document.createElement('div');
            list.className = 'map-stack-list';
            for (const e of members) {
                const row = document.createElement('button');
                row.type = 'button';
                row.className = 'map-stack-row';
                const { bg, fg } = nodeColors(e.data.id);
                const chip = document.createElement('span');
                chip.className = 'map-stack-chip';
                chip.style.background = bg; chip.style.color = fg;
                chip.textContent = shortLabel(e.data);
                const name = document.createElement('span');
                name.className = 'map-stack-name';
                name.textContent = titleOf(e.data, e.isMe);
                row.append(chip, name);
                row.addEventListener('click', (ev) => { ev.stopPropagation(); openInfo(e.isMe ? ME_KEY : e.data.id); });
                list.appendChild(row);
            }
            div.appendChild(list);
            openKey = null;
            showPopup(lngLatOf(members[0]), div, MARKER_OFFSET);
        }

        // Ages on the pins move on by themselves: refreshed each minute, no sync from .NET.
        const ageTimer = setInterval(() => nodes.forEach(updateAge), 60000);

        // ---- Fitting -------------------------------------------------------------------------------
        function fitAll2d() {
            const all = [...nodes.values()];
            if (all.length === 0) return false;
            if (!isVisible()) { fitPending = true; return true; } // fitting a 0x0 map gives a bogus zoom
            fitPending = false;
            if (all.length === 1) {
                map.jumpTo({ center: lngLatOf(all[0]), zoom: SINGLE_NODE_ZOOM });
            } else {
                const bounds = new maplibregl.LngLatBounds();
                all.forEach(e => bounds.extend(lngLatOf(e)));
                map.fitBounds(bounds, { padding: fitPadding(), maxZoom: 17, animate: false });
            }
            return true;
        }

        // The map's box changes when the chat is docked beside it or taken away.
        const resizeObserver = new ResizeObserver(() => {
            if (!isVisible()) return;
            map.resize();
            if (fitPending) fitAll2d();
        });
        resizeObserver.observe(mapElement);

        // ---- Store updates --------------------------------------------------------------------------
        function upsert(key, data, isMe) {
            let e = nodes.get(key);
            if (!e) {
                e = { data, isMe, key: dataKey(data) };
                nodes.set(key, e);
                create(e);
                return;
            }
            const k = dataKey(data);
            if (e.key === k) return; // unchanged
            e.data = data;
            e.key = k;
            update(e);
            if (openKey === key) openInfo(key);
        }

        function remove(key) {
            const e = nodes.get(key);
            if (!e) return;
            e.marker.remove();
            nodes.delete(key);
            arrangeSoon();
            if (openKey === key) closeInfo();
        }

        // ---- KML layers ---------------------------------------------------------------------------
        // A parsed layer kept in IndexedDB (layerStore.js): read here, so its GeoJSON never passes through .NET.
        const layerVisible = new Map(), layersLoading = new Set();
        async function loadCachedLayer(l) {
            if (layersLoading.has(l.id)) return;
            layersLoading.add(l.id);
            try {
                const e = await window.relayMessenger.layerStore.getCached(l.id);
                if (disposed || !e || layers.has(l.id)) return;
                const layer = createLayer({ ...l, geoJson: e.layer?.geoJson, overlays: e.layer?.overlays || [] });
                if (layer) setLayerVisible(layer, !!layerVisible.get(l.id));
            } catch (err) {
                console.warn('Cached layer could not be read', l.name, err);
            } finally {
                layersLoading.delete(l.id);
            }
        }

        function createLayer(l) {
            let geo = null;
            try { if (l.geoJson) geo = JSON.parse(l.geoJson); } catch (e) { console.warn('Bad layer GeoJSON', l.name, e); }
            const layer = {
                id: l.id, name: l.name, geo,
                overlays: (l.overlays || []).filter(o => o && o.imageUrl),
                visible: false, drawn: false, layerIds: [], sourceIds: [], source: 'rm-kml-' + l.id,
            };
            layers.set(l.id, layer);
            return layer;
        }

        // Same look as the old google.maps.Data styling, read per feature from its properties.
        function drawLayer(layer) {
            if (!styleReady || disposed) return;
            dropFromMap(layer.layerIds, layer.sourceIds);
            layer.layerIds = []; layer.sourceIds = []; layer.drawn = false;
            kmlBySource.delete(layer.source);
            const vis = layer.visible ? 'visible' : 'none';
            // Ground overlays: an image over the rotated box (MapLibre image sources take four corners).
            layer.overlays.forEach((o, i) => {
                const src = `rm-img-${layer.id}-${i}`, id = `rm-${RANK_IMAGE}-img-${layer.id}-${i}`;
                map.addSource(src, { type: 'image', url: o.imageUrl, coordinates: groundCorners(o) });
                addOwnLayer({ id, type: 'raster', source: src, layout: { visibility: vis }, paint: { 'raster-opacity': o.opacity ?? 1, 'raster-fade-duration': 0 } }, RANK_IMAGE);
                layer.sourceIds.push(src); layer.layerIds.push(id);
            });
            if (layer.geo) {
                const isPoly = ['==', ['geometry-type'], 'Polygon'];
                const pr = (k) => ['get', k];
                map.addSource(layer.source, { type: 'geojson', data: layer.geo });
                layer.sourceIds.push(layer.source);
                kmlBySource.set(layer.source, layer);
                const base = `rm-${RANK_KML}-kml-${layer.id}`;
                const specs = [
                    { id: base + '-fill', type: 'fill', filter: isPoly, paint: {
                        'fill-color': ['coalesce', pr('fill'), '#3388ff'],
                        'fill-opacity': ['case', ['to-boolean', pr('noFill')], 0, ['coalesce', pr('fillOpacity'), 0.3]],
                    } },
                    { id: base + '-line', type: 'line', filter: ['in', ['geometry-type'], ['literal', ['Polygon', 'LineString']]], paint: {
                        'line-color': ['coalesce', pr('stroke'), '#3388ff'],
                        'line-opacity': ['case', ['to-boolean', pr('noOutline')], 0, ['coalesce', pr('strokeOpacity'), 1]],
                        'line-width': ['coalesce', pr('strokeWidth'), 2],
                    } },
                    { id: base + '-circle', type: 'circle', filter: ['==', ['geometry-type'], 'Point'], paint: {
                        'circle-radius': 6,
                        'circle-color': ['coalesce', pr('iconColor'), '#e8710a'],
                        'circle-opacity': 1,
                        'circle-stroke-color': '#fff',
                        'circle-stroke-width': 2,
                    } },
                ];
                for (const s of specs) {
                    addOwnLayer({ ...s, source: layer.source, layout: { visibility: vis } }, RANK_KML);
                    layer.layerIds.push(s.id);
                }
            }
            layer.drawn = true;
        }

        function setLayerVisible(layer, visible) {
            layer.visible = visible;
            if (!styleReady) return; // drawn after the style loads
            if (visible && !layer.drawn) { drawLayer(layer); return; } // hidden layers are not built until first shown
            for (const id of layer.layerIds) if (map.getLayer(id)) map.setLayoutProperty(id, 'visibility', visible ? 'visible' : 'none');
        }

        function removeLayer(layer) {
            if (styleReady) dropFromMap(layer.layerIds, layer.sourceIds);
            kmlBySource.delete(layer.source);
            layers.delete(layer.id);
        }

        // ---- Mesh overlays (precision circles, links, heat) ------------------------------------------
        function drawPrecision() {
            dropFromMap([`rm-${RANK_PRECISION}-prec-fill`, `rm-${RANK_PRECISION}-prec-line`], [PREC_SRC]);
            if (!ov.precision.length) return;
            // 64-point ground circles; z puts the smaller circles above the bigger ones.
            const features = ov.precision.map(p => ({
                type: 'Feature',
                properties: { color: nodeColors(p.nodeId).bg, z: 1e7 - Math.round(p.radiusMeters) },
                geometry: { type: 'Polygon', coordinates: [circleRing(p.latitude, p.longitude, p.radiusMeters, 64)] },
            }));
            map.addSource(PREC_SRC, { type: 'geojson', data: emptyOr(features) });
            addOwnLayer({ id: `rm-${RANK_PRECISION}-prec-fill`, type: 'fill', source: PREC_SRC, layout: { 'fill-sort-key': ['get', 'z'] },
                paint: { 'fill-color': ['get', 'color'], 'fill-opacity': 0.2 } }, RANK_PRECISION);
            addOwnLayer({ id: `rm-${RANK_PRECISION}-prec-line`, type: 'line', source: PREC_SRC, layout: { 'line-sort-key': ['get', 'z'] },
                paint: { 'line-color': ['get', 'color'], 'line-opacity': 0.6, 'line-width': 1 } }, RANK_PRECISION);
        }

        function drawLinks() {
            dropFromMap([`rm-${RANK_LINKS}-links`], [LINKS_SRC]);
            if (!ov.links.length) return;
            const features = ov.links.map(l => ({
                type: 'Feature',
                properties: { color: snrColor(l.snr), from: l.fromName, to: l.toName, snr: Number(l.snr) },
                geometry: { type: 'LineString', coordinates: [[l.fromLongitude, l.fromLatitude], [l.toLongitude, l.toLatitude]] },
            }));
            map.addSource(LINKS_SRC, { type: 'geojson', data: emptyOr(features) });
            addOwnLayer({ id: `rm-${RANK_LINKS}-links`, type: 'line', source: LINKS_SRC, layout: { 'line-cap': 'round' },
                paint: { 'line-color': ['get', 'color'], 'line-opacity': 0.85, 'line-width': 3 } }, RANK_LINKS);
        }

        // MapLibre's own heatmap layer: each point weighs 0.15..1, the ramp matches the old canvas heat.
        function drawHeat() {
            dropFromMap([`rm-${RANK_HEAT}-heat`], [HEAT_SRC]);
            if (!ov.heat.length) return;
            const features = ov.heat.map(p => ({
                type: 'Feature',
                properties: { w: Math.max(0.15, Math.min(1, Number(p.weight) || 0)) },
                geometry: { type: 'Point', coordinates: [p.longitude, p.latitude] },
            }));
            map.addSource(HEAT_SRC, { type: 'geojson', data: emptyOr(features) });
            addOwnLayer({ id: `rm-${RANK_HEAT}-heat`, type: 'heatmap', source: HEAT_SRC, paint: {
                'heatmap-weight': ['get', 'w'],
                'heatmap-intensity': 1,
                'heatmap-radius': 36,
                'heatmap-opacity': 0.85,
                'heatmap-color': ['interpolate', ['linear'], ['heatmap-density'],
                    0, 'rgba(0,0,255,0)', 0.2, 'rgb(0,0,255)', 0.4, 'rgb(0,255,255)', 0.6, 'rgb(0,255,0)', 0.8, 'rgb(255,255,0)', 1, 'rgb(255,0,0)'],
            } }, RANK_HEAT);
        }

        const SECTIONS = { precision: drawPrecision, links: drawLinks, heat: drawHeat };
        function drawStyleSections() {
            if (!styleReady || disposed) return;
            for (const [name, draw] of Object.entries(SECTIONS)) {
                if (ov.sig[name] !== undefined && ov.sig[name] !== ov.drawnSig[name]) { draw(); ov.drawnSig[name] = ov.sig[name]; }
            }
        }

        function drawWaypoints() {
            ov.waypointMarkers.forEach(m => m.remove());
            ov.waypointMarkers = ov.waypoints.map(w => {
                const el = document.createElement('div');
                el.className = 'map-waypoint';
                el.textContent = w.icon || '📍';
                el.title = w.name || 'Waypoint';
                el.style.zIndex = '20';
                el.addEventListener('click', (ev) => {
                    ev.stopPropagation();
                    openKey = null;
                    showPopup([w.longitude, w.latitude], waypointContent(w), MARKER_OFFSET);
                });
                return new maplibregl.Marker({ element: el, anchor: 'center' }).setLngLat([w.longitude, w.latitude]).addTo(map);
            });
        }

        // ---- Style loading (first load and light/dark switch) ----------------------------------------
        // A new style has none of our sources and layers: rebuild all of them from the data kept above.
        map.on('style.load', () => {
            if (disposed) return;
            styleReady = true;
            ov.drawnSig = {};
            kmlBySource.clear();
            for (const layer of layers.values()) {
                layer.drawn = false; layer.layerIds = []; layer.sourceIds = [];
                if (layer.visible) drawLayer(layer);
            }
            drawStyleSections();
        });
        function reloadStyle() {
            styleReady = false;
            map.setStyle(styleFor(), { diff: false }); // diffing would try to keep our sources; start clean instead
        }
        // The system switched light/dark: follow it (unless overridden) and tell .NET, so the toolbar button's label follows.
        const onSchemeChange = () => {
            if (themeOverride) return;
            reloadStyle();
            if (callbacks) callbacks.invokeMethodAsync('OnThemeChanged', isDark()).catch(() => { });
        };
        darkQuery.addEventListener('change', onSchemeChange);
        // A style that failed to load (offline) is asked for again when the network comes back.
        const onOnline = () => { if (!styleReady) reloadStyle(); };
        window.addEventListener('online', onOnline);

        // ---- Clicks on KML features and links ---------------------------------------------------------
        function interactiveLayerIds() {
            const ids = [];
            for (const l of layers.values()) if (l.visible && l.drawn && l.geo) ids.push(...l.layerIds.filter(id => map.getLayer(id) && !id.includes('-img-')));
            if (map.getLayer(`rm-${RANK_LINKS}-links`)) ids.push(`rm-${RANK_LINKS}-links`);
            return ids;
        }
        map.on('click', (ev) => {
            const ids = styleReady ? interactiveLayerIds() : [];
            if (ids.length) {
                const r = 5, p = ev.point; // a few pixels of slack for thin lines and small dots
                const hits = map.queryRenderedFeatures([[p.x - r, p.y - r], [p.x + r, p.y + r]], { layers: ids });
                for (const f of hits) {
                    const props = f.properties || {};
                    if (f.source === LINKS_SRC) {
                        openKey = null;
                        showPopup(ev.lngLat, `<div class="map-info"><b>${esc(props.from)}</b> → <b>${esc(props.to)}</b><br>SNR ${Number(props.snr).toFixed(1)} dB</div>`, [0, 0]);
                        return;
                    }
                    const layer = kmlBySource.get(f.source);
                    if (!layer || (!props.name && !props.description)) continue;
                    openKey = null;
                    showPopup(ev.lngLat, `<div class="map-info"><b>${esc(props.name || layer.name)}</b>${props.description ? '<br>' + esc(props.description) : ''}<br><small>${esc(layer.name)}</small></div>`, [0, -6]);
                    return;
                }
            }
            closeInfo();
        });

        // ---- Long press (touch) or right-click (mouse) on the map: make a waypoint there ---------------
        // (.NET: MeshMapInterop.OnMapLongPress opens the waypoint editor.)
        const LONG_PRESS_MS = 550, PRESS_SLOP_PX = 10;
        let press = null, pressHandledUntil = 0;
        const cancelPress = () => { if (press) { clearTimeout(press.timer); press = null; } };
        const onMapChrome = (t) => !!(t && t.closest && t.closest('.maplibregl-marker, .map-waypoint, .maplibregl-popup-content, .maplibregl-ctrl, button, a'));
        function requestWaypoint(lngLat) {
            // Android fires both our timer and a contextmenu for one press: only the first counts.
            if (Date.now() < pressHandledUntil) return;
            pressHandledUntil = Date.now() + 1000;
            if (!callbacks || !lngLat) return;
            closeInfo();
            callbacks.invokeMethodAsync('OnMapLongPress', lngLat.lat, lngLat.lng).catch(err => console.warn('Could not open the waypoint editor', err));
        }
        // Some browsers (iOS Safari) still send a click when a long press ends. The editor has opened under the finger
        // by then, so that click would land on its backdrop and close it: swallow the click that ends the press.
        let swallowNextClick = false, swallowClickUntil = 0;
        const onPressDown = (ev) => {
            cancelPress();
            // Mouse users right-click instead; a second finger is a pinch, not a press.
            if (ev.pointerType === 'mouse' || !ev.isPrimary || onMapChrome(ev.target)) return;
            const rect = mapElement.getBoundingClientRect();
            const point = [ev.clientX - rect.left, ev.clientY - rect.top];
            press = {
                x: ev.clientX, y: ev.clientY,
                timer: setTimeout(() => {
                    press = null;
                    swallowNextClick = true;
                    if (navigator.vibrate) { try { navigator.vibrate(15); } catch { /* not allowed */ } }
                    requestWaypoint(map.unproject(point));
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
        map.on('contextmenu', (ev) => {
            const oe = ev.originalEvent;
            if (oe && onMapChrome(oe.target)) return;
            const fromPress = !!press;
            cancelPress();
            if (fromPress) swallowNextClick = true; // the press opened the editor: its closing click must not dismiss it
            if (fromPress || !oe || oe.pointerType !== 'touch') requestWaypoint(ev.lngLat);
        });

        // Read-only snapshot for the regression run (headless Chromium cannot look into a WebGL canvas).
        window.relayMessenger.meshMap.inspect = () => {
            const st = map.isStyleLoaded() ? map.getStyle() : null;
            const c = map.getCenter();
            return {
                styleReady, zoom: map.getZoom(), center: [c.lng, c.lat], width: map.getContainer().clientWidth, height: map.getContainer().clientHeight,
                layers: st ? st.layers.map(l => l.id) : [], sources: st ? Object.keys(st.sources) : [],
                background: st ? (st.layers.find(l => l.type === 'background')?.paint || {})['background-color'] ?? null : null,
                popupOpen: popup.isOpen(), defaultViewActive: defaultActive,
                clusters: clusterMarkers.map(m => m.cluster.count),
            };
        };

        const api = {
            setCallbacks: function (ref) { callbacks = ref; },

            // list: [{ id, shortName, longName, latitude, longitude, altitude, lastHeardMs, canMessage, positionMs, channel }] (excluding me)
            // refit: the shown set changed by the user's choice (channels), so fit again unless they moved the map.
            syncMarkers: function (list, refit) {
                const seen = new Set();
                for (const m of list || []) {
                    if (!m || !m.id || (!m.latitude && !m.longitude)) continue;
                    seen.add(m.id);
                    upsert(m.id, m, false);
                }
                for (const key of [...nodes.keys()]) {
                    if (key !== ME_KEY && !seen.has(key)) remove(key);
                }
                if (refit && !interacted && !defaultActive) autoFitted = false;
                if (!autoFitted && !interacted && !defaultActive && nodes.size > 0) autoFitted = fitAll2d();
            },

            // me: same shape as a marker, or null to remove
            setMe: function (m) {
                if (!m) remove(ME_KEY); else upsert(ME_KEY, m, true);
            },

            // The tab became visible: size the map, run any deferred fit and refresh time-based ("stale") styling.
            refresh: function () {
                if (isVisible()) map.resize();
                nodes.forEach(e => applyChip(e));
                if (fitPending || (!interacted && !autoFitted && !defaultActive)) autoFitted = fitAll2d() || autoFitted;
            },

            fitAll: function () {
                interacted = false;
                fitAll2d();
            },

            focusNode: function (id) {
                const me = meEntry();
                const e = nodes.get(id) || (me && me.data.id === id ? me : null);
                if (!e) return;
                reportMoved(); // the user asked for this view; keep it
                fitPending = false;
                map.easeTo({ center: lngLatOf(e), zoom: Math.max(map.getZoom(), FOCUS_ZOOM) });
                openInfo(e.isMe ? ME_KEY : id);
            },

            // Node-data overlays: precision circles, neighbour links, waypoints and a heatmap. .NET sends only
            // what is switched on; each section is rebuilt only when it changed.
            setOverlays: function (o) {
                o = o || {};
                const sig = (v) => JSON.stringify(v || []);
                const s = { precision: sig(o.precision), links: sig(o.links), waypoints: sig(o.waypoints), heat: sig(o.heat) };
                if (s.precision !== ov.sig.precision) ov.precision = o.precision || [];
                if (s.links !== ov.sig.links) ov.links = o.links || [];
                if (s.heat !== ov.sig.heat) ov.heat = o.heat || [];
                if (s.waypoints !== ov.sig.waypoints) { ov.waypoints = o.waypoints || []; drawWaypoints(); }
                ov.sig = { ...s };
                drawStyleSections(); // before the style is ready this waits for style.load
            },

            // KML/KMZ layers (already converted to GeoJSON by .NET). One GeoJSON source per layer so a
            // layer can be hidden or removed on its own. geoJson is null when the layer is already here.
            syncLayers: function (list) {
                const keep = new Set((list || []).map(l => l.id));
                for (const layer of [...layers.values()]) {
                    if (!keep.has(layer.id)) removeLayer(layer);
                }
                for (const l of list || []) {
                    layerVisible.set(l.id, l.visible);
                    let layer = layers.get(l.id);
                    if (!layer && l.cached) { loadCachedLayer(l); continue; }
                    if (!layer && (l.geoJson || (l.overlays && l.overlays.length))) layer = createLayer(l);
                    if (layer) setLayerVisible(layer, !!l.visible);
                }
            },

            // 'dark' or 'light': what the map shows now.
            getTheme: function () { return isDark() ? 'dark' : 'light'; },
            // Flips light/dark and returns the new theme. Choosing what the system already uses clears the override again.
            toggleTheme: function () {
                const dark = !isDark();
                themeOverride = dark === darkQuery.matches ? null : (dark ? 'dark' : 'light');
                try { if (themeOverride) localStorage.setItem(THEME_KEY, themeOverride); else localStorage.removeItem(THEME_KEY); } catch { /* no storage */ }
                reloadStyle();
                return dark ? 'dark' : 'light';
            },

            fitLayer: function (id) {
                const layer = layers.get(id);
                if (!layer) return;
                const bounds = new maplibregl.LngLatBounds();
                let any = false;
                const add = (c) => { bounds.extend(c); any = true; };
                if (layer.geo) {
                    const feats = layer.geo.type === 'FeatureCollection' ? layer.geo.features || [] : [layer.geo];
                    for (const f of feats) eachCoord(f.type === 'Feature' ? f.geometry : f, add);
                }
                for (const o of layer.overlays) groundCorners(o).forEach(add);
                if (!any) return;
                reportMoved();
                map.fitBounds(bounds, { padding: fitPadding(), maxZoom: 17 });
            },

            setCenter: function (lat, lng) { reportMoved(); map.easeTo({ center: [lng, lat] }); },
            setZoom: function (zoom) { reportMoved(); map.setZoom(zoom); },

            dispose: function () {
                if (disposed) return;
                disposed = true;
                clearInterval(ageTimer);
                resizeObserver.disconnect();
                cancelPress();
                mapElement.removeEventListener('pointerdown', onPressDown);
                mapElement.removeEventListener('pointermove', onPressMove);
                mapElement.removeEventListener('pointercancel', cancelPress);
                window.removeEventListener('pointerup', onPressUp, { capture: true });
                window.removeEventListener('click', onClickCapture, true);
                mapElement.removeEventListener('contextmenu', onContextMenu);
                mapElement.removeEventListener('pointerdown', markInteracted);
                mapElement.removeEventListener('wheel', markInteracted);
                darkQuery.removeEventListener('change', onSchemeChange);
                window.removeEventListener('online', onOnline);
                closeInfo();
                [...nodes.keys()].forEach(remove);
                clusterMarkers.forEach(m => m.marker.remove()); clusterMarkers = [];
                ov.waypointMarkers.forEach(m => m.remove()); ov.waypointMarkers = [];
                layers.clear(); kmlBySource.clear();
                map.remove(); // drops the sources, layers and every listener of the map itself
            },
        };
        return api;
    }

    window.relayMessenger.meshMap = {
        // Resolves with the map module as soon as the map object exists (not when tiles or the style have loaded,
        // so markers show offline). Returns the plain object: Blazor wraps it as an IJSObjectReference because the
        // .NET call expects one (wrapping it here too would hand .NET a reference to the wrapper).
        // options: { styleUrl, darkStyleUrl, startView: { latitude, longitude, zoom } | null }
        initSafe: async function (options) {
            const maplibregl = await loadLib();
            const mapElement = document.getElementById('map');
            if (!mapElement) throw new Error('Map element not found.');
            return createMapModule(maplibregl, mapElement, options || {});
        },
    };
})();
