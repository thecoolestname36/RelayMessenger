// Reordering a list of rows (Settings -> Channels, Views/Settings/ChannelList), as in the Meshtastic Android app:
// press and hold a row (touch or pen), or grab its handle (any pointer), then drag it to its new place. The rows are
// the children of `root` marked data-ri (their current index); the handle is marked data-handle. On release the new
// place goes to .NET (OnMoved(from, to)). Handled here so a finger move costs no .NET call. Arrow Up / Down on the
// focused handle move the row one place (the row is keyed in the component, so the handle keeps focus). attach returns
// a detach function (the component calls it when it goes away).
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.reorder = {
    attach: function (root, ref) {
        const LONG_MS = 450, MOVE_PX = 8;
        let s = null; // the press or drag in progress
        let swallowClick = false;
        // A keyboard move is being saved: its data-ri values are stale until .NET re-renders, so further presses wait.
        let moving = false;
        const rows = () => [...root.querySelectorAll('[data-ri]')];

        function finish(commit) {
            if (!s) return;
            clearTimeout(s.timer);
            const { row, from } = s, to = s.to;
            if (s.dragging) {
                try { row.releasePointerCapture(s.id); } catch { }
                for (const r of rows()) { r.style.transition = ''; r.style.transform = ''; r.classList.remove('reordering'); r.style.zIndex = ''; }
                root.classList.remove('reorder-active');
                swallowClick = true;
                setTimeout(() => { swallowClick = false; }, 50);
            }
            const moved = commit && s.dragging && to !== from;
            s = null;
            if (moved) ref.invokeMethodAsync('OnMoved', from, to).catch(() => { });
        }

        function begin() {
            if (!s || s.dragging) return;
            s.dragging = true;
            const list = rows();
            s.rects = list.map(r => r.getBoundingClientRect());
            s.h = s.rects[s.from].height;
            // Rows may sit apart (cards with a gap): the others move by the dragged row's height plus that gap.
            s.step = s.h + (s.rects.length > 1 ? Math.max(0, s.rects[1].top - s.rects[0].bottom) : 0);
            try { s.row.setPointerCapture(s.id); } catch { }
            s.row.classList.add('reordering');
            s.row.style.zIndex = '2';
            root.classList.add('reorder-active');
            for (const r of list) if (r !== s.row) r.style.transition = 'transform .12s ease';
            try { navigator.vibrate && navigator.vibrate(15); } catch { }
        }

        function drag(y) {
            const dy = y - s.startY;
            // Keep the dragged row inside the list.
            const min = s.rects[0].top - s.rects[s.from].top, max = s.rects[s.rects.length - 1].top - s.rects[s.from].top;
            const off = Math.max(min, Math.min(max, dy));
            s.row.style.transform = 'translateY(' + off + 'px)';
            const centre = s.rects[s.from].top + off + s.h / 2;
            let to = s.from;
            s.rects.forEach((r, j) => {
                if (j === s.from) return;
                const mid = r.top + r.height / 2;
                if (j > s.from && centre >= mid) to = Math.max(to, j);
                if (j < s.from && centre <= mid) to = Math.min(to, j);
            });
            // Held against either end of the list (rows can differ in height, so the centre test may fall just short): that end.
            if (off <= min) to = 0;
            else if (off >= max) to = s.rects.length - 1;
            s.to = to;
            rows().forEach((r, j) => {
                if (j === s.from) return;
                let shift = 0;
                if (s.from < to && j > s.from && j <= to) shift = -s.step;
                if (s.from > to && j < s.from && j >= to) shift = s.step;
                r.style.transform = shift ? 'translateY(' + shift + 'px)' : '';
            });
        }

        root.addEventListener('pointerdown', e => {
            if (s || (e.pointerType === 'mouse' && e.button !== 0)) return;
            const row = e.target.closest && e.target.closest('[data-ri]');
            if (!row || !root.contains(row)) return;
            const handle = e.target.closest('[data-handle]');
            // A mouse drags by the handle only (a click on the row opens the channel); touch and pen can also press and hold.
            if (!handle && e.pointerType === 'mouse') return;
            const from = Number(row.dataset.ri);
            s = { row, from, to: from, id: e.pointerId, startX: e.clientX, startY: e.clientY, dragging: false, timer: 0 };
            if (handle) { e.preventDefault(); begin(); }
            else s.timer = setTimeout(begin, LONG_MS);
        });
        root.addEventListener('pointermove', e => {
            if (!s || e.pointerId !== s.id) return;
            if (!s.dragging) {
                // Moving before the hold is over is a scroll: not a reorder.
                if (Math.hypot(e.clientX - s.startX, e.clientY - s.startY) > MOVE_PX) { clearTimeout(s.timer); s = null; }
                return;
            }
            drag(e.clientY);
        });
        root.addEventListener('pointerup', e => { if (s && e.pointerId === s.id) finish(true); });
        root.addEventListener('pointercancel', e => { if (s && e.pointerId === s.id) finish(false); });
        const onEscape = e => { if (s && s.dragging && e.key === 'Escape') finish(false); };
        document.addEventListener('keydown', onEscape);
        root.addEventListener('keydown', e => {
            if ((e.key !== 'ArrowUp' && e.key !== 'ArrowDown') || !e.target.closest || !e.target.closest('[data-handle]')) return;
            const row = e.target.closest('[data-ri]');
            if (!row) return;
            e.preventDefault();
            if (moving) return;
            const from = Number(row.dataset.ri), to = from + (e.key === 'ArrowUp' ? -1 : 1);
            if (to < 0 || to >= rows().length) return;
            moving = true;
            ref.invokeMethodAsync('OnMoved', from, to).catch(() => { }).finally(() => { moving = false; });
        });
        // Once a drag started the page must not scroll under the finger.
        root.addEventListener('touchmove', e => { if (s && s.dragging && e.cancelable) e.preventDefault(); }, { passive: false });
        root.addEventListener('contextmenu', e => { if (s && s.dragging) e.preventDefault(); });
        // The click that ends a drag (or a long press) must not open the channel.
        root.addEventListener('click', e => { if (swallowClick) { e.preventDefault(); e.stopPropagation(); } }, true);
        // The root's own listeners go with its element; only the document one must be removed.
        return { detach: function () { finish(false); document.removeEventListener('keydown', onEscape); } };
    },
};
