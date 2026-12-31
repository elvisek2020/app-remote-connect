// Rychlost stránky s velkým výstupem: node testing/terminal/perf.mjs
import { open, finish, version, sleep } from './rig.mjs'; import { execSync } from 'node:child_process';
const run = (p, kind, megabytes, piece, window_, latency) => p.evaluate(`(async () => {
  const line = i => ${JSON.stringify(kind)} === 'barevné' ? '\\x1b[32m2026-12-31 09:' + (i % 60) + '\\x1b[0m [\\x1b[1;34mINFO\\x1b[0m] žluťoučký kůň zpracoval požadavek ' + i + ' \\x1b[38;5;' + (i % 256) + 'mza ' + (i * 7 % 1000) + ' ms\\x1b[0m\\r\\n' : 'radek vystupu cislo ' + i + ' lorem ipsum dolor sit amet consectetur\\r\\n';
  let text = ''; for (let i = 0; text.length < 1 << 20; i++) text += line(i);
  const bytes = new TextEncoder().encode(text), pieces = []; for (let i = 0; i < bytes.length; i += ${piece}) { const b = bytes.subarray(i, i + ${piece}); let s = ''; for (const c of b) s += String.fromCharCode(c); pieces.push([btoa(s), b.length]); }
  const total = ${megabytes} * 1048576; let given = 0, eaten = 0, inPage = 0, n = 0, longest = 0, last = performance.now(); const began = last;
  const frames = []; let going = true; (function tick() { const now = performance.now(); longest = Math.max(longest, now - last); last = now; if (going) requestAnimationFrame(tick); })();
  await new Promise(ok => { const channel = new MessageChannel(); const queue = [];
    channel.port1.onmessage = () => { const t = queue.shift(); toPage(t); };
    const pump = () => { while (inPage < ${window_} && given < total) { const [t, l] = pieces[n++ % pieces.length]; given += l; inPage += l; queue.push(t); channel.port2.postMessage(0); } };
    let done = false; onSent(m => { if (m.type !== 'consumed' || done) return; eaten += m.value; inPage -= m.value; if (eaten >= total) { done = true; ok(); } else ${latency} ? setTimeout(pump, ${latency}) : pump(); }); pump(); });
  going = false; sent.length = 0; return { ms: Math.round(performance.now() - began), longestFrame: Math.round(longest) }; })()`);
const heap = async p => { await p.cdp('HeapProfiler.collectGarbage'); const { metrics } = await p.cdp('Performance.getMetrics'); return Math.round(metrics.find(m => m.name === 'JSHeapUsedSize').value / 1048576) + ' MB'; };
try { console.log(version, 'fromBase64:', !!Uint8Array.fromBase64);
  const p = await open(); await p.cdp('Performance.enable'); console.log('halda na začátku', await heap(p));
  for (const [kind, piece, w, l] of [['prosté', 24576, 262144, 0], ['barevné', 24576, 262144, 0], ['barevné', 24576, 262144, 2], ['barevné', 8192, 262144, 0], ['barevné', 24576, 131072, 0], ['barevné', 65536, 524288, 0]]) console.log('10 MB', kind, 'kus', piece, 'okno', w, 'zpoždění', l, await run(p, kind, 10, piece, w, l));
  console.log('halda po 60 MB', await heap(p));
  console.log('50 MB', await run(p, 'barevné', 50, 24576, 262144, 0), 'halda', await heap(p)); await sleep(500); console.log('historie', await p.evaluate('term.buffer.active.length'));
  console.log('největší procesy Chrome (KB)', execSync(`ps -axo rss,command | grep 'remoteapps-terminal-' | grep -- '--type=renderer' | grep -v grep | awk '{print $1}' | sort -n | tail -1`).toString().trim());
  console.log(p.problems); const q = await open(); await q.evaluate('0');
} finally { await finish(); }
