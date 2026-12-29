// The end of a long list that is drawn in parts (Views/NodesView): tells .NET when the marker after the last drawn item
// comes into view, so it can draw more. An IntersectionObserver, so a scroll does not cost a .NET call per event.
// Loaded on demand as an ES module (relayMessenger.ui.importOwn("js/listEnd.js"), from this release's folder).
let observer = null;

// marker: the element after the last drawn item; ref: the view (calls its OnListEnd). Replaces the earlier watch. A new
// watch always reports once if the marker is in view already, so a list shorter than the screen keeps growing.
export function watch(marker, ref) {
    unwatch();
    if (!marker) return;
    observer = new IntersectionObserver(entries => {
        if (entries[entries.length - 1].isIntersecting) ref.invokeMethodAsync('OnListEnd').catch(() => { });
    }, { rootMargin: '0px 0px 600px 0px' });
    observer.observe(marker);
}

export function unwatch() {
    observer?.disconnect();
    observer = null;
}
