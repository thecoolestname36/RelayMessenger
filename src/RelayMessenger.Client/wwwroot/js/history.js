window.relayMessenger = window.relayMessenger || {};

// Browser history for in-app navigation (Services/BackNavigation.cs). The app is one page, so each in-app step gets
// its own history entry ({ rm: <page load>, d: <step> }); Back/Forward report the step to .NET, which restores it.
window.relayMessenger.history = (function () {
    const session = Date.now().toString(36) + Math.random().toString(36).slice(2);
    let callbacks = null;
    let quiet = 0; // moves we asked for ourselves: not reported back
    let arrived = null; // the address of a link that reached the open app, until its entry is undone

    // A move ends later, with a popstate, and one asked for before that may be lost: they run one after the other, and a new
    // entry waits for them (added too early it would be cut off again).
    let work = Promise.resolve();
    let moved = null;
    const queue = step => { work = work.then(step, step); return work; };

    function move(delta) {
        return queue(() => new Promise(done => {
            quiet++;
            // A move that goes nowhere (no such entry) says nothing: without this the user's next Back would be taken for it.
            const none = setTimeout(() => { quiet = Math.max(0, quiet - 1); moved = null; done(); }, 1000);
            moved = () => { clearTimeout(none); moved = null; done(); };
            history.go(delta);
        }));
    }

    function onPopState(e) {
        if (quiet > 0) {
            quiet--;
            moved?.();
            if (arrived) {
                const url = arrived;
                arrived = null;
                callbacks?.invokeMethodAsync('OnLink', url).catch(err => console.warn('Opening a link failed', err));
            }
            return;
        }
        const s = e.state;
        if (!s && location.hash) {
            // A link (a channel invite) opened while the app is open only changes the fragment, so no page loads and the
            // app would never see it. The secret is taken out of the entry, the entry is undone, then .NET gets the address.
            arrived = location.href;
            history.replaceState(null, '', location.pathname + location.search);
            move(-1);
            return;
        }
        if (!s || s.rm !== session) {
            // An entry left over from an earlier page load (it shows the same page): skip past it, so Back from the
            // first screen leaves the app instead of seeming to do nothing.
            history.back();
            return;
        }
        callbacks?.invokeMethodAsync('OnPopState', s.d).catch(err => console.warn('Back navigation failed', err));
    }

    // The view this tab shows (Services/SavedView), kept for a reload of the page in this tab: a phone drops a tab in the
    // background and loads it again when the browser comes back. Session storage is one tab's, and it survives that.
    const VIEW = 'rm_view';

    return {
        // Returns the view kept by the page load before this one (null: none, or storage is blocked).
        start: function (ref) {
            callbacks = ref;
            history.replaceState({ rm: session, d: 0 }, '');
            window.addEventListener('popstate', onPopState);
            try { return sessionStorage.getItem(VIEW); } catch { return null; }
        },
        keep: function (view) {
            try { sessionStorage.setItem(VIEW, view); } catch { }
        },
        push: function (depth) {
            return queue(() => history.pushState({ rm: session, d: depth }, ''));
        },
        go: function (delta) {
            return delta ? move(delta) : undefined;
        },
    };
})();
