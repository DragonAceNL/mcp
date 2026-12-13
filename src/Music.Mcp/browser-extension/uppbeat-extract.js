// Reads the tracks and sound effects shown on the current Uppbeat page. Shared by the Edge extension (content script)
// and by Copilot (evaluated in the built-in browser), so both collect exactly the same data. Reads only what the page
// already shows; it never clicks, plays, downloads or loads other pages.
function uppbeatExtract() {
  const TRACK = /^\/music\/tracks\/[^/]+\/[^/?#]+$/;
  const SFX = /^\/sfx\/[^/]+\/\d+\/\d+$/;
  const items = new Map();
  // Where the item was seen also describes it: category path ("sci-fi", "superhero"), collection, or the search words.
  const pageTags = (() => {
    const p = location.pathname, t = [];
    const cat = /\/category\/(.+)$/.exec(p); if (cat) t.push(...cat[1].split('/').map(s => s.replace(/-/g, ' ')));
    const col = /\/collection\/([^/]+)/.exec(p); if (col) t.push(col[1].replace(/-/g, ' '));
    const q = new URLSearchParams(location.search).get('q') || new URLSearchParams(location.search).get('query');
    if (q) t.push(q.trim().toLowerCase());
    for (const f of new URLSearchParams(location.search).getAll('filter_by'))
      for (const part of f.split(',')) { const v = part.split(':')[1]; if (v) t.push(v.trim().toLowerCase()); }
    return t;
  })();
  const path = a => (a && a.getAttribute('href') || '').split(/[?#]/)[0];
  const isItem = h => TRACK.test(h) || SFX.test(h);
  const text = el => (el && el.textContent || '').trim();
  const secs = s => { const m = /^(\d{1,2}):(\d{2})$/.exec(s || ''); return m ? +m[1] * 60 + +m[2] : null; };
  const iso = s => { const m = /^PT(?:(\d+)H)?(?:(\d+)M)?(?:(\d+(?:\.\d+)?)S)?$/.exec(s || ''); return m ? (+(m[1] || 0)) * 3600 + (+(m[2] || 0)) * 60 + Math.round(+(m[3] || 0)) : null; };
  const put = it => {
    if (!it.key || !it.title) return;
    const o = items.get(it.key) || { key: it.key, kind: it.key.startsWith('/sfx/') ? 'sfx' : 'music' };
    for (const [k, v] of Object.entries(it)) {
      if (v == null || v === '' || (Array.isArray(v) && !v.length)) continue;
      if (k === 'tags') o.tags = [...new Set([...(o.tags || []), ...v])];
      else if (k === 'played') o.played = o.played || v;
      else o[k] = v;
    }
    items.set(it.key, o);
  };

  // List rows (category, search, collection, "You may also like").
  for (const btn of document.querySelectorAll('button[aria-label^="Play "],button[aria-label^="Pause "]')) {
    let row = btn;
    for (let i = 0; i < 8 && row.parentElement; i++) {
      row = row.parentElement;
      if (row.querySelector('button[aria-label^="More options for"]')) break;
    }
    const link = [...row.querySelectorAll('a[href]')].find(a => isItem(path(a)));
    if (!link) continue;
    const artist = row.querySelector('a[href^="/contributors/"]');
    const tags = [...row.querySelectorAll('a[href*="/category/"],a[href*="/tag/"],a[href*="/tags/"]')].map(text).filter(Boolean);
    const dur = [...row.querySelectorAll('div,span,p')].filter(e => !e.children.length).map(e => secs(text(e))).find(x => x);
    const img = row.querySelector('img');
    put({ key: path(link), title: text(link), artist: text(artist) || null, artistUrl: path(artist) || null, tags: [...tags, ...pageTags],
          durationSec: dur || null, image: img ? (img.currentSrc || img.src) : null });
  }

  // A track's own page: structured data + the page description (moods, genre, use).
  for (const s of document.querySelectorAll('script[type="application/ld+json"]')) {
    let d; try { d = JSON.parse(s.textContent); } catch { continue; }
    for (const x of [].concat(d['@graph'] || d)) {
      if (!x || !/MusicRecording|AudioObject/.test(x['@type'] || '')) continue;
      const key = x.url ? new URL(x.url, location.origin).pathname : location.pathname;
      if (!isItem(key)) continue;
      const desc = document.querySelector('meta[name="description"]');
      put({ key, title: x.name, artist: x.byArtist && x.byArtist.name, artistUrl: x.byArtist && x.byArtist.url,
            durationSec: iso(x.duration), tags: (x.keywords || '').split(',').map(t => t.trim()).filter(Boolean),
            image: x.image, description: desc ? desc.content : null });
    }
  }
  if (isItem(location.pathname) && !items.has(location.pathname)) {
    const h1 = document.querySelector('main h1');
    if (h1) put({ key: location.pathname, title: text(h1) });
  }

  // The player: what is (or was just) playing gives the preview address.
  const player = document.querySelector('[aria-label="Audio player"]');
  const audio = [...document.querySelectorAll('audio')].find(a => a.currentSrc || a.src);
  if (player && audio) {
    const link = [...player.querySelectorAll('a[href]')].find(a => isItem(path(a)));
    if (link) put({ key: path(link), title: text(link.querySelector('p')) || text(link), previewUrl: audio.currentSrc || audio.src, played: audio.currentTime > 0 || !audio.paused });
  }
  return { url: location.href, items: [...items.values()] };
}
