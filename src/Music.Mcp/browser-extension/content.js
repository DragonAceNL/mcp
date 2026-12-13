// Watches the Uppbeat page you are on and sends what it shows to the background worker (only changed items).
const sent = new Map();
let timer = null;

function collect() {
  timer = null;
  let r;
  try { r = uppbeatExtract(); } catch (e) { return; }
  const fresh = r.items.filter(it => {
    const sig = JSON.stringify(it);
    if (sent.get(it.key) === sig) return false;
    sent.set(it.key, sig);
    return true;
  });
  if (fresh.length) chrome.runtime.sendMessage({ type: 'collect', url: r.url, items: fresh });
}

function soon() { if (!timer) timer = setTimeout(collect, 1500); }

new MutationObserver(soon).observe(document.documentElement, { childList: true, subtree: true });
// Playing something reveals its preview address.
document.addEventListener('play', soon, true);
document.addEventListener('pause', soon, true);
soon();
