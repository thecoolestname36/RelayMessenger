// What is saved on this device, handed to .NET as rows (Services/SavedRows.cs has the form): all numbers in one array, all texts in one string.
// Which fields, and in which order, the reader says. A read is taken at once, with numbers() and text(), before the next one starts.
window.relayMessenger = window.relayMessenger || {};
window.relayMessenger.rows = (function () {
    let numbers = [], text = [];
    const put = {
        n: v => numbers.push(v ?? NaN),
        f: v => numbers.push(v ? 1 : 0),
        t: v => { numbers.push(v == null ? -1 : v.length); if (v) text.push(v); },
        s: v => { numbers.push(v ? v.length : -1); for (const x of v ?? []) put.t(x); },
        a: (v, fields) => { numbers.push(v ? v.length : -1); for (const x of v ?? []) row(x, fields); },
    };
    const row = (o, fields) => { for (const [kind, name, inner] of fields) put[kind](o[name], inner); };
    const start = (o, fields) => { numbers = []; text = []; row(o, JSON.parse(fields)); };
    return {
        // A saved object under a localStorage key. False when there is none.
        item: (key, fields) => {
            const json = window.relayMessenger.storage.getItem(key);
            if (json) start(JSON.parse(json), fields);
            return !!json;
        },
        // The next saved messages (messageStore.getPage), as { page: [...] }.
        messages: async (from, id, after, count, fields) => start({ page: await window.relayMessenger.messageStore.getPage(after ? { from, id } : null, count) }, fields),
        numbers: () => { const n = numbers; numbers = []; return n; },
        text: () => { const t = text.join(''); text = []; return t; },
    };
})();
