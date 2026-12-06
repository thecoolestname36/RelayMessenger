// Touch gestures for the conversation list and thread (Views/ConversationsView): a long press on an element with
// data-g, and a swipe to the left on one that also has data-swipe. Mouse users right-click instead (contextmenu).
// Handled here, not with Blazor events, so a finger move does not cost one .NET call per touch event. The element's
// data-g value is passed back to .NET (OnLongPress / OnSwipe).
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.gestures = {
    attach: function (root, ref) {
        const LONG_MS = 500, MOVE_PX = 10, SWIPE_PX = 90;
        let t = null;
        const reset = () => {
            if (!t) return;
            clearTimeout(t.timer);
            t.el.style.transition = 'transform .15s ease';
            t.el.style.transform = '';
            const el = t.el;
            setTimeout(() => { el.style.transition = ''; }, 200);
            t = null;
        };
        root.addEventListener('touchstart', e => {
            if (e.touches.length !== 1) { reset(); return; }
            const el = e.target.closest && e.target.closest('[data-g]');
            if (!el) return;
            const p = e.touches[0];
            t = { el, x: p.clientX, y: p.clientY, dx: 0, moved: false, swipe: false, long: false, timer: 0 };
            t.timer = setTimeout(() => {
                if (!t || t.moved) return;
                t.long = true;
                try { navigator.vibrate && navigator.vibrate(15); } catch { }
                ref.invokeMethodAsync('OnLongPress', el.dataset.g).catch(() => { });
            }, LONG_MS);
        }, { passive: true });
        root.addEventListener('touchmove', e => {
            if (!t) return;
            const p = e.touches[0];
            const dx = p.clientX - t.x, dy = p.clientY - t.y;
            if (!t.moved && Math.hypot(dx, dy) > MOVE_PX) {
                t.moved = true;
                clearTimeout(t.timer);
                if (!t.long && t.el.hasAttribute('data-swipe') && dx < 0 && Math.abs(dx) > Math.abs(dy) * 1.5) t.swipe = true;
            }
            if (t.swipe) {
                t.dx = Math.min(0, dx);
                t.el.style.transform = 'translateX(' + t.dx + 'px)';
            }
        }, { passive: true });
        root.addEventListener('touchend', e => {
            if (!t) return;
            // After a long press, no click must follow (it would undo the selection).
            if (t.long && e.cancelable) e.preventDefault();
            const go = t.swipe && t.dx < -SWIPE_PX ? t.el.dataset.g : null;
            reset();
            if (go) ref.invokeMethodAsync('OnSwipe', go).catch(() => { });
        }, { passive: false });
        root.addEventListener('touchcancel', reset, { passive: true });
    },
};
