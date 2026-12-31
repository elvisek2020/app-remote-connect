// Stránka terminálu z aplikace pro Windows v Chromu bez okna, s náhradou za chrome.webview z WebView2.
import http from 'node:http'; import fs from 'node:fs'; import path from 'node:path'; import { spawn } from 'node:child_process'; import os from 'node:os';
const web = path.resolve(import.meta.dirname, '../../windows/src/RemoteApps.Win/Terminal/web');
const nonce = 'dGVzdG5vbmNl';
export const requests = [];
const types = { '.html': 'text/html; charset=utf-8', '.css': 'text/css; charset=utf-8', '.js': 'text/javascript; charset=utf-8' };
// Hlavičky musí odpovídat TerminalView.cs.
export const csp = `default-src 'none'; script-src 'self'; style-src 'self' 'nonce-${nonce}'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'; require-trusted-types-for 'script'; trusted-types 'none'`;
const server = http.createServer((q, r) => {
  requests.push(q.url); const f = path.join(web, path.basename(q.url));
  if (!fs.existsSync(f)) { r.writeHead(404); return r.end(); }
  r.writeHead(200, { 'Content-Type': types[path.extname(f)], 'Content-Security-Policy': csp, 'X-Content-Type-Options': 'nosniff', 'Referrer-Policy': 'no-referrer', 'Permissions-Policy': 'clipboard-read=(), clipboard-write=()' }); r.end(fs.readFileSync(f));
});
await new Promise(ok => server.listen(0, '127.0.0.1', ok));
const origin = `http://127.0.0.1:${server.address().port}`;
const profile = fs.mkdtempSync(path.join(os.tmpdir(), 'remoteapps-terminal-'));
const chrome = spawn('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome', ['--headless=new', '--remote-debugging-port=0', `--user-data-dir=${profile}`, '--no-first-run', '--disable-background-networking', '--disable-sync', '--disable-component-update', '--use-mock-keychain', '--host-resolver-rules=MAP * ~NOTFOUND , EXCLUDE 127.0.0.1', '--window-size=900,600', 'about:blank'], { stdio: ['ignore', 'ignore', 'pipe'] });
const ws = await new Promise((ok, no) => { let t = ''; chrome.stderr.on('data', d => { t += d; const m = t.match(/ws:\/\/\S+/); if (m) ok(m[0]); }); setTimeout(() => no(new Error('chrome: ' + t)), 15000); });
export const chromePid = chrome.pid;
const socket = new WebSocket(ws); await new Promise(ok => socket.onopen = ok);
let id = 0; const waiting = new Map(); const listeners = [];
socket.onmessage = e => { const m = JSON.parse(e.data); if (m.id) { const w = waiting.get(m.id); waiting.delete(m.id); m.error ? w[1](new Error(JSON.stringify(m.error))) : w[0](m.result); } else listeners.forEach(l => l(m)); };
const raw = (method, params = {}, sessionId) => new Promise((ok, no) => { waiting.set(++id, [ok, no]); socket.send(JSON.stringify({ id, method, params, sessionId })); });
export const version = (await raw('Browser.getVersion')).product;
export async function open({ start = {}, platform = 'Win32' } = {}) {
  const { targetId } = await raw('Target.createTarget', { url: 'about:blank' });
  const { sessionId } = await raw('Target.attachToTarget', { targetId, flatten: true });
  const cdp = (m, p) => raw(m, p, sessionId);
  const problems = [];
  listeners.push(m => { if (m.sessionId !== sessionId) return;
    if (m.method === 'Runtime.exceptionThrown') problems.push('výjimka: ' + (m.params.exceptionDetails.exception?.description ?? m.params.exceptionDetails.text));
    if (m.method === 'Log.entryAdded') problems.push(m.params.entry.source + ': ' + m.params.entry.text);
    if (m.method === 'Runtime.consoleAPICalled') problems.push('console: ' + JSON.stringify(m.params.args.map(a => a.value ?? a.description))); });
  for (const d of ['Page', 'Runtime', 'Log', 'DOM']) await cdp(d + '.enable');
  await cdp('Emulation.setUserAgentOverride', { userAgent: 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36 Edg/140.0.0.0', platform });
  await cdp('Emulation.setDeviceMetricsOverride', { width: 900, height: 600, deviceScaleFactor: 1, mobile: false });
  await cdp('Emulation.setFocusEmulationEnabled', { enabled: true });
  const initial = { nonce, isDark: true, fontSize: 14, screenReader: false, notice: null, ...start };
  await cdp('Page.addScriptToEvaluateOnNewDocument', { source: `
    window.sent = []; { const target = new EventTarget(); window.violations = [];
    document.addEventListener('securitypolicyviolation', e => violations.push(e.violatedDirective + ' ' + e.blockedURI + ' ' + e.sample));
    window.toPage = data => target.dispatchEvent(new MessageEvent('message', { data }));
    window.command = (type, value) => toPage({ type, value });
    window.output = bytes => toPage(btoa(String.fromCharCode(...(typeof bytes === 'string' ? new TextEncoder().encode(bytes) : bytes))));
    let hooks = []; window.onSent = h => hooks.push(h);
    window.chrome.webview = { addEventListener: (t, h) => target.addEventListener(t, h),
      postMessage: m => { m = JSON.parse(JSON.stringify(m)); sent.push(m); hooks.forEach(h => h(m)); if (m.type === 'ready') command('start', ${JSON.stringify(initial)}); } };
    let T; Object.defineProperty(window, 'Terminal', { configurable: true, get: () => T, set: v => { T = new Proxy(v, { construct(t, a) { return window.term = new t(...a); } }); } }); }` });
  if (process.env.THROTTLE) await cdp('Emulation.setCPUThrottlingRate', { rate: +process.env.THROTTLE });
  const evaluate = async (expression) => { const r = await cdp('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }); if (r.exceptionDetails) throw new Error(r.exceptionDetails.exception?.description ?? r.exceptionDetails.text); return r.result.value; };
  await cdp('Page.navigate', { url: origin + '/terminal.html' });
  for (let i = 0; i < 200 && !(await evaluate(`window.sent?.some(m => m.type === 'size')`)); i++) await sleep(25);
  const page = { cdp, evaluate, problems,
    take: async (wait = 60) => { await sleep(wait * (process.env.WAIT ?? 1)); return evaluate('sent.splice(0)'); },
    write: async text => evaluate(`new Promise(ok => { const n = new TextEncoder().encode(${JSON.stringify(text)}).length; let left = n; onSent(m => { if (m.type === 'consumed' && (left -= m.value) <= 0) ok(true); }); output(${JSON.stringify(text)}); })`),
    // Klávesa tak, jak ji hlásí Chromium ve Windows: keydown, případně znak.
    key: async ({ key, code, vk, text, mods = 0, repeat = false, up = true }) => { await cdp('Input.dispatchKeyEvent', { type: text ? 'keyDown' : 'rawKeyDown', key, code, windowsVirtualKeyCode: vk, modifiers: mods, autoRepeat: repeat, text, unmodifiedText: text }); if (up) await cdp('Input.dispatchKeyEvent', { type: 'keyUp', key, code, windowsVirtualKeyCode: vk, modifiers: mods }); },
    mouse: (type, x, y, o = {}) => cdp('Input.dispatchMouseEvent', { type, x, y, ...o }),
    screenshot: async file => process.env.SCREENSHOTS && fs.writeFileSync(path.join(process.env.SCREENSHOTS, file), Buffer.from((await cdp('Page.captureScreenshot', { format: 'png' })).data, 'base64')),
    close: () => raw('Target.closeTarget', { targetId }) };
  return page;
}
export const sleep = ms => new Promise(ok => setTimeout(ok, ms));
export async function finish() { try { await raw('Browser.close'); } catch {} server.close(); await new Promise(ok => { chrome.once('exit', ok); setTimeout(ok, 3000); }); chrome.kill(); fs.rmSync(profile, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 }); }
export const input = messages => Buffer.concat(messages.filter(m => m.type === 'input').map(m => Buffer.from(m.value, 'base64'))).toString('latin1');
