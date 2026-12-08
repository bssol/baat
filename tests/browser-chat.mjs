// Run with Node 22+ and Chromium against disposable Baat API and client instances.
import { spawn } from 'node:child_process';
import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { randomUUID } from 'node:crypto';
import net from 'node:net';

const client = new URL(process.argv[2] ?? 'https://localhost:7242');
const api = new URL(process.argv[3] ?? 'https://localhost:7151');
const adminUser = process.env.BAAT_TEST_ADMIN_USER;
const adminPassword = process.env.BAAT_TEST_ADMIN_PASSWORD;
if (!adminUser || !adminPassword) throw Error('Set BAAT_TEST_ADMIN_USER and BAAT_TEST_ADMIN_PASSWORD for an administrator in the disposable test instance.');
// Keep admin credentials out of page scripts and use a separate HTTP session for approvals.
process.env.NODE_TLS_REJECT_UNAUTHORIZED = '0'; // Local development certificate only; test runner.
const adminLogin = await fetch(new URL('api/login', api), {
  method: 'POST', headers: { 'Content-Type': 'application/json' },
  body: JSON.stringify({ name: adminUser, password: adminPassword })
});
if (!adminLogin.ok) throw Error('Test administrator login failed: ' + adminLogin.status);
const adminCookie = adminLogin.headers.getSetCookie().map(c => c.split(';')[0]).join('; ');
async function approve(username, name) {
  const response = await fetch(new URL('api/admin/users', api), { headers: { Cookie: adminCookie } });
  if (!response.ok) throw Error('Could not list accounts for approval.');
  const user = (await response.json()).find(u => u.userName === username);
  if (!user) throw Error('Registered test account was not found.');
  const updated = await fetch(new URL('api/admin/users/' + user.id, api), {
    method: 'PUT', headers: { Cookie: adminCookie, 'Content-Type': 'application/json' },
    body: JSON.stringify({ name, accountStatus: 'Active', isAdmin: false })
  });
  if (!updated.ok) throw Error('Test account approval failed: ' + updated.status);
}
const screenshots = process.env.BAAT_SCREENSHOT_DIR;
const profile = await mkdtemp(path.join(tmpdir(), 'baat-browser-test-'));
const browserPath = process.env.BAAT_BROWSER_PATH ?? process.env.EDGE_PATH ??
  'C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe';
const browserProcess = spawn(browserPath,
  ['--headless', '--disable-gpu', '--disable-http2', '--use-fake-device-for-media-stream', '--autoplay-policy=no-user-gesture-required', '--no-first-run', '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'],
  { windowsHide: true, stdio: 'ignore' });
let browserError;
browserProcess.on('error', error => browserError = error);
const pause = ms => new Promise(r => setTimeout(r, ms));
async function until(label, fn) {
  for (let i = 0; i < 180; i++) {
    if (browserError) throw browserError;
    const result = await fn();
    if (result) return result;
    await pause(200);
  }
  throw Error('Browser condition timed out: ' + label);
}
function assert(condition, message) {
  if (!condition) throw Error(message);
}

let offline = false;
const sockets = new Set();
const proxy = net.createServer(clientSocket => {
  if (offline) { clientSocket.destroy(); return; }
  const serverSocket = net.connect(Number(api.port), api.hostname);
  sockets.add(clientSocket);
  clientSocket.pipe(serverSocket).pipe(clientSocket);
  clientSocket.on('close', () => { sockets.delete(clientSocket); serverSocket.destroy(); });
  serverSocket.on('close', () => clientSocket.destroy());
  serverSocket.on('error', () => clientSocket.destroy());
  clientSocket.on('error', () => serverSocket.destroy());
});
await new Promise(r => proxy.listen(0, '127.0.0.1', r));
const proxiedApi = new URL(api);
proxiedApi.port = proxy.address().port;

let ws;
const failNextUpload = new Set();
const audioDownloadHeaders = [];
try {
  const port = await until('debugger', async () =>
    (await readFile(path.join(profile, 'DevToolsActivePort'), 'utf8').catch(() => '')).split(/\r?\n/)[0]);
  const version = await (await fetch('http://127.0.0.1:' + port + '/json/version')).json();
  ws = new WebSocket(version.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  let id = 0;
  const pending = new Map(), overrides = new Set(), browserEvents = [];
  ws.onmessage = event => {
    const msg = JSON.parse(event.data);
    if (pending.has(msg.id)) {
      pending.get(msg.id)(msg);
      pending.delete(msg.id);
    } else if (msg.method === 'Runtime.consoleAPICalled' && msg.params.type === 'error') {
      browserEvents.push(msg.params.args.map(arg => arg.value ?? arg.description));
    } else if (msg.method === 'Network.loadingFailed') {
      browserEvents.push(['Request failed', msg.params.errorText]);
    } else if (msg.method === 'Network.responseReceived' && msg.params.response.url.includes('/attachments/') && msg.params.response.url.includes('download=true')) {
      audioDownloadHeaders.push(msg.params.response.headers);
    } else if (msg.method === 'Runtime.exceptionThrown' ||
      (msg.method === 'Network.responseReceived' && msg.params.response.url.includes('/chat-hub'))) {
      browserEvents.push(msg.method === 'Runtime.exceptionThrown' ? msg.params.exceptionDetails.exception?.description ?? msg.params.exceptionDetails.text :
        [msg.params.response.url, msg.params.response.status]);
    } else if (msg.method === 'Fetch.requestPaused' && failNextUpload.delete(msg.sessionId)) {
      call('Fetch.fulfillRequest', {
        requestId: msg.params.requestId, responseCode: 503,
        body: Buffer.from('Temporary test upload failure').toString('base64')
      }, msg.sessionId).catch(error => browserError = error);
    } else if (msg.method === 'Fetch.requestPaused' && overrides.has(msg.sessionId)) {
      call('Fetch.fulfillRequest', {
        requestId: msg.params.requestId,
        responseCode: 200,
        responseHeaders: [{ name: 'Content-Type', value: 'application/json' }],
        body: Buffer.from(JSON.stringify({ ApiBaseUrl: proxiedApi.href })).toString('base64')
      }, msg.sessionId).catch(error => browserError = error);
    } else if (msg.method === 'Fetch.requestPaused') {
      call('Fetch.continueRequest', { requestId: msg.params.requestId }, msg.sessionId).catch(error => browserError = error);
    }
  };
  async function call(method, params = {}, sessionId) {
    const n = ++id;
    const reply = new Promise(r => pending.set(n, r));
    ws.send(JSON.stringify({ id: n, method, params, sessionId }));
    const msg = await reply;
    if (msg.error) throw Error(JSON.stringify(msg.error));
    return msg.result;
  }

  async function tab(name, useProxy = false) {
    const { browserContextId } = await call('Target.createBrowserContext');
    const { targetId } = await call('Target.createTarget', { url: 'about:blank', browserContextId });
    const { sessionId } = await call('Target.attachToTarget', { targetId, flatten: true });
    await call('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false }, sessionId);
    await call('Emulation.setFocusEmulationEnabled', { enabled: true }, sessionId);
    await call('Runtime.enable', {}, sessionId);
    await call('Network.enable', {}, sessionId);
    if (useProxy) {
      overrides.add(sessionId);
      await call('Fetch.enable', { patterns: [{ urlPattern: new URL('appsettings.json', client).href }] }, sessionId);
    }
    await call('Page.navigate', { url: client.href }, sessionId);
    const js = async expression => {
      const response = await call('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true }, sessionId);
      if (response.exceptionDetails) throw Error(response.exceptionDetails.exception?.description ?? response.exceptionDetails.text);
      return response.result.value;
    };
    const button = label => js('(Array.from(document.querySelectorAll("button")).find(b => (b.getAttribute("aria-label") ?? b.textContent.trim()) === '
      + JSON.stringify(label) + '))?.click()');
    const fill = (selector, value) => js('(() => {const e = document.querySelector(' + JSON.stringify(selector) + '); '
      + 'if (e.isContentEditable) e.textContent = ' + JSON.stringify(value) + '; else e.value = '
      + JSON.stringify(value) + '; for (const t of ["input", "change"]) e.dispatchEvent(new Event(t, {bubbles: true})); })()');
    const chatItem = (chat, selector = '') => 'Array.from(document.querySelectorAll(".item")).find(e => e.querySelector(".item-title")?.textContent === '
      + JSON.stringify(chat) + ')' + selector;
    try {
      await until(name + ' sign-in form', () => js('!!document.querySelector(".signin input")'));
    } catch (error) {
      console.error(await js('({ url: location.href, title: document.title, text: document.body?.innerText.slice(0, 500) })'));
      console.error(JSON.stringify(browserEvents.slice(-12)));
      throw error;
    }
    const pass = 'Aa1!' + randomUUID();
    const username = name + '-' + randomUUID().slice(0, 6);
    await button('Create account');
    await until('registration name input', () => js('!!document.querySelector("[autocomplete=name]")'));
    await fill('[autocomplete=name]', name);
    await fill('[autocomplete=username]', username);
    await fill('[type=password]', pass);
    await button('Request account');
    await until('pending approval notice', () => js('document.querySelector(".signin [role=status]")?.textContent.includes("submitted")'));
    await approve(username, name);
    await fill('[type=password]', pass);
    await button('Sign in');
    try {
      await until(name + ' connected', async () => {
        const error = await js('document.querySelector(".login-error")?.textContent');
        if (error) throw Error(error);
        return js('!!document.querySelector(".connection.online")');
      });
    } catch (error) {
      console.error(await js('({ url: location.href, title: document.title, text: document.body?.innerText.slice(0, 1800) })'));
      console.error(JSON.stringify(browserEvents.slice(-12)));
      throw error;
    }
    const profileResponse = await js(`(async () => {
      const response = await fetch(new URL('api/profile', ${JSON.stringify(useProxy ? proxiedApi.href : api.href)}), {
        method: 'PUT', credentials: 'include', headers: {'Content-Type': 'application/json'},
        body: JSON.stringify({name: ${JSON.stringify(name)}, status: 2})
      });
      return response.ok;
    })()`);
    assert(profileResponse, 'Could not configure demo display name: ' + name);
    return {
      js, button, fill, sessionId, browserContextId, name, username, pass,
      hasChat: chat => js('!!(' + chatItem(chat) + ')'),
      openChat: chat => js(chatItem(chat, '?.click()')),
      unread: chat => js('Number(' + chatItem(chat, '?.querySelector(".unread-count")?.textContent') + ' ?? 0)'),
      screenshot: async name => {
        if (!screenshots) return;
        const { data } = await call('Page.captureScreenshot', { format: 'png' }, sessionId);
        await writeFile(path.join(screenshots, name + '.png'), Buffer.from(data, 'base64'));
      }
    };
  }

  const suffix = randomUUID().slice(0, 6);
  const a = await tab('Wali');
  const b = await tab('Ali', true);
  const containsMessage = (tab, text) => tab.js('document.querySelector(".messages")?.innerText.includes(' + JSON.stringify(text) + ')');
  const send = async (tab, text) => {
    await until('composer for ' + tab.name, () => tab.js('document.querySelector(".message-editor")?.dataset.ready === "true" && document.querySelector(".message-editor")?.contentEditable === "true"'));
    await tab.fill('.composer [role=textbox]', text);
    await until('send enabled', () => tab.js('!document.querySelector(".send-button").disabled'));
    await tab.button('Send');
    await until('message posted', () => containsMessage(tab, text));
    await until('composer cleared', () => tab.js('!document.querySelector(".message-editor")?.textContent && document.querySelector(".message-editor")?.contentEditable === "true"'));
  };
  const paste = async (tab, text, html = '') => {
    await until('composer ready for paste', () => tab.js('document.querySelector(".message-editor")?.dataset.ready === "true" && document.querySelector(".message-editor")?.contentEditable === "true"'));
    return tab.js('(() => { const editor = document.querySelector(".message-editor"); editor.focus(); '
    + 'const range = document.createRange(); range.selectNodeContents(editor); range.collapse(false); '
    + 'const selection = getSelection(); selection.removeAllRanges(); selection.addRange(range); '
    + 'const data = new DataTransfer(); data.setData("text/plain", ' + JSON.stringify(text) + '); '
    + 'data.setData("text/html", ' + JSON.stringify(html) + '); '
    + 'editor.dispatchEvent(new ClipboardEvent("paste", {bubbles:true, cancelable:true, clipboardData:data})); })()');
  };

  await a.button('My profile');
  await until('profile editor', () => a.js('!!document.querySelector("#profile-title")'));
  await a.fill('.people-dialog input:not([readonly])', 'Wali Updated');
  await a.fill('.people-dialog select', '3');
  await a.button('Save profile');
  await until('profile editor saved', () => a.js('!document.querySelector("#profile-title")'));
  await until('updated display name and Away status reach contacts', () => b.js(`(async () => (await (await fetch(new URL('api/contacts', ${JSON.stringify(proxiedApi.href)}), {credentials:'include'})).json()).some(u=>u.name==='Wali Updated' && u.status===3))()`));
  await a.button('My profile');
  await until('profile editor reopened', () => a.js('document.querySelector(".people-dialog input:not([readonly])")?.value === "Wali Updated"'));
  await a.fill('.people-dialog input:not([readonly])', a.name);
  await a.fill('.people-dialog select', '2');
  await a.button('Save profile');
  await until('profile restored', () => a.js('!document.querySelector("#profile-title")'));
  console.log('Profile editing, persistence and live Away status passed.');

  await a.button('Add to Direct Messages');
  await until('Ali in contacts', () => a.js('[...document.querySelectorAll("select option")].some(o=>o.text === ' + JSON.stringify(b.name) + ')'));
  await a.js('(() => {const s = document.querySelector("select"); s.value = [...s.options].find(o => o.text === '
    + JSON.stringify(b.name) + ').value; s.dispatchEvent(new Event("change", {bubbles: true}));})()');
  await a.button('Open');
  const firstMessage = 'Hey Ali, can you check the latest draft?';
  await send(a, firstMessage);
  await until('unread badge on the unopened DM', async () => await b.unread(a.name) === 1);
  await until('sender sees delivery acknowledgment', () => a.js('document.querySelector(".receipt-status")?.textContent.includes("Delivered")'));
  assert(await b.js('document.querySelector(".toast-card")?.innerText.includes(' + JSON.stringify(firstMessage) + ')'), 'Incoming toast was missing.');
  await call('Page.reload', {}, b.sessionId);
  await until('unread survives reload', async () => await b.unread(a.name) === 1);
  await b.openChat(a.name);
  await until('opening the DM shows the message', () => containsMessage(b, firstMessage));
  await until('opening the DM clears the unread badge', async () => await b.unread(a.name) === 0);

  await until('sender sees read acknowledgment', () => a.js('document.querySelector(".receipt-status")?.textContent.includes("Read")'));
  console.log('Delivered and read status updated live in the sender view.');
  await send(b, 'Yes, the new layout looks good.');
  await until('live reply with both chats open', () => containsMessage(a, 'Yes, the new layout looks good.'));
  await send(a, 'Great. I’ll share the final version this afternoon. 😀');
  await until('live update in the other direction', () => containsMessage(b, 'Great. I’ll share the final version this afternoon. 😀'));

  // Real MediaRecorder encoding with Chromium's synthetic microphone, never the user's microphone.
  await until('voice recorder ready', () => a.js(`!document.querySelector('[aria-label="Record voice note"]').disabled`));
  await call('Browser.setPermission', {permission:{name:'microphone'}, setting:'denied', origin:client.origin, browserContextId:a.browserContextId});
  await a.button('Record voice note');
  await until('denied microphone feedback', () => a.js('document.querySelector(".voice-error")?.textContent.includes("denied")'));
  await a.button('Dismiss recording error');
  await call('Browser.grantPermissions', {origin:client.origin, browserContextId:a.browserContextId, permissions:['audioCapture']});
  await a.js(`window.testTracks = []; window.testGetUserMedia = navigator.mediaDevices.getUserMedia.bind(navigator.mediaDevices);
    navigator.mediaDevices.getUserMedia = async options => { const stream = await window.testGetUserMedia(options); window.testTracks.push(...stream.getTracks()); return stream; };`);
  await a.button('Record voice note');
  await until('recording timer advances', () => a.js('document.querySelector(".voice-summary time")?.textContent === "0:01"'));
  assert(!await b.js('!!document.querySelector(".voice-message")'), 'Voice note sent before review.');
  await a.screenshot('baat-voice-recording');
  await a.button('Stop recording');
  await until('voice note preview', () => a.js('!!document.querySelector(".voice-preview") && document.querySelector(".voice-preview").readyState >= 2'));
  assert(await a.js('window.testTracks.every(t => t.readyState === "ended")'), 'Microphone stayed active after Stop.');
  await a.js('document.querySelector(".voice-preview").play()');
  await until('local preview plays', () => a.js('document.querySelector(".voice-preview").currentTime > .05'));
  await a.js('document.querySelector(".voice-preview").pause()');
  await a.screenshot('baat-voice-preview');
  await call('Emulation.setDeviceMetricsOverride', {width:390, height:844, deviceScaleFactor:1, mobile:true}, a.sessionId);
  assert(await a.js('document.documentElement.scrollWidth === 390 && document.querySelector(".voice-panel").getBoundingClientRect().width <= 390'), 'Voice preview overflowed on mobile.');
  await a.screenshot('baat-voice-preview-mobile');
  await call('Emulation.setDeviceMetricsOverride', {width:1440, height:900, deviceScaleFactor:1, mobile:false}, a.sessionId);
  await call('Fetch.enable', {patterns:[{urlPattern:'*api/conversations/*/attachment'}]}, a.sessionId);
  failNextUpload.add(a.sessionId);
  await a.button('Send voice note');
  await until('failed voice upload remains retryable', () => a.js('!!document.querySelector(".feedback-card.error") && !!document.querySelector(".voice-preview") && ![...document.querySelectorAll("button")].find(b => b.textContent === "Send voice note")?.disabled'));
  assert(!await b.js('!!document.querySelector(".voice-message")'), 'Failed upload created a message.');
  await a.button('Dismiss error');
  await call('Fetch.disable', {}, a.sessionId);
  await a.button('Send voice note');
  await until('voice note delivered live', () => b.js('document.querySelector(".voice-message audio")?.readyState >= 2'));
  await until('sent recording cleared', () => a.js('!document.querySelector(".voice-preview")'));
  await b.js('document.querySelector(".voice-message audio").play()');
  await until('receiver can play voice note', () => b.js('document.querySelector(".voice-message audio").currentTime > .05'));
  await b.js('document.querySelector(".voice-message audio").pause()');
  const voiceResponse = await b.js(`(async () => {
    const audio = document.querySelector('.voice-message audio');
    const response = await fetch(audio.src, {credentials:'include', headers:{Range:'bytes=0-31'}});
    const download = await fetch(document.querySelector('.voice-download').href, {credentials:'include'});
    return {status:response.status, type:response.headers.get('Content-Type'), bytes:(await response.arrayBuffer()).byteLength,
      downloadStatus:download.status, downloadBytes:(await download.arrayBuffer()).byteLength};
  })()`);
  assert(voiceResponse.status === 206 && voiceResponse.type.startsWith('audio/webm') && voiceResponse.bytes === 32 &&
    voiceResponse.downloadStatus === 200 && voiceResponse.downloadBytes > 100 &&
    audioDownloadHeaders.some(headers => Object.entries(headers).some(([name, value]) => name.toLowerCase() === 'content-disposition' && value.startsWith('attachment'))),
    'Audio range playback or download headers were incorrect: ' + JSON.stringify(voiceResponse));
  await b.screenshot('baat-voice-message');
  await call('Emulation.setDeviceMetricsOverride', {width:390, height:844, deviceScaleFactor:1, mobile:true}, b.sessionId);
  assert(await b.js('document.documentElement.scrollWidth === 390 && document.querySelector(".voice-message audio").getBoundingClientRect().right <= 390'), 'Voice message overflowed on mobile.');
  await b.screenshot('baat-voice-message-mobile');
  await call('Emulation.setDeviceMetricsOverride', {width:1440, height:900, deviceScaleFactor:1, mobile:false}, b.sessionId);
  await call('Page.reload', {}, b.sessionId);
  await until('voice chat after reload', () => b.hasChat(a.name));
  await b.openChat(a.name);
  await until('voice note history survives reload', () => b.js('document.querySelector(".voice-message audio")?.readyState >= 2'));

  const voiceCount = await a.js('document.querySelectorAll(".voice-message").length');
  await a.button('Record voice note');
  await until('cancelable recording', () => a.js('document.querySelector(".voice-summary")?.textContent.includes("Recording")'));
  await a.button('Cancel');
  await until('cancel releases microphone', () => a.js('!document.querySelector(".voice-panel") && window.testTracks.every(t => t.readyState === "ended")'));
  assert(await a.js('document.querySelectorAll(".voice-message").length') === voiceCount, 'Canceled recording was uploaded.');

  await a.button('Record voice note');
  await until('recording before chat switch', () => a.js('document.querySelector(".voice-summary")?.textContent.includes("Recording")'));
  await a.button('Baat inbox');
  await until('leaving chat releases microphone', () => a.js('!document.querySelector(".voice-panel") && window.testTracks.every(t => t.readyState === "ended")'));
  await a.openChat(b.name);
  await until('voice controls ready after chat switch', () => a.js(`!document.querySelector('[aria-label="Record voice note"]')?.disabled`));

  await a.js(`window.trackedGetUserMedia = navigator.mediaDevices.getUserMedia;
    navigator.mediaDevices.getUserMedia = () => new Promise(resolve => { window.finishTestPermission = resolve; });`);
  await a.button('Record voice note');
  await until('pending microphone permission', () => a.js('document.querySelector(".voice-summary")?.textContent.includes("Waiting for microphone")'));
  await a.button('Cancel');
  await a.js(`(async () => { const stream = await window.testGetUserMedia({audio:true}); window.testTracks.push(...stream.getTracks()); window.finishTestPermission(stream); })()`);
  await until('late permission releases unused microphone', () => a.js('!document.querySelector(".voice-panel") && window.testTracks.every(t => t.readyState === "ended")'));
  await a.js('navigator.mediaDevices.getUserMedia = window.trackedGetUserMedia');

  await a.js(`(async () => { const m = await import('./voice-notes.js');
    window.limitRecorder = m.create({invokeMethodAsync:async (_, state) => { window.limitState = state; }}, 10*1024*1024, 1);
    await window.limitRecorder.start(); })()`);
  await until('recording duration limit stops automatically', () => a.js('window.limitState?.phase === "ready" && window.limitState.seconds === 1 && window.testTracks.every(t => t.readyState === "ended")'));
  await a.js('window.limitRecorder.dispose()');
  await a.js(`(async () => { const m = await import('./voice-notes.js');
    window.sizeRecorder = m.create({invokeMethodAsync:async (_, state) => { window.sizeState = state; }}, 64, 300);
    await window.sizeRecorder.start(); })()`);
  await until('oversized recording releases microphone', () => a.js('window.sizeState?.phase === "idle" && window.sizeState.error?.includes("too large") && window.testTracks.every(t => t.readyState === "ended")'));
  await a.js('window.sizeRecorder.dispose()');
  const invalidVoiceStatus = await a.js(`(async () => {
    const base = ${JSON.stringify(api.href)};
    const chats = await (await fetch(new URL('api/chats', base), {credentials:'include'})).json();
    const chat = chats.find(c => c.name === ${JSON.stringify(b.name)});
    return (await fetch(new URL('api/conversations/' + chat.id + '/attachment', base), {credentials:'include', method:'POST',
      headers:{'X-File-Name':'voice-note-invalid.webm', 'X-Voice-Note':'true', 'Content-Type':'audio/webm'}, body:'not audio'})).status;
  })()`);
  assert(invalidVoiceStatus === 400, 'Server accepted a bogus voice note.');
  console.log('Voice notes passed microphone denial, real encoding, stop/preview/playback, retry after failed upload, live delivery, range playback, downloads, persisted history, cancel and chat-switch cleanup.');
  console.log('Mobile voice layout, late permission cleanup, automatic recording limits and invalid audio rejection passed.');

  await a.fill('.message-editor', 'Keyboard line one');
  await a.js('(() => { const editor = document.querySelector(".message-editor"); editor.focus(); const range = document.createRange(); range.selectNodeContents(editor); range.collapse(false); getSelection().removeAllRanges(); getSelection().addRange(range); })()');
  await call('Input.dispatchKeyEvent', {type:'keyDown', key:'Enter', code:'Enter', windowsVirtualKeyCode:13, modifiers:8, text:'\r'}, a.sessionId);
  await call('Input.dispatchKeyEvent', {type:'keyUp', key:'Enter', code:'Enter', windowsVirtualKeyCode:13, modifiers:8}, a.sessionId);
  await call('Input.insertText', {text:'Keyboard line two'}, a.sessionId);
  assert(!await containsMessage(b, 'Keyboard line one'), 'Shift+Enter sent the draft.');
  assert(await a.js('document.querySelector(".message-editor").innerText.includes("\\n")'), 'Shift+Enter did not create a new line.');
  await call('Input.dispatchKeyEvent', {type:'keyDown', key:'Enter', code:'Enter', windowsVirtualKeyCode:13}, a.sessionId);
  await call('Input.dispatchKeyEvent', {type:'keyUp', key:'Enter', code:'Enter', windowsVirtualKeyCode:13}, a.sessionId);
  await until('Enter sends multiline draft', () => containsMessage(b, 'Keyboard line two'));

  // Clipboard formatting is kept in the editor, live updates and persisted history.
  await paste(a, 'Formatting check\nBold and italic\nFirst item',
    '<style>.copied { color: #b12345; font-size: 15pt; }</style><p class="copied">Formatting check</p>' +
    '<p><strong>Bold</strong> and <em>italic</em> <u>underline</u> <a href="https://example.com">link</a></p>' +
    '<ul><li>First item</li></ul><script>window.pasteExecuted = true</script>' +
    '<img src=x onerror="window.pasteExecuted = true"><a href="javascript:alert(1)">unsafe link</a>');
  await until('formatted preview', () => a.js('!!document.querySelector(".message-editor strong")'));
  assert(await a.js('getComputedStyle(document.querySelector(".message-editor p")).color === "rgb(177, 35, 69)"'), 'Copied class color was lost.');
  await a.button('Send');
  await until('formatted live message', () => b.js('[...document.querySelectorAll(".message-bubble")].some(e => e.textContent.includes("Formatting check") && e.querySelector("strong") && e.querySelector("em") && e.querySelector("u") && e.querySelector("li"))'));
  assert(await b.js('!window.pasteExecuted && !document.querySelector(".message-bubble script, .message-bubble [onerror], .message-bubble a[href^=javascript]")'), 'Unsafe clipboard HTML survived.');
  await call('Page.reload', {}, b.sessionId);
  await until('formatted chat after reload', () => b.hasChat(a.name));
  await b.openChat(a.name);
  await until('formatted history after reload', () => b.js('[...document.querySelectorAll(".message-bubble")].some(e => e.textContent.includes("Formatting check") && e.querySelector("strong"))'));

  const rows49 = Array.from({length:49}, (_, i) => [i === 0 ? 'Boundary49' : 'Name ' + i, i === 0 ? 'Value' : String(i), i === 7 ? '' : 'cell']);
  await paste(a, rows49.map(row => row.join('\t')).join('\r\n') + '\r\n');
  await until('49-row table preview', () => a.js('document.querySelectorAll(".message-editor tr").length === 49'));
  assert(await a.js(`!document.querySelector('[aria-label="Remove pasted attachment"]')`), '49 rows became a file.');
  await a.button('Send');
  await until('49-row live table', () => b.js('[...document.querySelectorAll(".message-bubble")].some(e => e.textContent.includes("Boundary49") && e.querySelectorAll("tr").length === 49 && e.querySelectorAll("tr")[7].children[2].textContent === "")'));

  await paste(a, 'Name,Notes\r\nCSV check,"Comma, quote ""and""\nnew line"\r\n');
  await until('quoted CSV preview', () => a.js('document.querySelectorAll(".message-editor tr").length === 2 && document.querySelectorAll(".message-editor tr")[1].children[1].textContent === \'Comma, quote "and"\\nnew line\''));
  await a.button('Send');
  await until('quoted CSV live table', () => b.js('[...document.querySelectorAll(".message-bubble")].some(e => e.textContent.includes("CSV check") && e.querySelector("table"))'));

  const rows50 = Array.from({length:50}, (_, i) => ['Boundary50-' + i, i === 4 ? 'Comma, quote "and"\nnew line' : 'value ' + i, '']);
  const csv50 = rows50.map(row => row.map(cell => '"' + cell.replace(/"/g, '""') + '"').join(',')).join('\r\n') + '\r\n';
  await paste(a, csv50);
  await until('50 rows staged as attachment', () => a.js(`!!document.querySelector('[aria-label="Remove pasted attachment"]') && document.querySelector('.file-chip')?.textContent.includes('50 rows')`));
  await a.screenshot('baat-pasted-file');
  assert(await a.js('!document.querySelector(".message-editor table") && !document.querySelector(".message-editor").textContent'), '50 rows remained in the message body.');
  await a.button('Send');
  await until('CSV file delivered live', async () => {
    const failure = await a.js('document.querySelector(".feedback-card.error")?.innerText');
    if (failure) throw Error('CSV upload failed: ' + failure);
    const result = await b.js('[...document.querySelectorAll("a.attachment")].some(e => e.textContent.includes("pasted-data-") && e.textContent.includes(".csv"))');
    if (!result && browserEvents.some(e => Array.isArray(e) && e.some(x => String(x).includes('Unhandled exception'))))
      throw Error(JSON.stringify(browserEvents.slice(-5)));
    return result;
  });
  const downloadedRows = await b.js('(async () => { const anchor = [...document.querySelectorAll("a.attachment")].find(e => e.textContent.includes("pasted-data-")); '
    + 'const content = await (await fetch(anchor.href, {credentials:"include"})).text(); '
    + 'return (await import("./chat-composer.js")).parseDelimited(content, ","); })()');
  assert(JSON.stringify(downloadedRows) === JSON.stringify(rows50), 'CSV attachment changed copied values or empty cells.');
  await until('pasted attachment cleared after upload', () => a.js(`!document.querySelector('[aria-label="Remove pasted attachment"]')`));

  const parserChecks = await a.js('(async () => { const m = await import("./chat-composer.js"); return ['
    + 'm.detectRows("Id   Name\\n---- ----------\\n1    SQL check\\n(1 row affected)"),'
    + 'm.detectRows("Id;Name\\n1;Semicolon"),'
    + 'm.detectRows("ordinary prose\\nwith a new line"),'
    + 'm.readClipboard("<table>" + Array.from({length:50}, (_,i)=>"<tr><td>HTML50-"+i+"</td></tr>").join("") + "</table>", "").rows.length'
    + ']; })()');
  assert(parserChecks[0]?.[1]?.[1] === 'SQL check' && parserChecks[1]?.[1]?.[1] === 'Semicolon' && parserChecks[2] === null && parserChecks[3] === 50, 'SQL/CSV/HTML parsing checks failed.');
  await paste(a, 'Remove me\tValue\n1\t2');
  await until('removable table', () => a.js('!!document.querySelector(".message-editor table")'));
  await a.fill('.message-editor', '');
  await paste(a, csv50);
  await until('removable pasted attachment', () => a.js(`!!document.querySelector('[aria-label="Remove pasted attachment"]')`));
  await a.button('Remove pasted attachment');
  await until('attachment removal disables send', () => a.js(`!document.querySelector('[aria-label="Remove pasted attachment"]') && document.querySelector('.send-button').disabled`));

  await call('Page.reload', {}, b.sessionId);
  await until('table chat after reload', () => b.hasChat(a.name));
  await b.openChat(a.name);
  await until('table history survives reload', () => b.js('[...document.querySelectorAll(".message-bubble")].some(e => e.textContent.includes("Boundary49") && e.querySelectorAll("tr").length === 49)'));
  await call('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true }, b.sessionId);
  assert(await b.js('document.documentElement.scrollWidth === 390'), 'Pasted tables overflowed the mobile page.');
  await b.screenshot('baat-mobile-table');
  await call('Emulation.setDeviceMetricsOverride', { width: 1440, height: 900, deviceScaleFactor: 1, mobile: false }, b.sessionId);
  console.log('Rich clipboard formatting, unsafe HTML removal, 49-row tables, 50-row CSV attachments, quoted CSV values, SQL parsing and persisted table history passed.');
  await a.screenshot('baat-desktop');

  await call('Browser.grantPermissions', { origin: client.origin, browserContextId: b.browserContextId,
    permissions: ['notifications'] });
  await until('notification service worker', () => b.js('(async () => !!(await navigator.serviceWorker.getRegistration())?.active)()'));
  await b.button('Enable desktop notifications');
  await until('notifications enabled', () => b.js('!!document.querySelector("[aria-label=\\"Turn off desktop notifications\\"]")'));
  await b.js('Object.defineProperty(document, "hasFocus", { configurable: true, value: () => false }); window.dispatchEvent(new Event("blur"));');
  await send(a, 'I’ve shared an updated draft.');
  await until('background desktop notification', () => b.js('(async () => (await (await navigator.serviceWorker.getRegistration()).getNotifications())' +
    '.some(alert => alert.body === "New message in Wali" || alert.body.startsWith("New message in Wali-")))()'));
  await until('background open conversation stays unread', async () => await b.unread(a.name) === 1);
  await b.js('delete document.hasFocus; window.dispatchEvent(new Event("focus"));');
  await until('returning to the active thread marks it read', async () => await b.unread(a.name) === 0);
  await b.button('Turn off desktop notifications');
  await until('notifications disabled', () => b.js('!!document.querySelector("[aria-label=\\"Enable desktop notifications\\"]")'));
  await b.button('Dismiss status');

  await a.js("(() => {const input = document.querySelector('.file-picker input'); const data = new DataTransfer();" +
    "data.items.add(new File([Uint8Array.from(atob('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jRZkAAAAASUVORK5CYII='), c => c.charCodeAt(0))], " +
    "'tiny.png', {type:'image/png'})); input.files=data.files; input.dispatchEvent(new Event('change',{bubbles:true}));})()");
  await until('attachment selected', () => a.js('document.querySelector(".file-chip")?.innerText.includes("tiny.png")'));
  await a.button('Send');
  await until('live image attachment from the API origin', () => b.js('document.querySelector(".image-preview img")?.naturalWidth === 1'));
  await b.js('document.querySelector(".image-preview").click()');
  assert(await b.js('!!document.querySelector(".lightbox img")'), 'Image preview did not open.');
  await b.button('Close');

  const rowSelector = id => '[data-message-id="' + id + '"]';
  const rowButton = (tab, id, label) => tab.js('document.querySelector(' + JSON.stringify(rowSelector(id) + ' [aria-label="' + label + '"]') + ')?.click()');
  const rowHas = (tab, id, selector) => tab.js('!!document.querySelector(' + JSON.stringify(rowSelector(id) + ' ' + selector) + ')');
  const rowText = (tab, id) => tab.js('document.querySelector(' + JSON.stringify(rowSelector(id)) + ')?.innerText');
  const editApi = (tab, base, chatId, id, content, richContent = null, expectedUpdatedAt = null) =>
    tab.js(`(async () => { const response = await fetch(new URL(${JSON.stringify('api/conversations/' + chatId + '/messages/' + id)}, ${JSON.stringify(base)}),
      {method:'PATCH', credentials:'include', headers:{'Content-Type':'application/json'},
      body:JSON.stringify(${JSON.stringify({content, richContent, expectedUpdatedAt})})});
      const body=await response.text(); return {status:response.status, body:body ? JSON.parse(body) : null}; })()`);

  await send(a, 'Message editing original');
  const editableId = await a.js('[...document.querySelectorAll(".message-row")].find(e => e.querySelector(".message-bubble")?.textContent.includes("Message editing original")).dataset.messageId');
  const dmId = await a.js(`(async () => (await (await fetch(new URL('api/chats', ${JSON.stringify(api.href)}), {credentials:'include'})).json()).find(c=>c.name===${JSON.stringify(b.name)}).id)()`);
  await until('editable message delivered', () => containsMessage(b, 'Message editing original'));
  assert(!await rowHas(b, editableId, '.message-actions'), 'Receiver can see sender edit/delete actions.');
  const deniedEdit = await editApi(b, proxiedApi.href, dmId, editableId, 'Not my message');
  const deniedDelete = await b.js(`(async () => (await fetch(new URL(${JSON.stringify('api/conversations/' + dmId + '/messages/' + editableId)}, ${JSON.stringify(proxiedApi.href)}), {method:'DELETE', credentials:'include'})).status)()`);
  assert(deniedEdit.status === 404 && deniedDelete === 404, 'API permitted changing another sender\'s message.');

  await a.fill('.message-editor', 'Unsent draft stays here');
  await rowButton(a, editableId, 'Edit message');
  await until('inline editor initialized', () => a.js('document.querySelector(".edit-input")?.dataset.ready === "true"'));
  await a.fill('.edit-input', 'Canceled edit');
  await a.js('document.querySelector(".message-edit button[type=button]").click()');
  await until('cancel restores message', () => rowHas(a, editableId, '.message-bubble'));
  assert((await rowText(a, editableId)).includes('Message editing original'), 'Cancel saved the edit.');
  assert(await a.js('document.querySelector(".message-editor").textContent === "Unsent draft stays here"'), 'Editing changed the unsent composer draft.');

  await call('Emulation.setDeviceMetricsOverride', {width:390, height:844, deviceScaleFactor:1, mobile:true}, a.sessionId);
  await rowButton(a, editableId, 'Edit message');
  await until('formatted editor ready', () => a.js('document.querySelector(".edit-input")?.dataset.ready === "true"'));
  await a.fill('.edit-input', '');
  await a.js(`(() => { const e=document.querySelector('.edit-input'); e.focus(); const data=new DataTransfer();
    data.setData('text/plain','Edited bold message'); data.setData('text/html','<p><strong>Edited bold message</strong> <em>kept formatting</em></p>');
    e.dispatchEvent(new ClipboardEvent('paste',{bubbles:true,cancelable:true,clipboardData:data})); })()`);
  await until('mobile edit actions visible', () => a.js('(() => { const b=document.querySelector(".save-edit")?.getBoundingClientRect(); const list=document.querySelector(".messages").getBoundingClientRect(); return b && b.bottom <= list.bottom + 1 && b.top >= list.top; })()'));
  assert(await a.js('document.documentElement.scrollWidth === 390'), 'Message editor overflowed on mobile.');
  await a.screenshot('baat-edit-message-mobile');
  await call('Fetch.enable', {patterns:[{urlPattern:'*api/conversations/*/messages/*'}]}, a.sessionId);
  failNextUpload.add(a.sessionId);
  await a.button('Save changes');
  await until('failed edit remains retryable', () => a.js('!!document.querySelector(".feedback-card.error") && !!document.querySelector(".edit-input strong") && !document.querySelector(".save-edit").disabled'));
  await a.button('Dismiss error');
  await call('Fetch.disable', {}, a.sessionId);
  await a.button('Save changes');
  await until('formatted edit delivered live', async () => await rowHas(b, editableId, 'strong') && (await rowText(b, editableId)).includes('Edited bold message'));
  await call('Emulation.setDeviceMetricsOverride', {width:1440, height:900, deviceScaleFactor:1, mobile:false}, a.sessionId);
  assert(await rowHas(b, editableId, '.edited-label'), 'Edited indicator is missing.');
  assert(await a.js('document.querySelector(".message-editor").textContent === "Unsent draft stays here"'), 'Saving changed the unsent draft.');
  await a.fill('.message-editor', '');

  await rowButton(a, editableId, 'Edit message');
  await until('stale editor ready', () => a.js('document.querySelector(".edit-input")?.dataset.ready === "true"'));
  await a.fill('.edit-input', 'Stale edit must not win');
  const editVersion = await a.js(`(async () => (await (await fetch(new URL(${JSON.stringify('api/history/' + dmId)}, ${JSON.stringify(api.href)}), {credentials:'include'})).json()).messages.find(m=>m.id===${JSON.stringify(editableId)}).updatedAt)()`);
  const concurrentEdit = await editApi(a, api.href, dmId, editableId, 'Changed in another session', null, editVersion);
  assert(concurrentEdit.status === 200, 'Concurrent edit setup failed.');
  await until('concurrent edit reached receiver', async () => (await rowText(b, editableId)).includes('Changed in another session'));
  await a.button('Save changes');
  await until('stale edit conflict feedback', () => a.js('document.querySelector(".feedback-card.error")?.textContent.includes("changed elsewhere")'));
  assert((await rowText(b, editableId)).includes('Changed in another session'), 'Stale editor overwrote newer content.');
  await a.js('document.querySelector(".message-edit button[type=button]").click()');
  await a.button('Dismiss error');

  await rowButton(a, editableId, 'Delete message');
  await until('delete confirmation shown', () => rowHas(a, editableId, '.delete-confirm'));
  await until('delete controls visible', () => a.js('(() => { const b=document.querySelector(".delete-confirm-button")?.getBoundingClientRect(); const list=document.querySelector(".messages").getBoundingClientRect(); return b && b.bottom <= list.bottom + 1 && b.top >= list.top; })()'));
  await a.screenshot('baat-delete-confirm');
  await a.js('document.querySelector(' + JSON.stringify(rowSelector(editableId) + ' .delete-confirm .secondary') + ').click()');
  assert(!await rowHas(a, editableId, '.deleted-message'), 'Cancel deleted the message.');
  await rowButton(a, editableId, 'Delete message');
  await a.button('Delete for everyone');
  await until('deletion delivered to receiver', () => rowHas(b, editableId, '.deleted-message'));
  assert(!(await rowText(b, editableId)).includes('Changed in another session') && !await rowHas(a, editableId, '.message-actions'), 'Deleted message retained content/actions.');

  // Editing a cell keeps table structure instead of turning the table into plain text.
  await paste(a, 'Table edit original\tAmount\nItem\t12');
  await a.button('Send');
  await until('table edit setup', () => containsMessage(a, 'Table edit original'));
  const tableEditId = await a.js('[...document.querySelectorAll(".message-row")].find(e=>e.querySelector("table")?.textContent.includes("Table edit original")).dataset.messageId');
  await rowButton(a, tableEditId, 'Edit message');
  await until('table editor initialized', () => a.js('document.querySelectorAll(".edit-input tr").length === 2'));
  await a.js('(() => { const e=document.querySelector(".edit-input"); e.querySelector("td").textContent="Table edit revised"; e.dispatchEvent(new Event("input",{bubbles:true})); })()');
  await a.button('Save changes');
  await until('edited table remains a table', async () => await rowHas(b, tableEditId, 'table') && (await rowText(b, tableEditId)).includes('Table edit revised'));

  const voiceMessage = await a.js('({id:document.querySelector(".voice-message").closest(".message-row").dataset.messageId, url:document.querySelector(".voice-message audio").src})');
  assert(!await rowHas(a, voiceMessage.id, '[aria-label="Edit message"]'), 'Voice note has a text edit control.');
  await rowButton(a, voiceMessage.id, 'Delete message');
  await a.button('Delete for everyone');
  await until('deleted voice player removed live', () => rowHas(b, voiceMessage.id, '.deleted-message'));
  assert(!await rowHas(b, voiceMessage.id, 'audio'), 'Deleted voice note is still playable.');
  assert(await b.js(`(async () => (await fetch(${JSON.stringify(voiceMessage.url)}, {credentials:'include'})).status)()`) === 404, 'Deleted audio URL still works.');

  await call('Page.reload', {}, b.sessionId);
  await until('mutation history chat reloaded', () => b.hasChat(a.name));
  await b.openChat(a.name);
  await until('deletion and edited table persist', async () => await rowHas(b, editableId, '.deleted-message') && (await rowText(b, tableEditId))?.includes('Table edit revised'));
  console.log('Sender-only edit/delete controls and API checks, cancel, independent drafts, formatted edits, upload-failure retry, stale-edit conflicts, table editing, delete confirmation, voice removal and persisted history passed.');

  offline = true;
  for (const socket of sockets) socket.destroy();
  await until('lost connection is visible', () => b.js('document.querySelector(".connection")?.innerText.includes("Reconnecting")'));
  const missed = 'This message was sent during the interruption.';
  await send(a, missed);
  const latestTableVersion = await a.js(`(async () => (await (await fetch(new URL(${JSON.stringify('api/history/' + dmId)}, ${JSON.stringify(api.href)}), {credentials:'include'})).json()).messages.find(m=>m.id===${JSON.stringify(tableEditId)}).updatedAt)()`);
  assert((await editApi(a, api.href, dmId, tableEditId, 'Edited while receiver offline', null, latestTableVersion)).status === 200, 'Offline edit setup failed.');
  const offlineDeleteId = await a.js('[...document.querySelectorAll(".message-row")].find(e=>e.querySelector(".message-bubble")?.textContent.includes("Hey Ali, can you check the latest draft?")).dataset.messageId');
  await rowButton(a, offlineDeleteId, 'Delete message');
  await a.button('Delete for everyone');
  offline = false;
  await until('reconnected and recovered missed history', () => containsMessage(b, missed));
  await until('reconnect reconciles older edits/deletions', async () => (await rowText(b, tableEditId))?.includes('Edited while receiver offline') && await rowHas(b, offlineDeleteId, '.deleted-message'));
  console.log('Reconnect recovered older message edits and deletions without resurrecting cached content.');

  await a.button('Add to Channels');
  await until('channel composer', () => a.js('!!document.querySelector("[aria-label=\\"Channel name\\"]")'));
  const channel = 'Project notes';
  await a.fill('[aria-label="Channel name"]', channel);
  await a.button('Create');
  await until('channel member control', () => a.js('!!document.querySelector("[aria-label=\\"Add channel member\\"]")'));
  await a.js('(() => {const s = document.querySelector("[aria-label=\\"Add channel member\\"]"); s.value = [...s.options].find(o => o.text === '
    + JSON.stringify(b.name) + ').value; s.dispatchEvent(new Event("change", {bubbles: true}));})()');
  await a.button('Add member');
  await until('live channel invitation', () => b.hasChat(channel));
  await send(a, 'The project notes are ready.');
  await until('unread channel message', async () => await b.unread(channel) === 1);
  await b.openChat(channel);
  await until('channel history', () => containsMessage(b, 'The project notes are ready.'));
  await send(b, 'Thanks, I’ll review them.');
  await until('live channel reply', () => containsMessage(a, 'Thanks, I’ll review them.'));
  assert(!await b.js('!!document.querySelector("[aria-label=\\"Add channel member\\"]")'), 'Non-creator can see member control.');

  await until('channel member count', () => b.js('document.querySelector(".conversation-title .people-link")?.textContent === "2 members"'));
  await b.button('2 members');
  await until('members visible to non-creator', () => b.js('document.querySelectorAll(".member-row").length === 2'));
  assert(await b.js('document.querySelector(".members-panel").innerText.includes(' + JSON.stringify(a.name) + ')'), 'Channel members omitted creator.');
  await b.button('Close');
  console.log('Channel member list and live member count passed.');
  const denied = await b.js('(async () => { const api = ' + JSON.stringify(proxiedApi.href) +
    '; const request = (route, options) => fetch(new URL(route, api), { credentials: "include", ...options });' +
    'const chats = await (await request("api/chats")).json(); const chat = chats.find(c => c.name === ' + JSON.stringify(channel) + ');' +
    'const contacts = await (await request("api/contacts")).json(); return (await request("api/channels/" + chat.id + "/members",' +
    '{method: "POST", headers: {"Content-Type":"application/json"}, body: JSON.stringify({userId:contacts[0].id})})).status; })()');
  assert(denied === 404, 'Non-creator member addition was not rejected: ' + denied);

  await call('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true }, b.sessionId);
  await until('mobile chat view', () => b.js('window.innerWidth === 390 && document.querySelector(".back")?.getBoundingClientRect().width > 0'));
  assert(await b.js('document.documentElement.scrollWidth === 390'), 'Mobile layout overflowed horizontally.');
  await b.screenshot('baat-mobile');
  await b.button('Back to chats');
  await until('mobile inbox', () => b.js('document.querySelector(".search")?.getBoundingClientRect().width > 0'));

  // A first open must still offer older history when a live message was cached beforehand.
  await call('Emulation.setDeviceMetricsOverride', {width:1440, height:900, deviceScaleFactor:1, mobile:false}, b.sessionId);
  await b.openChat(a.name);
  await until('DM reopened for pagination check', () => rowHas(b, offlineDeleteId, '.deleted-message'));
  await call('Page.reload', {}, b.sessionId);
  await until('inbox ready for live-cached pagination check', () => b.hasChat(a.name));
  await a.openChat(b.name);
  await until('sender DM reopened', () => rowHas(a, offlineDeleteId, '.deleted-message'));
  offline = true;
  for (const socket of sockets) socket.destroy();
  await until('pagination recipient disconnected', () => b.js('document.querySelector(".connection")?.innerText.includes("Reconnecting")'));
  await a.js(`(async () => { for(let i=0;i<52;i++) { const r=await fetch(new URL('api/messages', ${JSON.stringify(api.href)}),
    {method:'POST',credentials:'include',headers:{'Content-Type':'application/json'}, body:JSON.stringify({conversationId:${JSON.stringify(dmId)}, content:'History batch '+i})}); if(!r.ok) throw Error('Pagination setup failed'); } })()`);
  offline = false;
  await until('pagination recipient reconnected in inbox', async () => await b.unread(a.name) >= 52 && await b.js('!!document.querySelector(".connection.online")'));
  await send(a, 'History live sentinel');
  await until('single live message cached in unopened DM', async () => await b.unread(a.name) >= 53);
  await b.openChat(a.name);
  await until('first-open retains load earlier control', () => b.js('!!document.querySelector("button.older")'));
  await b.js('document.querySelector("button.older").click()');
  await until('older history includes original deletion', () => rowHas(b, offlineDeleteId, '.deleted-message'));
  console.log('Mobile edit/delete controls and first-open pagination with cached live messages passed.');

  await a.button('Sign out');
  await until('sign-out', () => a.js('!!document.querySelector(".signin")'));
  await a.screenshot('baat-sign-in');
  await a.fill('.signin input', a.username);
  await a.fill('[type=password]', 'WrongPassword!1');
  await a.button('Sign in');
  await until('invalid password feedback', () => a.js('document.body.innerText.includes("incorrect")'));
  await a.fill('[type=password]', a.pass);
  await a.button('Sign in');
  await until('re-login', () => a.js('!!document.querySelector(".connection.online")'));

  console.log('Two separate-origin sessions passed live DMs, notifications, persisted unread counts, attachments and reconnect catch-up.');
  console.log('Channel invites and live messages, member restrictions, mobile layout, logout and re-login passed.');
} finally {
  for (const socket of sockets) socket.destroy();
  proxy.close();
  ws?.close();
  browserProcess.kill();
  await pause(400);
  if (path.dirname(path.resolve(profile)) === path.resolve(tmpdir()) && path.basename(profile).startsWith('baat-browser-test-')) {
    await rm(profile, { recursive: true, force: true, maxRetries: 6 }).catch(() => {});
  }
}
