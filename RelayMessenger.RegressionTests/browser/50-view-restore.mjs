// VR: a page that is loaded again in the same tab returns to the view the user left (Services/SavedView, BackNavigation.RestoreView). A phone
// drops a background tab and loads it again when the browser comes back: the user must find the conversation they had open, not the first
// screen. The view is kept in the tab's session storage: a thread of the conversation list, a node, a message's settings page. A channel's
// page holds a draft (position and map wait for Save) and is not kept, neither a saved channel's nor the new one: the view it was opened
// from comes back. A new tab starts on the first screen.
import { open, sleep, ok, done, closeAll, radio, radioKey, identity, openConversation, openCard, approveRequest, nodeCards, A_URL } from './lib.mjs';

await closeAll();
const A = await open(A_URL);
await A.send('Emulation.setDeviceMetricsOverride', { width: 412, height: 892, deviceScaleFactor: 1, mobile: true });
const J = JSON.stringify, run = Date.now().toString(36);
const reload = async () => { await A.send('Page.reload'); await A.waitFor(`document.querySelectorAll('.app-tab').length > 0`, 60000); };
/** What is on screen: the active tab, the open thread's title, the open node, the settings screen. */
const view = () => A.ev(`(() => ({ tab: document.querySelector('.app-tab.active, .app-tab[aria-current]')?.textContent.trim() ?? null,
  thread: document.querySelector('.conv-thread .conv-composer') ? document.querySelector('.conv-thread .conv-title, .conv-thread .conv-header-title, .conv-thread h2')?.textContent.trim() ?? '' : null,
  node: document.querySelector('.node-detail-bar-title')?.textContent.trim() ?? null,
  cards: document.querySelectorAll('.conv-card').length, kept: sessionStorage.getItem('rm_view') }))()`);

const R = `VR-radio-${run}`, name = `Vera ${run.slice(-4)}`, key = radioKey(R);
radio('nodeinfo', 'canon', R, name, '--short', 'VERA');
await openConversation(A, 'LongFast');
radio('text', 'canon', R, `vr hello ${run}`);
const texts = () => A.ev(`[...document.querySelectorAll('.conv-thread .conv-text')].map(e => e.textContent).filter(t => t.includes(${J(run)}))`);
const arrived = await A.waitFor(`[...document.querySelectorAll('.conv-thread .conv-text')].some(e => e.textContent.includes('vr hello ${run}'))`, 15000);
await sleep(1500); // the message is saved on this device a moment after it shows
const before = await view();
await reload();
const restored = await A.waitFor(`!!document.querySelector('.conv-thread .conv-composer') && [...document.querySelectorAll('.conv-thread .conv-text')].some(e => e.textContent.includes('vr hello ${run}'))`, 20000);
const after = await view();
ok('VR.1 a thread is open, the page is loaded again: the same thread is open, with its messages', arrived && before.thread !== null && restored && after.thread === before.thread, J([arrived, before, after, await texts()]));

await A.ev(`history.back(); true`);
const listed = await A.waitFor(`!document.querySelector('.conv-thread .conv-composer') && document.querySelectorAll('.conv-card').length > 0`, 10000);
ok('VR.2 Back from the restored thread shows the conversation list (the first screen is the step under it)', listed, J(await view()));

// A saved channel's settings page, opened from its thread.
await openConversation(A, 'LongFast');
await A.ev(`document.querySelector('[data-testid=channel-settings-button]')?.click(); true`);
const onPage = await A.waitFor(`!!document.querySelector('[data-testid=channel-send-broadcast]')`, 10000);
await reload();
const threadBack = await A.waitFor(`!!document.querySelector('.conv-thread .conv-composer') && !document.querySelector('[data-testid=channel-send-broadcast]')`, 20000);
const fromPage = await view();
ok('VR.6 a channel\'s settings page is open, the page is loaded again: the thread it was opened from is back', onPage && threadBack && fromPage.thread === before.thread, J([onPage, threadBack, fromPage]));

// A message's settings page. The radio writes first; the request is approved, and only then are there settings.
const me = await identity(A);
radio('dm', 'canon', R, me.node.slice(1), me.pub, `vr to you ${run}`);
await A.tab('Conversations');
const card = `[...document.querySelectorAll('.conv-card')].find(c => c.querySelector('.conv-title')?.textContent.trim() === ${J(name)})`;
await A.waitFor(`!!${card}`, 15000);
await A.ev(`${card}?.click(); true`);
await A.waitFor(`!!document.querySelector('[data-testid=request-approve]')`, 10000);
await approveRequest(A);
await A.ev(`document.querySelector('[data-testid=direct-settings-button]')?.click(); true`);
const onSettings = await A.waitFor(`!!document.querySelector('[data-testid=direct-mode]')`, 10000);
await reload();
const settingsBack = await A.waitFor(`!!document.querySelector('[data-testid=direct-mode]')`, 20000);
ok('VR.7 a message\'s settings page is open, the page is loaded again: the same page is open', onSettings && settingsBack, J([onSettings, settingsBack, await view()]));

// A node's details.
await nodeCards(A);
await A.ev(`[...document.querySelectorAll('.node-card')].find(c => c.innerText.includes(${J(key.node)}))?.click(); true`);
await A.waitFor(`document.querySelector('.node-detail-bar-title')?.textContent.trim() === ${J(name)}`, 10000);
await reload();
const nodeBack = await A.waitFor(`document.querySelector('.node-detail-bar-title')?.textContent.trim() === ${J(name)}`, 20000);
ok('VR.3 a node\'s details are open, the page is loaded again: the same node\'s details are open', nodeBack, J(await view()));

// A screen with a draft is not kept: the new channel page, opened from the conversation list, falls back to that list.
await A.tab('Conversations');
await A.tab('Conversations'); // the active tab: its first screen
await A.ev(`document.querySelector('[data-testid=conv-add-channel]')?.click(); true`);
const editorOpen = await A.waitFor(`!!document.querySelector('[data-testid=channel-name]')`, 10000);
await reload();
await sleep(3000);
const afterDraft = await view();
const editorBack = await A.ev(`!!document.querySelector('[data-testid=channel-name]')`);
ok('VR.4 the new channel page is open (a draft), the page is loaded again: the conversation list it was opened from is back, without the page',
  editorOpen && !editorBack && afterDraft.thread === null && afterDraft.cards > 0, J([editorOpen, editorBack, afterDraft]));

// A link starts the app in this tab, where it had kept a view: the link says where to go, and from then on views are kept again.
await openConversation(A, 'LongFast');
const link = Buffer.concat([Buffer.from([0x0a, 13, 0x12, 1, 1, 0x1a, 8]), Buffer.from('LongFast')]).toString('base64url'); // a ChannelSet: psk (the default key), name
await A.send('Page.navigate', { url: 'about:blank' });
await A.send('Page.navigate', { url: `${A_URL}#channel=${link}` });
const byLink = await A.waitFor(`!!document.querySelector('.conv-thread .conv-composer')`, 60000);
await sleep(3000);
await openCard(A, name); await sleep(500);
const moved = await view();
await reload();
const movedBack = await A.waitFor(`document.querySelector('.conv-thread .conv-title')?.textContent.trim() === ${J(name)}`, 20000);
ok('VR.8 a link started the app and the user went on to another conversation, the page is loaded again: that conversation is open', byLink && !!moved.thread?.startsWith(name) && movedBack, J([byLink, moved, await view()]));

// A new tab of the same site has kept nothing: it starts on the first screen.
const B = await open(A_URL);
const fresh = await B.ev(`({ kept: sessionStorage.getItem('rm_view'), thread: !!document.querySelector('.conv-thread .conv-composer'), node: !!document.querySelector('.node-detail-bar-title') })`);
ok('VR.5 a new tab starts on the first screen: nothing was kept for it', fresh.kept === null && !fresh.thread && !fresh.node, J(fresh));

done();
