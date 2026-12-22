// Small map in a node's details (.NET side: Interops/MiniMapInterop.cs, Shared/NodeMiniMap.razor).
//
// One MapLibre map per instance, showing a single node: its chip (coloured like the main map, see meshMap.js) and,
// when the position is approximate, the circle it could be in. Not touchable: no pan, rotate, scroll or touch zoom
// and no clicks; the page's +/- buttons call zoomIn/zoomOut. Fully independent of meshMap.js, but it loads the
// same vendored MapLibre (lib/maplibre-gl-6.21.0/, the same module URL, so the browser evaluates it once).
window.relayMessenger = window.relayMessenger || {};

(function () {
    const LIB_DIR = 'lib/maplibre-gl-6.21.0/';
    const LOAD_TIMEOUT_MS = 30000;
    const DEFAULT_ZOOM = 14;
    const MAX_FIT_ZOOM = 16;
    const FIT_PADDING = 28;
    const PREC_SRC = 'mini-prec';
    const THEME_KEY = 'map_theme'; // the main map's light/dark choice (kept on this device)

    // ---- MapLibre loading (same approach as meshMap.js; shared by URL) --------------------------
    let libPromise = null, loadAttempts = 0;

    function hasWebGl2() {
        try {
            const gl = document.createElement('canvas').getContext('webgl2');
            if (!gl) return false;
            const lose = gl.getExtension('WEBGL_lose_context'); // give the context back; the map makes its own
            if (lose) lose.loseContext();
            return true;
        } catch { return false; }
    }

    // The stylesheet may already be on the page (the main map adds it): then it is not added twice.
    function loadCss(href) {
        for (const l of document.querySelectorAll('link[rel="stylesheet"]')) {
            if (l.href === href) return Promise.resolve();
        }
        return new Promise((resolve, reject) => {
            const link = document.createElement('link');
            link.rel = 'stylesheet';
            link.href = href;
            link.onload = () => resolve();
            link.onerror = () => { link.remove(); reject(new Error('css')); };
            document.head.appendChild(link);
        });
    }

    function loadLib() {
        if (libPromise) return libPromise;
        const attempt = loadAttempts++;
        const p = (async () => {
            if (!hasWebGl2()) throw new Error('WebGL 2 is not available.');
            const base = new URL(LIB_DIR, document.baseURI);
            const moduleUrl = new URL('maplibre-gl.mjs', base).href + (attempt ? '?retry=' + attempt : '');
            let timer;
            const timeout = new Promise((_, rej) => { timer = setTimeout(() => rej(new Error('timeout')), LOAD_TIMEOUT_MS); });
            try {
                const [mod] = await Promise.race([
                    Promise.all([import(moduleUrl), loadCss(new URL('maplibre-gl.css', base).href)]),
                    timeout,
                ]);
                return mod.default || mod;
            } finally {
                clearTimeout(timer);
            }
        })();
        libPromise = p;
        p.catch(() => { if (libPromise === p) libPromise = null; });
        return p;
    }

    // ---- Helpers (ports of the ones in meshMap.js) ------------------------------------------------
    // Meshtastic-Android NodeColors: background = node num RGB, text black/white by perceived brightness.
    function nodeColors(id) {
        const n = Number(id) >>> 0;
        const r = (n >> 16) & 0xff, g = (n >> 8) & 0xff, b = n & 0xff;
        const brightness = (r * 0.299 + g * 0.587 + b * 0.114) / 255;
        return { bg: `rgb(${r},${g},${b})`, fg: brightness > 0.5 ? '#000' : '#fff' };
    }

    // Closed ring of `steps` points on the ground, `radiusM` from the centre.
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

    function create(maplibregl, host, options, view, callbacks) {
        const lightStyle = options.styleUrl || options.darkStyleUrl;
        if (!lightStyle) throw new Error('No map style is configured.');
        const darkQuery = window.matchMedia('(prefers-color-scheme: dark)');
        let override = null;
        try { const t = localStorage.getItem(THEME_KEY); override = t === 'light' || t === 'dark' ? t : null; } catch { /* no storage */ }
        const isDark = () => override ? override === 'dark' : darkQuery.matches;
        const styleFor = () => (isDark() && options.darkStyleUrl) || lightStyle;

        const map = new maplibregl.Map({
            container: host,
            style: styleFor(),
            center: [view.longitude, view.latitude],
            zoom: DEFAULT_ZOOM,
            minZoom: 1,
            maxZoom: 18,
            interactive: false,                    // no pan, rotate, pitch, scroll/touch zoom, keyboard or clicks
            attributionControl: { compact: true }, // OpenFreeMap / OpenStreetMap require attribution
            fadeDuration: 0,
        });

        let disposed = false;
        let current = view;
        let styleLoaded = false;
        let failed = false;
        let fitPending = false;
        let marker = null;

        function fail() {
            if (failed || disposed) return;
            failed = true;
            callbacks.invokeMethodAsync('OnFailed').catch(() => { /* page closing */ });
        }

        // The style (not a tile) could not load: offline, blocked or a bad URL. Missing tiles later are not news.
        map.on('error', (e) => {
            console.debug('Mini map', e && e.error && e.error.message);
            if (!styleLoaded && !(e && (e.tile || e.sourceId))) fail();
        });

        function chip(v) {
            const { bg, fg } = nodeColors(v.id);
            const el = marker ? marker.getElement() : document.createElement('div');
            el.classList.add('map-node-chip');     // classList: the Marker's own class must stay
            el.classList.toggle('map-node-chip-me', !!v.isMe);
            el.textContent = (v.shortName || '').substring(0, 4);
            el.style.background = bg;
            el.style.color = fg;
            el.style.pointerEvents = 'none';       // tapping the chip does nothing
            return el;
        }

        function drawPrecision() {
            if (map.getLayer('mini-prec-fill')) map.removeLayer('mini-prec-fill');
            if (map.getLayer('mini-prec-line')) map.removeLayer('mini-prec-line');
            if (map.getSource(PREC_SRC)) map.removeSource(PREC_SRC);
            if (!styleLoaded || !current.radiusMeters) return;
            const color = nodeColors(current.id).bg;
            map.addSource(PREC_SRC, {
                type: 'geojson',
                data: { type: 'Feature', properties: {}, geometry: { type: 'Polygon', coordinates: [circleRing(current.latitude, current.longitude, current.radiusMeters, 64)] } },
            });
            map.addLayer({ id: 'mini-prec-fill', type: 'fill', source: PREC_SRC, paint: { 'fill-color': color, 'fill-opacity': 0.2 } });
            map.addLayer({ id: 'mini-prec-line', type: 'line', source: PREC_SRC, paint: { 'line-color': color, 'line-opacity': 0.6, 'line-width': 1 } });
        }

        // Centres on the node; an approximate position is framed with its whole circle, an exact one gets a street-level zoom.
        function frame() {
            if (host.clientWidth === 0 || host.clientHeight === 0) { fitPending = true; return; } // hidden: ResizeObserver redoes it
            fitPending = false;
            if (current.radiusMeters) {
                const ring = circleRing(current.latitude, current.longitude, current.radiusMeters, 16);
                const b = new maplibregl.LngLatBounds(ring[0], ring[0]);
                ring.forEach(c => b.extend(c));
                const pad = Math.max(0, Math.min(FIT_PADDING, Math.floor(Math.min(host.clientWidth, host.clientHeight) / 4)));
                map.fitBounds(b, { padding: pad, maxZoom: MAX_FIT_ZOOM, animate: false });
            } else {
                map.jumpTo({ center: [current.longitude, current.latitude], zoom: DEFAULT_ZOOM });
            }
        }

        function render() {
            if (!marker) marker = new maplibregl.Marker({ element: chip(current), anchor: 'center' }).setLngLat([current.longitude, current.latitude]).addTo(map);
            else { chip(current); marker.setLngLat([current.longitude, current.latitude]); }
            drawPrecision();
            frame();
        }

        // A style switch (system light/dark change) drops our source and layers: draw them again.
        map.on('style.load', () => { styleLoaded = true; drawPrecision(); });
        const onScheme = () => { if (!override && !disposed) { styleLoaded = false; map.setStyle(styleFor()); } };
        darkQuery.addEventListener('change', onScheme);

        const observer = typeof ResizeObserver === 'function'
            ? new ResizeObserver(() => { if (!disposed && fitPending) frame(); })
            : null;
        if (observer) observer.observe(host);

        render();

        return {
            // The node moved or was swapped: show the new one and re-centre.
            update: function (v) { if (!disposed) { current = v; render(); } },
            zoomIn: function () { if (!disposed) map.zoomIn({ duration: 150 }); },
            zoomOut: function () { if (!disposed) map.zoomOut({ duration: 150 }); },
            dispose: function () {
                if (disposed) return;
                disposed = true;
                darkQuery.removeEventListener('change', onScheme);
                if (observer) observer.disconnect();
                if (marker) marker.remove();
                map.remove();                      // gives the WebGL context back
            },
        };
    }

    window.relayMessenger.miniMap = {
        // Resolves with the map object as soon as it exists. Returns the plain object: Blazor wraps it as an
        // IJSObjectReference because the .NET call expects one.
        // options: { styleUrl, darkStyleUrl }; view: { id, shortName, isMe, latitude, longitude, radiusMeters }
        create: async function (host, options, view, callbacks) {
            const maplibregl = await loadLib();
            if (!host || !host.isConnected) throw new Error('Map element not found.');
            return create(maplibregl, host, options || {}, view, callbacks);
        },
    };
})();
