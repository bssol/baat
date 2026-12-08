// Targeted UI checks against the disposable server started by Baat.Account.Checks.
import { spawn } from 'node:child_process';
import { mkdtemp, readFile, rm, mkdir, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { randomUUID } from 'node:crypto';

const origin = new URL(process.argv[2]);
const profile = await mkdtemp(path.join(tmpdir(), 'baat-account-browser-'));
const browser = spawn(process.env.BAAT_TEST_BROWSER,
  ['--headless', '--disable-gpu', '--no-first-run', '--remote-debugging-port=0', '--user-data-dir=' + profile, 'about:blank'],
  { windowsHide: true, stdio: 'ignore' });
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
let browserError;
browser.on('error', error => browserError = error);
async function until(label, fn) {
  for (let i = 0; i < 150; i++) {
    if (browserError) throw browserError;
    if (await fn()) return;
    await pause(200);
  }
  throw Error('Timed out: ' + label);
}
function check(condition, label) { if (!condition) throw Error(label); }
let ws;
try {
  let port;
  await until('Chromium debugger', async () => port = (await readFile(path.join(profile, 'DevToolsActivePort'), 'utf8').catch(() => '')).split(/\r?\n/)[0]);
  const version = await (await fetch(`http://127.0.0.1:${port}/json/version`)).json();
  ws = new WebSocket(version.webSocketDebuggerUrl);
  await new Promise((resolve, reject) => { ws.onopen = resolve; ws.onerror = reject; });
  let counter = 0;
  const pending = new Map(), errors = [], network = [];
  ws.onmessage = event => {
    const reply = JSON.parse(event.data);
    if (pending.has(reply.id)) { pending.get(reply.id)(reply); pending.delete(reply.id); }
    else if (reply.method === 'Fetch.requestPaused') {
      call('Fetch.fulfillRequest', { requestId: reply.params.requestId, responseCode: 200,
        responseHeaders: [{ name: 'Content-Type', value: 'application/json' }],
        body: Buffer.from(JSON.stringify({ ApiBaseUrl: origin.href })).toString('base64') }, reply.sessionId).catch(e => browserError = e);
    } else if (reply.method === 'Runtime.exceptionThrown') errors.push(reply.params.exceptionDetails.exception?.description);
    else if (reply.method === 'Runtime.consoleAPICalled' && reply.params.type === 'error')
      errors.push(reply.params.args.map(a => a.value ?? a.description).join(' '));
    else if (reply.method === 'Network.responseReceived') network.push([reply.params.response.url, reply.params.response.status, reply.params.response.mimeType]);
    else if (reply.method === 'Network.loadingFailed') network.push(reply.params);
  };
  async function call(method, params = {}, sessionId) {
    const id = ++counter;
    const result = new Promise(resolve => pending.set(id, resolve));
    ws.send(JSON.stringify({ id, method, params, sessionId }));
    const reply = await result;
    if (reply.error) throw Error(JSON.stringify(reply.error));
    return reply.result;
  }
  async function tab() {
    const { browserContextId } = await call('Target.createBrowserContext');
    const { targetId } = await call('Target.createTarget', { url: 'about:blank', browserContextId });
    const { sessionId } = await call('Target.attachToTarget', { targetId, flatten: true });
    await call('Page.enable', {}, sessionId);
    await call('Network.enable', {}, sessionId);
    await call('Emulation.setDeviceMetricsOverride', { width: 1280, height: 900, deviceScaleFactor: 1, mobile: false }, sessionId);
    await call('Runtime.enable', {}, sessionId);
    await call('Fetch.enable', { patterns: [{ urlPattern: new URL('appsettings.json', origin).href }] }, sessionId);
    await call('Page.navigate', { url: origin.href }, sessionId);
    const js = async expression => {
      const value = await call('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, sessionId);
      if (value.exceptionDetails) throw Error(value.exceptionDetails.exception?.description);
      return value.result.value;
    };
    const fill = async (selector, value) => js(`(() => { const input = document.querySelector(${JSON.stringify(selector)}); input.value = ${JSON.stringify(value)}; input.dispatchEvent(new Event('change', {bubbles:true})); input.dispatchEvent(new Event('input', {bubbles:true})); })()`);
    const click = label => js(`Array.from(document.querySelectorAll('button')).find(b => (b.getAttribute('aria-label') ?? b.textContent.trim()) === ${JSON.stringify(label)})?.click()`);
    const shot = async name => {
      check(!await js('document.querySelector("#blazor-error-ui")?.style.display === "block"'), 'Unhandled Blazor error before ' + name + ': ' + JSON.stringify(errors));
      const directory = path.resolve('tests/artifacts/accounts');
      await mkdir(directory, { recursive: true });
      const { data } = await call('Page.captureScreenshot', { format: 'png' }, sessionId);
      await writeFile(path.join(directory, name + '.png'), Buffer.from(data, 'base64'));
    };
    try { await until('sign in', () => js('!!document.querySelector(".signin")')); }
    catch (error) {
      console.error(await js('({url:location.href, body:document.body.innerText, scripts:Array.from(document.scripts).map(s=>s.src)})'));
      console.error(errors);
      console.error(network.slice(-35));
      throw error;
    }
    return { js, fill, click, shot, sessionId };
  }
  const member = await tab();
  const name = 'Browser User ' + randomUUID().slice(0, 6);
  const username = 'browser-' + randomUUID().slice(0, 8);
  const password = 'Aa1!' + randomUUID();
  await member.click('Create account');
  await until('signup form', () => member.js('!!document.querySelector("[autocomplete=name]")'));
  await member.fill('[autocomplete=name]', name);
  await member.fill('[autocomplete=username]', username);
  await member.fill('[type=password]', password);
  await member.click('Request account');
  await until('approval notice', () => member.js('document.querySelector("[role=status]")?.textContent.includes("submitted")'));
  await member.fill('[type=password]', password);
  await member.click('Sign in');
  await until('pending sign-in denied', () => member.js('document.querySelector(".login-error")?.textContent.includes("approval")'));
  await member.shot('pending-approval');

  const admin = await tab();
  await admin.fill('[autocomplete=username]', process.env.BAAT_TEST_ADMIN_USER);
  await admin.fill('[type=password]', process.env.BAAT_TEST_ADMIN_PASSWORD);
  await admin.click('Sign in');
  await until('admin inbox', () => admin.js(`!!document.querySelector('a[aria-label="Manage users"]')`));
  await admin.js(`document.querySelector('a[aria-label="Manage users"]').click()`);
  await until('pending user listed', () => admin.js(`Array.from(document.querySelectorAll('tbody tr')).some(r => r.textContent.includes(${JSON.stringify(username)}))`));
  const rowButton = label => admin.js(`Array.from(document.querySelectorAll('tbody tr')).find(r => r.textContent.includes(${JSON.stringify(username)}))?.querySelectorAll('button') && Array.from(Array.from(document.querySelectorAll('tbody tr')).find(r => r.textContent.includes(${JSON.stringify(username)})).querySelectorAll('button')).find(b => b.textContent.trim() === ${JSON.stringify(label)})?.click()`);
  await admin.shot('admin-pending');
  const deleteUsername = 'delete-' + randomUUID().slice(0, 8);
  check(await member.js(`(async () => (await fetch(${JSON.stringify(new URL('api/register', origin).href)}, {
    method:'POST', headers:{'Content-Type':'application/json'},
    body:JSON.stringify({name:${JSON.stringify(deleteUsername)}, password:${JSON.stringify(password)}, displayName:'Deletion test request'})
  })).ok)()`), 'Could not create pending deletion fixture');
  await admin.click('Refresh');
  await until('deletable pending request', () => admin.js(`Array.from(document.querySelectorAll('tbody tr')).some(r => r.textContent.includes(${JSON.stringify(deleteUsername)}))`));
  await admin.js(`Array.from(Array.from(document.querySelectorAll('tbody tr')).find(r => r.textContent.includes(${JSON.stringify(deleteUsername)})).querySelectorAll('button')).find(b => b.textContent.trim() === 'Delete').click()`);
  await until('one-click pending deletion', () => admin.js(`!Array.from(document.querySelectorAll('tbody tr')).some(r => r.textContent.includes(${JSON.stringify(deleteUsername)})) && document.querySelector('.admin-feedback')?.textContent.includes('deleted')`));
  await rowButton('Approve');
  await until('approved user removed from pending', () => admin.js(`!Array.from(document.querySelectorAll('tbody tr')).some(r => r.textContent.includes(${JSON.stringify(username)}))`));
  await admin.fill('.admin-filters select', 'Active');
  await rowButton('Manage');
  await until('manage dialog', () => admin.js('!!document.querySelector(".people-dialog")'));
  await admin.shot('admin-manage');
  await admin.click('Cancel');

  await member.click('Sign in');
  await until('approved inbox', () => member.js('!!document.querySelector(".connection.online")'));
  check(!await member.js(`!!document.querySelector('a[aria-label="Manage users"]')`), 'Member sees admin navigation');
  await member.click('My profile');
  await until('profile dialog', () => member.js('!!document.querySelector(".profile-picture-controls input")'));
  await member.js(`(async () => {
    const canvas = document.createElement('canvas'); canvas.width = canvas.height = 128;
    const ctx = canvas.getContext('2d'); ctx.fillStyle = '#6756dd'; ctx.fillRect(0,0,128,128);
    ctx.fillStyle = 'white'; ctx.font = 'bold 46px sans-serif'; ctx.fillText('BU',29,82);
    const blob = await new Promise(r => canvas.toBlob(r, 'image/png'));
    const transfer = new DataTransfer(); transfer.items.add(new File([blob], 'avatar.png', {type:'image/png'}));
    const input = document.querySelector('.profile-picture-controls input'); input.files = transfer.files;
    input.dispatchEvent(new Event('change', {bubbles:true}));
  })()`);
  await until('uploaded avatar decoded', () => member.js('document.querySelector(".profile-picture img")?.naturalWidth > 0'));
  await member.shot('profile-picture');
  await member.click('Remove picture');
  await until('avatar removed', () => member.js('!document.querySelector(".profile-picture img")'));
  await member.click('Cancel');
  await rowButton('Manage');
  await until('manage active user', () => admin.js('!!document.querySelector(".people-dialog")'));
  await admin.fill('.people-dialog form select', 'Deactivated');
  await admin.click('Save changes');
  await until('deactivated user redirected', () => member.js('!!document.querySelector(".signin")'));
  await call('Emulation.setDeviceMetricsOverride', { width: 390, height: 844, deviceScaleFactor: 1, mobile: true }, admin.sessionId);
  await admin.fill('.admin-filters select', 'Deactivated');
  await admin.shot('admin-mobile');
  await rowButton('Manage');
  await until('reactivation dialog', () => admin.js('!!document.querySelector(".people-dialog")'));
  await admin.fill('.people-dialog form select', 'Active');
  await admin.click('Save changes');
  await until('reactivation saved', () => admin.js('!document.querySelector(".people-dialog")'));
  await admin.fill('.admin-filters select', 'Active');
  await rowButton('Manage');
  await until('password reset action', () => admin.js('document.querySelector(".people-dialog")?.textContent.includes("Create password reset link")'));
  await admin.click('Create password reset link');
  await until('password reset link', () => admin.js('!!document.querySelector(".account-card input[readonly]")'));
  const resetLink = await admin.js('document.querySelector(".account-card input[readonly]").value');
  await call('Page.navigate', { url: resetLink }, member.sessionId);
  await until('password reset form', () => member.js('!!document.querySelector(".account-card form")'));
  await member.fill('.account-card form label:first-child input', password + 'New');
  await member.fill('.account-card form label:nth-child(2) input', password + 'New');
  await member.click('Reset password');
  await until('password reset succeeded', () => member.js('document.querySelector("[role=status]")?.textContent.includes("has been reset")'));
  await member.shot('password-reset');
  check(errors.length === 0, 'Browser runtime errors: ' + JSON.stringify(errors));
  console.log('Browser signup, pending approval, admin management, avatar upload/removal, session revocation, password reset and mobile checks passed.');
} finally {
  ws?.close(); browser.kill();
  await new Promise(resolve => browser.once('exit', resolve));
  await rm(profile, { recursive: true, force: true, maxRetries: 10, retryDelay: 150 });
}
