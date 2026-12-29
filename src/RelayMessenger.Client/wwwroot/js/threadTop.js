// The top edge of a conversation thread (Views/ConversationsView): tells .NET each time the thread's top comes into view
// or leaves it, so scrolling up can draw more messages, then ask the relay for those the device no longer keeps. An IntersectionObserver
// on a 1 px marker (.conv-top, the last child of the column-reverse list), so a scroll does not cost a .NET call per event.
// Loaded on demand as an ES module (relayMessenger.ui.importOwn("js/threadTop.js"), from this release's folder).
const watches = new WeakMap();

// box: the scrolling .conv-messages element; ref: the view (calls its OnThreadTop). Replaces an earlier watch on the same box.
export function watch(box, ref) {
    unwatch(box);
    const top = box && box.querySelector('.conv-top');
    if (!top) return;
    const observer = new IntersectionObserver(entries => {
        ref.invokeMethodAsync('OnThreadTop', entries[entries.length - 1].isIntersecting).catch(() => { });
    }, { root: box, rootMargin: '600px 0px 0px 0px' });
    observer.observe(top);
    watches.set(box, observer);
}

export function unwatch(box) {
    const observer = box && watches.get(box);
    if (!observer) return;
    observer.disconnect();
    watches.delete(box);
}
