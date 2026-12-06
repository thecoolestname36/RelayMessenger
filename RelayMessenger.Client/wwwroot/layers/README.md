# Packaged map layers

Drop `.kmz` / `.kml` files in this folder and list them in `layers.json`:

```json
[
  { "id": "trails", "name": "Park trails", "file": "trails.kmz", "visible": true }
]
```

They appear in **Layers** (users can hide them but not delete them). `visible` is the default for users who have not
chosen yet (omitted = off); each user's on/off choice is saved on their device. A file is downloaded only when its
layer is shown, and the service worker caches it for later visits.
Supported: points, lines, polygons (with holes), multi-geometry, line/fill/icon colours, and
ground overlays (a rotated image over a lat/lon box, e.g. a topo map; the image is read from the KMZ).
Ignored: altitude, network links, `gx:LatLonQuad` overlays, point icon images, models and tours. Files up to 25 MB.
