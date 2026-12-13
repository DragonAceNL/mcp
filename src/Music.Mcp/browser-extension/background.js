// Queues collected items and posts them to the local Music.Mcp collector. Nothing is lost while it isn't running:
// the queue waits in extension storage and is sent when the collector answers again.
const ENDPOINT = 'http://localhost:8766/collect';
let sending = false;

async function queue() { return (await chrome.storage.local.get('queue')).queue || []; }

async function flush() {
  if (sending) return;
  sending = true;
  try {
    let q = await queue();
    while (q.length) {
      const batch = q[0];
      const res = await fetch(ENDPOINT, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Collector': 'romulans' },
        body: JSON.stringify({ by: 'extension', url: batch.url, items: batch.items }),
      });
      if (!res.ok) throw new Error('collector ' + res.status);
      const r = await res.json();
      const { total = 0 } = await chrome.storage.local.get('total');
      await chrome.storage.local.set({ total: total + (r.new || 0) });
      q = (await queue()).slice(1);
      await chrome.storage.local.set({ queue: q });
    }
    chrome.action.setBadgeBackgroundColor({ color: '#38d6ff' });
    const { total = 0 } = await chrome.storage.local.get('total');
    chrome.action.setBadgeText({ text: total ? String(total) : '' });
    chrome.action.setTitle({ title: `Romulans Uppbeat collector: ${total} new items saved` });
  } catch (e) {
    const q = await queue();
    chrome.action.setBadgeBackgroundColor({ color: '#f5c451' });
    chrome.action.setBadgeText({ text: q.length ? 'wait' : '' });
    chrome.action.setTitle({ title: `Collector not running: ${q.length} batches waiting (start Music.Mcp)` });
  } finally {
    sending = false;
  }
}

chrome.runtime.onMessage.addListener(msg => {
  if (msg.type !== 'collect' || !msg.items || !msg.items.length) return;
  (async () => {
    const q = await queue();
    q.push({ url: msg.url, items: msg.items });
    await chrome.storage.local.set({ queue: q.slice(-500) });
    flush();
  })();
});

chrome.alarms.create('retry', { periodInMinutes: 1 });
chrome.alarms.onAlarm.addListener(flush);
chrome.runtime.onStartup.addListener(flush);
