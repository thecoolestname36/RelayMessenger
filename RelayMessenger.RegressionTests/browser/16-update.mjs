// UP: the "new version available" banner. The app compares the release stamp (?v=) in a freshly fetched index.html with the
// release compiled into the running build, each time it comes back to the foreground (visibilitychange, focus, a
// back/forward-cache restore, resume) or reconnects to the relay, at most once per 30 s. The stack's client is built as release 20000101000000
// (start-stack.sh); the index.html fetches are answered here (DevTools Fetch domain) so the "served" release can change. The
// page itself does the same check before the app starts (index.html), and reloads once for a newer release (UP.7).
import { execFileSync } from 'node:child_process';
import path from 'node:path';
import { open, ok, done, closeAll, sleep, A_URL, PROJECT } from './lib.mjs';

const RUNNING = '20000101000000', NEWER = '20300101000000';
const CHECK = '*/\\?t=*'; // the release check asks for the site root, ./?t=… (in a Fetch pattern ? is a wildcard, so escaped)
const GAP_MS = 36000; // UpdateCheckService.MinGap (30 s) plus a margin: the page's clock (the gap is measured with it) can run slower than this script's timers, as under WSL2

await closeAll();
const A = await open(A_URL);

await A.tab('Settings');
const foot = await A.all();
ok('UP.0 the stack runs the stamped release', foot.includes(`Version ${RUNNING}`), foot.match(/Version\s+\S+/)?.[0]);
await A.tab('Conversations');

// Serve the release check (./?t=…, the page) with the chosen release stamp, and count how often the app asks.
let served = RUNNING, asked = 0;
A.on('Fetch.requestPaused', async ({ requestId, request, resourceType, responseStatusCode, responseHeaders }) => {
  if (resourceType === 'Document') { // UP.7: the page itself, stamped as a release build stamps it
    const { body, base64Encoded } = await A.send('Fetch.getResponseBody', { requestId });
    const html = (base64Encoded ? Buffer.from(body, 'base64').toString() : body).replace('<meta name="relay-release" content="{build-version}" />', `<meta name="relay-release" content="${RUNNING}" />`);
    await A.send('Fetch.fulfillRequest', { requestId, responseCode: responseStatusCode, responseHeaders, body: Buffer.from(html).toString('base64') });
    return;
  }
  asked++;
  const body = `<!DOCTYPE html><html><head><meta name="relay-release" content="${served}" /></head><body></body></html>`;
  await A.send('Fetch.fulfillRequest', { requestId, responseCode: 200, responseHeaders: [{ name: 'content-type', value: 'text/html' }], body: Buffer.from(body).toString('base64') });
});
await A.send('Fetch.enable', { patterns: [{ urlPattern: CHECK, requestStage: 'Request' }] });

const banner = () => A.ev(`document.querySelector('.app-update-banner')?.textContent.trim() ?? ''`);
const fire = js => A.ev(`(${js}, true)`);
/** Waits out the minimum gap, fires one foreground event, and returns how many index.html requests it caused. */
const after = async js => { await sleep(GAP_MS); const before = asked; await fire(js); await sleep(1500); return asked - before; };

ok('UP.1 visible and nothing to report: no banner', (await banner()) === '');

let n = await after(`document.dispatchEvent(new Event('visibilitychange'))`);
ok('UP.2 the tab becomes visible again: one check, same release, no banner', n === 1 && (await banner()) === '', `requests ${n}`);

// A page restored from the back/forward cache checks; an ordinary pageshow (first load) does not.
await sleep(GAP_MS);
let before = asked; await fire(`window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: false }))`); await sleep(1500);
ok('UP.3 a normal pageshow does not check', asked === before, `requests ${asked - before}`);
before = asked; await fire(`window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))`); await sleep(1500);
ok('UP.3b a page restored from the back/forward cache checks', asked - before === 1, `requests ${asked - before}`);

n = await after(`document.dispatchEvent(new Event('resume'))`);
ok('UP.4 a frozen page is resumed: one check', n === 1, `requests ${n}`);

// Several events at once (visibility + focus) cost one request, and a newer release shows the banner.
served = NEWER;
await sleep(GAP_MS);
before = asked;
await fire(`(window.dispatchEvent(new Event('focus')), document.dispatchEvent(new Event('visibilitychange')))`);
const shown = await A.waitFor(`document.querySelector('.app-update-banner') !== null`, 10000);
ok('UP.5 the window is focused and a newer release is served: the banner appears', shown, await banner());
ok('UP.5b focus and visibility together cost one request', asked - before === 1, `requests ${asked - before}`);
ok('UP.5c the banner offers a reload', /new version is available/i.test(await banner()));

// A page that stays on screen: no foreground event, only the relay going away and coming back.
served = RUNNING;
await A.send('Page.reload');
await A.waitFor(`document.querySelector('.conn-glyph')?.title === 'Connected'`, 60000);
await sleep(GAP_MS);
ok('UP.6 reloaded with the running release served again: no banner', (await banner()) === '');
served = NEWER;
const relay = how => execFileSync(path.join(PROJECT, 'scripts', 'start-relay.sh'), [how], { stdio: ['ignore', 'ignore', 'inherit'] });
before = asked;
relay('--stop');
const gone = await A.waitFor(`document.querySelector('.conn-glyph')?.title !== 'Connected'`, 30000);
await sleep(2000);
ok('UP.6b the relay goes away: no check, no banner', gone && asked === before && (await banner()) === '', `requests ${asked - before}`);
relay('--start');
const told = await A.waitFor(`document.querySelector('.app-update-banner') !== null`, 75000); // its retries back off to 30 s
ok('UP.6c the app reconnects by itself: one check, and the banner appears without the page ever leaving the screen', told && asked - before === 1, `requests ${asked - before}, ${await banner()}`);

// Before the app starts (index.html's own check). The stack's client host serves index.html from source (no release in its
// relay-release meta, so the page takes itself for a dev build and skips its check): from here the page is stamped as publish
// stamps it. Whether the page came over the network or from the browser's cache is read from its navigation's transferSize,
// which a test cannot arrange reliably, so it is set here (0: restored from cache; above 0: fresh from the network).
await A.send('Fetch.enable', { patterns: [{ urlPattern: CHECK, requestStage: 'Request' }, { urlPattern: '*', resourceType: 'Document', requestStage: 'Response' }] });
let navScript = null;
/** Makes the next pages report their navigation as restored from cache (transferSize 0) or fresh from the network. */
const pageFrom = async how => {
  if (navScript) await A.send('Page.removeScriptToEvaluateOnNewDocument', { identifier: navScript });
  const size = how === 'cache' ? 0 : 300;
  ({ identifier: navScript } = await A.send('Page.addScriptToEvaluateOnNewDocument', { source: `(() => { const real = performance.getEntriesByType.bind(performance); performance.getEntriesByType = t => t === 'navigation' ? real(t).map(e => ({ name: e.name, type: e.type, transferSize: ${size} })) : real(t); })();` }));
};
/** Reloads and waits until a new page (not the old one, which still says Connected until it unloads) has connected. */
const reloadAndConnect = async () => {
  await A.ev(`window.upOldPage = true`);
  await A.send('Page.reload');
  return A.waitFor(`!window.upOldPage && document.querySelector('.conn-glyph')?.title === 'Connected'`, 60000);
};

// A restored page, a newer release served: it reloads before Blazor runs. The stack still serves the old page, so the reloaded
// one finds the same newer release, starts once (one reload per release per tab), and the app shows the banner from what the
// page learned, without asking again: two requests, both the page's. A loop would make more.
await pageFrom('cache');
before = asked;
await reloadAndConnect();
const bannerAgain = await A.waitFor(`document.querySelector('.app-update-banner') !== null`, 30000);
await sleep(3000);
const guard = await A.ev(`sessionStorage.getItem('rm_boot_reload')`);
ok('UP.7 a restored page, a newer release served: it reloads once before the app runs, then starts and offers the banner, with no request from the app', bannerAgain && asked - before === 2 && guard === NEWER, `requests ${asked - before}, guard ${guard}, banner ${bannerAgain}`);

served = RUNNING;
before = asked;
await reloadAndConnect();
await sleep(3000);
const cleared = await A.ev(`sessionStorage.getItem('rm_boot_reload')`);
ok('UP.7b a restored page, the running release served: no reload, no banner, the guard is cleared, one request (the page\'s)', asked - before === 1 && (await banner()) === '' && cleared === null, `requests ${asked - before}, guard ${cleared}`);

// A page fresh from the network is the served release: no request before the app starts, and the app does not ask either (a
// newer release served here can only be the test's, so no banner proves nobody asked).
await pageFrom('network');
served = NEWER;
before = asked;
await reloadAndConnect();
await sleep(3000);
ok('UP.7c a page fresh from the network: no request at start, neither the page\'s nor the app\'s', asked - before === 0 && (await banner()) === '', `requests ${asked - before}, banner ${await banner()}`);

await A.close();
done();
