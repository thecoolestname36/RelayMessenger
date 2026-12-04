window.relayMessenger = window.relayMessenger || {};

// Browser history for in-app navigation (Services/BackNavigation.cs). The app is one page, so each in-app step gets
// its own history entry ({ rm: <page load>, d: <step> }); Back/Forward report the step to .NET, which restores it.
window.relayMessenger.history = (function () {
    const session = Date.now().toString(36) + Math.random().toString(36).slice(2);
    let callbacks = null;
    let quiet = 0; // moves .NET asked for itself: not reported back

    function onPopState(e) {
        if (quiet > 0) { quiet--; return; }
        const s = e.state;
        if (!s || s.rm !== session) {
            // An entry left over from an earlier page load (it shows the same page): skip past it, so Back from the
            // first screen leaves the app instead of seeming to do nothing.
            history.back();
            return;
        }
        callbacks?.invokeMethodAsync('OnPopState', s.d).catch(err => console.warn('Back navigation failed', err));
    }

    return {
        start: function (ref) {
            callbacks = ref;
            history.replaceState({ rm: session, d: 0 }, '');
            window.addEventListener('popstate', onPopState);
        },
        push: function (depth) {
            history.pushState({ rm: session, d: depth }, '');
        },
        go: function (delta) {
            if (!delta) return;
            quiet++;
            history.go(delta);
        },
    };
})();
