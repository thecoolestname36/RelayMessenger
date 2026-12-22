// Touch gestures for the conversation list and thread (Views/ConversationsView): a long press on an element with
// data-g, a swipe to the left on one that also has data-swipe, and a swipe to the right on one that has data-reply (a
// message: reply to it, as in the Meshtastic Android app). Mouse users right-click instead (contextmenu), then Reply.
// Handled here, not with Blazor events, so a finger move does not cost one .NET call per touch event. The element's
// data-g value is passed back to .NET (OnLongPress / OnSwipe / OnReply).
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.gestures = {
    attach: function (root, ref) {
        // REPLY_PX: how far a message is dragged to reply (it buzzes there); it follows the finger a little further.
        const LONG_MS = 500, MOVE_PX = 10, SWIPE_PX = 90, REPLY_PX = 64, REPLY_MAX = REPLY_PX * 1.4;
        let t = null;
        const reset = () => {
            if (!t) return;
            clearTimeout(t.timer);
            // Only an element that was dragged slides back. An inline transition replaces the element's own, so setting it on
            // every touch end made a tapped Send button jump to its share-mode width instead of growing into it.
            if (t.swipe || t.reply) {
                const el = t.el;
                el.style.transition = 'transform .15s ease';
                el.style.transform = '';
                el.style.removeProperty('--reply-p');
                setTimeout(() => { el.style.transition = ''; }, 200);
            }
            t = null;
        };
        root.addEventListener('touchstart', e => {
            if (e.touches.length !== 1) { reset(); return; }
            const el = e.target.closest && e.target.closest('[data-g]');
            if (!el) return;
            const p = e.touches[0];
            t = { el, x: p.clientX, y: p.clientY, dx: 0, moved: false, swipe: false, reply: false, armed: false, long: false, timer: 0 };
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
                const sideways = !t.long && Math.abs(dx) > Math.abs(dy) * 1.5;
                if (sideways && dx < 0 && t.el.hasAttribute('data-swipe')) t.swipe = true;
                else if (sideways && dx > 0 && t.el.hasAttribute('data-reply')) t.reply = true;
            }
            if (t.swipe) {
                t.dx = Math.min(0, dx);
                t.el.style.transform = 'translateX(' + t.dx + 'px)';
            }
            if (t.reply) {
                t.dx = Math.max(0, Math.min(REPLY_MAX, dx));
                t.el.style.transform = 'translateX(' + t.dx + 'px)';
                t.el.style.setProperty('--reply-p', Math.min(1, t.dx / REPLY_PX).toFixed(2));
                const armed = t.dx >= REPLY_PX;
                if (armed && !t.armed) { try { navigator.vibrate && navigator.vibrate(10); } catch { } }
                t.armed = armed;
            }
        }, { passive: true });
        root.addEventListener('touchend', e => {
            if (!t) return;
            // After a long press or a drag to reply, no click must follow (it would undo the selection).
            if ((t.long || t.reply) && e.cancelable) e.preventDefault();
            const go = t.swipe && t.dx < -SWIPE_PX ? t.el.dataset.g : null;
            const reply = t.reply && t.armed ? t.el.dataset.g : null;
            reset();
            if (go) ref.invokeMethodAsync('OnSwipe', go).catch(() => { });
            if (reply) ref.invokeMethodAsync('OnReply', reply).catch(() => { });
        }, { passive: false });
        root.addEventListener('touchcancel', reset, { passive: true });
    },
};
