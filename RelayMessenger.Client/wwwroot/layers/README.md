# Packaged map layers

Drop `.kmz` / `.kml` files in this folder and list them in `layers.json`:

```json
[
  { "id": "trails", "name": "Park trails", "file": "trails.kmz" }
]
```

They appear in **Layers** (users can hide them but not delete them). Every packaged layer starts off; a deployment turns
some on for users who have not chosen yet with the client setting `Map:DefaultLayers` (ids from `layers.json`, e.g. in
`wwwroot/appsettings.Production.json`: `"Map": { "DefaultLayers": ["trails"] }`). Each user's on/off choice is saved on
their device and wins. A file is downloaded only when its layer is shown, and the service worker caches it for later visits.
Supported: points, lines, polygons (with holes), multi-geometry, line/fill/icon colours, and
ground overlays (a rotated image over a lat/lon box, e.g. a topo map; the image is read from the KMZ).
Ignored: altitude, network links, `gx:LatLonQuad` overlays, point icon images, models and tours. Files up to 25 MB.
