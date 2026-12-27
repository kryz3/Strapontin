// Strapontin, app web : bibliothèque du Mac, lecture ici / sur le Mac / sur la télé, télécommande.
'use strict';

const $ = (s, el = document) => el.querySelector(s);
const view = $('#view');
const esc = s => String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
const fmt = t => {
  if (!isFinite(t) || t < 0) t = 0;
  t = Math.floor(t);
  const h = Math.floor(t / 3600), m = Math.floor(t / 60) % 60, s = t % 60;
  return (h ? h + ':' + String(m).padStart(2, '0') : m) + ':' + String(s).padStart(2, '0');
};
const isStandalone = !!navigator.standalone || matchMedia('(display-mode: standalone)').matches;

// ———————————————————————————————— réseau

async function api(path, params) {
  const q = params ? '?' + new URLSearchParams(params).toString() : '';
  let r;
  try {
    r = await fetch(path + q, { headers: { 'X-Strapontin': '1' }, cache: 'no-store' });
  } catch (e) {
    throw new Error("Le Mac ne répond pas. Il est peut-être en veille, ou Strapontin est fermé.");
  }
  let j = null;
  try { j = await r.json(); } catch (e) { /* pas du JSON */ }
  if (r.status === 401) { location.href = '/'; throw new Error(j?.error || "Cet appareil n'est plus relié."); }
  if (!r.ok) throw new Error(j?.error || ('Le Mac a répondu ' + r.status));
  return j;
}

let toastTimer;
function toast(msg, ok) {
  const t = $('#toast');
  t.textContent = msg;
  t.className = 'toast' + (ok ? ' ok' : '');
  t.hidden = false;
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => { t.hidden = true; }, ok ? 2500 : 6000);
}

// ———————————————————————————————— navigation

const routes = [
  [/^#?\/?$/, home],
  [/^#\/films$/, () => grid('movies', 'Films')],
  [/^#\/series$/, () => grid('shows', 'Séries')],
  [/^#\/item\/(.+)$/, m => detail(decodeURIComponent(m[1]))],
  [/^#\/remote$/, remote],
];

let leaving = null;
function route() {
  if (leaving) { leaving(); leaving = null; }
  const h = location.hash || '#/';
  const tab = h.startsWith('#/films') ? 'films' : h.startsWith('#/series') ? 'series' : h.startsWith('#/remote') ? 'remote' : h.startsWith('#/item') ? '' : 'home';
  document.querySelectorAll('#nav a').forEach(a => a.classList.toggle('on', a.dataset.tab === tab));
  for (const [re, fn] of routes) {
    const m = h.match(re);
    if (m) { window.scrollTo(0, 0); fn(m); return; }
  }
  home();
}
addEventListener('hashchange', route);

// ———————————————————————————————— bibliothèque

let library = null;
async function loadLibrary(force) {
  if (library && !force) return library;
  library = await api('/api/home');
  return library;
}

function posterHTML(c) {
  const img = c.poster ? `style="background-image:url('${esc(c.poster)}')"` : '';
  const bar = c.progress ? `<div class="bar"><i style="width:${Math.round(c.progress * 100)}%"></i></div>` : '';
  const seen = c.watched ? '<span class="seen">vu</span>' : '';
  return `<a class="poster" href="#/item/${encodeURIComponent(c.id)}">
    <div class="img" ${img}>${c.poster ? '' : `<span class="t">${esc(c.title)}</span>`}${bar}${seen}</div>
    <div class="cap">${esc(c.title)}<small>${esc([c.year, c.subtitle].filter(Boolean).join(' · '))}</small></div></a>`;
}

function rowHTML(title, cards) {
  if (!cards || !cards.length) return '';
  return `<h2>${esc(title)}</h2><div class="row">${cards.map(posterHTML).join('')}</div>`;
}

async function home() {
  view.innerHTML = '<div class="loading">Chargement de la bibliothèque…</div>';
  let lib;
  try { lib = await loadLibrary(true); } catch (e) { view.innerHTML = `<div class="empty">${esc(e.message)}</div>`; return; }
  const hero = lib.resume[0] || lib.recent[0];
  let html = '';
  if (hero) {
    const resume = !!lib.resume[0];
    html += `<section class="hero" style="${hero.backdrop ? `background-image:url('${esc(hero.backdrop)}')` : ''}"><div>
      <div class="lab">${resume ? 'Reprendre' : 'Ajouté récemment'}</div>
      <h1>${esc(hero.title)}</h1>
      <div class="meta">${esc([hero.year, hero.subtitle, hero.quality].filter(Boolean).join(' · '))}</div>
      <div style="margin-top:12px"><button class="btn" data-play-item="${esc(hero.id)}">▶ ${resume ? 'Reprendre' : 'Lire'}</button><a class="btn alt" href="#/item/${encodeURIComponent(hero.id)}">Fiche</a></div>
    </div></section>`;
  } else {
    html += '<div class="head"><div class="lab">Strapontin</div><h1>La salle est vide</h1></div>';
  }
  if (lib.problem) html += `<div class="body"><p class="msg">${esc(lib.problem)}</p></div>`;
  html += rowHTML('Reprendre', lib.resume) + rowHTML('Ajoutés récemment', lib.recent) + rowHTML('Films', lib.movies) + rowHTML('Séries', lib.shows);
  if (!lib.movies.length && !lib.shows.length) html += `<div class="empty">Aucune vidéo dans la bibliothèque du Mac${lib.scanning ? ' (analyse en cours…)' : ''}.</div>`;
  view.innerHTML = html;
}

async function grid(key, title) {
  view.innerHTML = '<div class="loading">Chargement…</div>';
  let lib;
  try { lib = await loadLibrary(); } catch (e) { view.innerHTML = `<div class="empty">${esc(e.message)}</div>`; return; }
  const all = lib[key];
  view.innerHTML = `<div class="head"><div class="lab">Bibliothèque du Mac</div><h1>${esc(title)}</h1></div>
    <input class="search" type="search" placeholder="Rechercher" id="q" autocomplete="off">
    <div class="grid" id="g"></div>`;
  const g = $('#g');
  const draw = q => {
    const n = q.trim().toLowerCase();
    const list = n ? all.filter(c => c.title.toLowerCase().includes(n)) : all;
    g.innerHTML = list.length ? list.map(posterHTML).join('') : '<div class="empty">Rien ici.</div>';
  };
  draw('');
  $('#q').addEventListener('input', e => draw(e.target.value));
}

let current = null; // fiche ouverte
async function detail(id) {
  view.innerHTML = '<div class="loading">Chargement…</div>';
  let d;
  try { d = await api('/api/item', { id }); } catch (e) { view.innerHTML = `<div class="empty">${esc(e.message)}</div>`; return; }
  current = d;
  const c = d.card;
  const chips = [c.year, d.runtime ? d.runtime + ' min' : null, d.rating ? '★ ' + d.rating.toFixed(1) : null, d.certification, c.quality].filter(Boolean);
  const nextFile = d.files.find(f => f.f === d.next);
  let label = '▶ Lire';
  if (nextFile && d.nextStart > 30) label = '▶ Reprendre à ' + fmt(d.nextStart);
  if (c.kind === 'tv' && nextFile && nextFile.season != null) label += ` · S${nextFile.season} É${nextFile.episode}`;
  let html = `<section class="detail-hero" style="${c.backdrop ? `background-image:url('${esc(c.backdrop)}')` : ''}"><div>
    ${d.logo ? `<img class="logo" src="${esc(d.logo)}" alt="${esc(c.title)}" onerror="this.outerHTML='<h1>${esc(c.title).replace(/'/g, '&#39;')}</h1>'">` : `<h1>${esc(c.title)}</h1>`}
    <div class="chips">${chips.map(x => `<span class="chip">${esc(x)}</span>`).join('')}${d.genres.slice(0, 3).map(x => `<span class="chip">${esc(x)}</span>`).join('')}</div>
    <div>${d.next ? `<button class="btn" id="d-play">${esc(label)}</button>` : ''}
    <button class="btn alt" id="d-where">Sur…</button>
    <button class="btn alt small" id="d-seen">${c.watched ? 'Marquer non vu' : 'Marquer vu'}</button></div>
  </div></section><div class="body">`;
  if (d.tagline) html += `<p class="tagline">${esc(d.tagline)}</p>`;
  if (d.overview) html += `<p>${esc(d.overview)}</p>`;
  if (d.cast.length) html += `<p class="state">Avec ${esc(d.cast.join(', '))}</p>`;
  html += '</div>';
  if (c.kind === 'tv') {
    const seasons = [...new Set(d.files.map(f => f.season ?? 0))].sort((a, b) => a - b);
    const start = nextFile?.season ?? seasons[0];
    html += `<h2>Épisodes</h2><div class="seasons">${seasons.map(s => `<button data-season="${s}" class="${s === start ? 'on' : ''}">${s ? 'Saison ' + s : 'Autres'}</button>`).join('')}</div><div id="eps"></div>`;
    view.innerHTML = html;
    const drawSeason = s => {
      document.querySelectorAll('.seasons button').forEach(b => b.classList.toggle('on', +b.dataset.season === s));
      $('#eps').innerHTML = d.files.filter(f => (f.season ?? 0) === s).map(epHTML).join('');
    };
    document.querySelectorAll('.seasons button').forEach(b => b.addEventListener('click', () => drawSeason(+b.dataset.season)));
    drawSeason(start);
  } else {
    if (d.files.length > 1) html += `<h2>Versions</h2>${d.files.map(epHTML).join('')}`;
    else if (d.files[0]) html += `<p class="files">${esc(d.files[0].name)} · ${sizeText(d.files[0].size)}</p>`;
    view.innerHTML = html;
  }
  $('#d-play')?.addEventListener('click', () => startPlayback(d.next, 'here', d.nextStart));
  $('#d-where').addEventListener('click', () => chooseTarget(d.next || d.files[0]?.f, d.nextStart));
  $('#d-seen').addEventListener('click', async () => {
    try { await api('/api/watched', { id: c.id, w: c.watched ? 0 : 1 }); library = null; detail(id); } catch (e) { toast(e.message); }
  });
}

function sizeText(n) {
  if (!n) return '';
  const u = ['o', 'Ko', 'Mo', 'Go', 'To'];
  let i = 0;
  while (n >= 1000 && i < u.length - 1) { n /= 1000; i++; }
  return n.toFixed(i > 2 ? 1 : 0).replace('.', ',') + ' ' + u[i];
}

function epHTML(f) {
  const prog = f.duration > 0 && f.position > 0 && !f.watched ? `<div class="bar"><i style="width:${Math.round(f.position / f.duration * 100)}%"></i></div>` : '';
  const name = f.episode != null ? `${f.episode}. ${f.title || 'Épisode ' + f.episode}` : (f.title || f.name);
  return `<div class="ep ${f.watched ? 'watched' : ''}">
    <div class="still" style="${f.still ? `background-image:url('${esc(f.still)}')` : ''}">${prog}${f.watched ? '<span class="seen">vu</span>' : ''}</div>
    <div class="txt"><b>${esc(name)}</b><p>${esc(f.overview || [f.quality, sizeText(f.size)].filter(Boolean).join(' · '))}</p>
    <div style="margin-top:6px"><button class="btn small" data-play-file="${esc(f.f)}">▶ Lire</button><button class="btn alt small" data-where-file="${esc(f.f)}">Sur…</button></div></div></div>`;
}

document.addEventListener('click', async e => {
  const p = e.target.closest('[data-play-file]');
  if (p) { startPlayback(p.dataset.playFile, 'here', -1); return; }
  const w = e.target.closest('[data-where-file]');
  if (w) { chooseTarget(w.dataset.whereFile, -1); return; }
  const it = e.target.closest('[data-play-item]');
  if (it) {
    try { const d = await api('/api/item', { id: it.dataset.playItem }); if (d.next) startPlayback(d.next, 'here', d.nextStart); }
    catch (err) { toast(err.message); }
    return;
  }
  if (e.target.closest('[data-close]')) closeSheet();
});

// ———————————————————————————————— choix de l'écran

function openSheet(title, html) {
  $('#sheet-title').textContent = title;
  $('#sheet-body').innerHTML = html;
  $('#sheet').hidden = false;
}
function closeSheet() { $('#sheet').hidden = true; }

async function chooseTarget(fid, start) {
  if (!fid) return;
  openSheet('Regarder sur…', '<div class="state">Je cherche les télés…</div>');
  let now = null;
  try { now = await api('/api/now'); } catch (e) { /* on propose quand même le Mac et l'appareil */ }
  const tvs = now?.devices || [];
  let html = `<button class="opt" data-target="here"><span class="ico">📱</span><span>Cet appareil<small>Lecture ici, le Mac envoie la vidéo</small></span></button>
    <button class="opt" data-target="mac"><span class="ico">💻</span><span>Le Mac<small>Le lecteur de Strapontin s'ouvre sur le Mac</small></span></button>`;
  for (const d of tvs) {
    html += `<button class="opt" data-target="tv:${esc(d.id)}"><span class="ico">📺</span><span>${esc(d.name)}<small>${d.asleep ? 'Ne répond pas encore : le Mac essaiera de l’allumer' : 'Télé allumée'}</small></span></button>`;
  }
  if (!tvs.length) html += `<div class="state sec">Aucune télé trouvée sur le réseau${now?.scanning ? ' (recherche en cours)' : ''}.</div>`;
  $('#sheet-body').innerHTML = html;
  $('#sheet-body').querySelectorAll('[data-target]').forEach(b => b.addEventListener('click', () => {
    closeSheet();
    startPlayback(fid, b.dataset.target, start);
  }));
  if (!tvs.length) api('/api/tv', { do: 'scan' }).catch(() => {});
}

async function startPlayback(fid, target, start) {
  if (target === 'here') return playHere(fid, start, null);
  try {
    await api('/api/play', { f: fid, to: target, t: start ?? -1 });
    toast(target === 'mac' ? 'Lecture lancée sur le Mac.' : 'Envoyé à la télé.', true);
    location.hash = '#/remote';
  } catch (e) { toast(e.message); }
}

// ———————————————————————————————— lecteur sur l'appareil

const P = {
  el: $('#player'), video: $('#video'), info: null, hls: null, saveTimer: null, idleTimer: null,
  audio: null, sub: null, tracks: null, seeking: false, lastSaved: 0,
};
const abs = () => (P.info ? P.info.origin : 0) + (P.video.currentTime || 0);
const duration = () => P.info?.duration || (isFinite(P.video.duration) ? P.info.origin + P.video.duration : 0);

async function playHere(fid, start, audio) {
  const v = P.video;
  P.el.hidden = false;
  document.body.style.overflow = 'hidden';
  wait("Le Mac prépare la vidéo…");
  let info;
  try {
    info = await api('/api/play', { f: fid, to: 'here', t: start ?? -1, ...(audio != null ? { audio } : {}) });
  } catch (e) {
    wait(null);
    toast(e.message);
    if (!P.info) closePlayer();
    return;
  }
  stopMedia();
  P.info = info;
  P.audio = audio;
  if (!P.tracks || P.tracks.f !== fid) { P.tracks = null; P.sub = null; }
  $('#p-title').textContent = info.title;
  $('#p-sub').textContent = info.subtitle || '';
  $('#p-next').hidden = !info.next;
  const note = $('#p-note');
  note.hidden = !info.note;
  note.textContent = info.note ? 'Le Mac adapte la vidéo pour ce navigateur : ' + info.note + '.' : '';
  attachSubtitle();
  // HLS natif seulement chez Apple (Safari : plein écran, AirPlay, écran verrouillé) ; ailleurs hls.js, même si le
  // navigateur prétend savoir le lire
  const nativeHLS = /Apple/.test(navigator.vendor || '') && !!v.canPlayType('application/vnd.apple.mpegurl');
  if (info.mode === 'hls' && !nativeHLS) {
    // Chrome, Firefox… : hls.js (chargé à la demande) ; Safari lit le HLS lui-même
    await loadHlsJs();
    if (!window.Hls?.isSupported()) { wait(null); toast("Ce navigateur ne sait pas lire cette vidéo."); return; }
    P.hls = new Hls({ startPosition: 0, maxBufferLength: 60 });
    P.hls.on(Hls.Events.ERROR, (_, data) => { if (data.fatal) { wait(null); toast('Lecture impossible dans ce navigateur (' + data.details + ').'); } });
    P.hls.loadSource(info.url);
    P.hls.attachMedia(v);
  } else {
    v.src = info.url;
  }
  mediaSession(info);
  try { await v.play(); } catch (e) { wait(null); showControls(true); /* lecture bloquée sans geste : bouton ▶ */ }
  clearInterval(P.saveTimer);
  P.saveTimer = setInterval(saveProgress, 10000);
}

let hlsLoading = null;
function loadHlsJs() {
  if (window.Hls) return Promise.resolve();
  hlsLoading ||= new Promise(res => { const s = document.createElement('script'); s.src = '/app/hls.min.js'; s.onload = res; s.onerror = res; document.head.appendChild(s); });
  return hlsLoading;
}

function stopMedia() {
  const v = P.video;
  if (P.hls) { P.hls.destroy(); P.hls = null; }
  v.pause();
  [...v.querySelectorAll('track')].forEach(t => t.remove());
  v.removeAttribute('src');
  v.load();
}

function attachSubtitle() {
  const v = P.video;
  [...v.querySelectorAll('track')].forEach(t => t.remove());
  if (P.sub == null || !P.info) return;
  const t = document.createElement('track');
  t.kind = 'subtitles';
  t.label = 'Sous-titres';
  t.srclang = 'fr';
  t.default = true;
  t.src = '/api/subs?' + new URLSearchParams({ f: P.info.f, i: P.sub, origin: P.info.origin });
  t.addEventListener('error', () => toast("Les sous-titres n'ont pas pu être chargés."));
  v.appendChild(t);
  setTimeout(() => { for (const tt of v.textTracks) tt.mode = 'showing'; }, 50);
}

function wait(text) {
  $('#p-wait').hidden = !text;
  if (text) $('#p-wait-text').textContent = text;
}

function saveProgress(done) {
  if (!P.info) return;
  const t = abs(), d = duration();
  if (!(d > 0) || t < 1) return;
  if (!done && Math.abs(t - P.lastSaved) < 3) return;
  P.lastSaved = t;
  api('/api/progress', { f: P.info.f, t: t.toFixed(1), d: d.toFixed(1), ...(done ? { done: 1 } : {}) }).catch(() => {});
}

function closePlayer() {
  saveProgress();
  clearInterval(P.saveTimer);
  stopMedia();
  P.info = null;
  P.el.hidden = true;
  document.body.style.overflow = '';
  library = null;
  if (location.hash.startsWith('#/item/')) route();
}

function seekTo(t) {
  if (!P.info) return;
  const d = duration();
  t = Math.max(0, d ? Math.min(t, d - 2) : t);
  const v = P.video;
  const rel = t - P.info.origin;
  if (P.info.mode === 'direct') { v.currentTime = t; return; }
  // dans ce que le Mac a déjà découpé (et pas trop loin derrière : effacé après 5 min) : avance directe
  let ok = rel >= 0 && rel > (v.currentTime || 0) - 240;
  if (ok) {
    ok = false;
    for (let i = 0; i < v.seekable.length; i++) if (rel >= v.seekable.start(i) && rel <= v.seekable.end(i) - 1) ok = true;
  }
  if (ok) { v.currentTime = rel; return; }
  // sinon le Mac recommence la découpe à cette position
  playHere(P.info.f, t, P.audio);
}

function showControls(stay) {
  P.el.classList.remove('idle');
  clearTimeout(P.idleTimer);
  if (!stay && !P.video.paused) P.idleTimer = setTimeout(() => P.el.classList.add('idle'), 3500);
}

function mediaSession(info) {
  if (!('mediaSession' in navigator)) return;
  try {
    navigator.mediaSession.metadata = new MediaMetadata({ title: info.title, artist: info.subtitle || 'Strapontin', artwork: [{ src: '/icon.png', sizes: '180x180', type: 'image/png' }] });
    navigator.mediaSession.setActionHandler('seekbackward', () => seekTo(abs() - 10));
    navigator.mediaSession.setActionHandler('seekforward', () => seekTo(abs() + 30));
    navigator.mediaSession.setActionHandler('play', () => P.video.play());
    navigator.mediaSession.setActionHandler('pause', () => P.video.pause());
  } catch (e) { /* navigateur partiel */ }
}

(() => {
  const v = P.video, seek = $('#p-seek');
  v.addEventListener('playing', () => { wait(null); $('#p-play').textContent = '❚❚'; showControls(); });
  v.addEventListener('pause', () => { $('#p-play').textContent = '▶'; showControls(true); saveProgress(); });
  v.addEventListener('waiting', () => wait('Chargement…'));
  v.addEventListener('canplay', () => wait(null));
  v.addEventListener('timeupdate', () => {
    if (!P.info) return;
    const t = abs(), d = duration();
    $('#p-pos').textContent = fmt(t);
    $('#p-dur').textContent = d ? '-' + fmt(d - t) : '';
    if (!P.seeking && d) seek.value = Math.round(t / d * 1000);
  });
  v.addEventListener('ended', () => {
    // fin de la découpe : vraie fin si on est au bout du fichier
    const d = duration();
    if (d && abs() < d - 20) return;
    saveProgress(true);
    if (P.info?.next) playHere(P.info.next, 0, null); else closePlayer();
  });
  v.addEventListener('error', () => {
    if (!P.info) return;
    wait(null);
    const c = v.error ? v.error.code : 0;
    toast(c === 4 ? "Ce navigateur refuse ce format de vidéo." : "La lecture s'est interrompue (code " + c + ").");
  });
  seek.addEventListener('input', () => { P.seeking = true; const d = duration(); if (d) $('#p-pos').textContent = fmt(seek.value / 1000 * d); showControls(true); });
  seek.addEventListener('change', () => { P.seeking = false; const d = duration(); if (d) seekTo(seek.value / 1000 * d); showControls(); });
  $('#p-play').addEventListener('click', () => { v.paused ? v.play() : v.pause(); });
  $('#p-back').addEventListener('click', () => { seekTo(abs() - 10); showControls(); });
  $('#p-fwd').addEventListener('click', () => { seekTo(abs() + 30); showControls(); });
  $('#p-close').addEventListener('click', closePlayer);
  $('#p-next').addEventListener('click', () => { saveProgress(true); playHere(P.info.next, 0, null); });
  $('#p-full').addEventListener('click', () => {
    if (v.webkitEnterFullscreen && !document.fullscreenEnabled) v.webkitEnterFullscreen();
    else if (document.fullscreenElement) document.exitFullscreen();
    else (P.el.requestFullscreen?.() || v.webkitEnterFullscreen?.());
  });
  $('#p-tracks').addEventListener('click', tracksSheet);
  P.el.addEventListener('click', e => { if (e.target === v || e.target === P.el) { P.el.classList.contains('idle') ? showControls() : P.el.classList.add('idle'); } });
  addEventListener('pagehide', () => saveProgress());
  document.addEventListener('visibilitychange', () => { if (document.hidden) saveProgress(); });
})();

async function tracksSheet() {
  if (!P.info) return;
  openSheet('Audio et sous-titres', '<div class="state">Je lis les pistes du fichier…</div>');
  try {
    if (!P.tracks || P.tracks.f !== P.info.f) P.tracks = { f: P.info.f, ...(await api('/api/tracks', { f: P.info.f })) };
  } catch (e) { $('#sheet-body').innerHTML = `<div class="msg">${esc(e.message)}</div>`; return; }
  const t = P.tracks;
  let html = '<div class="lab sec">Son</div>';
  html += t.audio.map(a => `<button class="opt ${(P.audio ?? -1) === a.index || (P.audio == null && a.isDefault) ? 'on' : ''}" data-audio="${a.index}">${esc(a.label)}</button>`).join('') || '<div class="state">Aucune piste son.</div>';
  html += '<div class="lab sec">Sous-titres</div>';
  html += `<button class="opt ${P.sub == null ? 'on' : ''}" data-sub="off">Aucun</button>`;
  html += t.subtitles.map(s => `<button class="opt ${P.sub === s.index ? 'on' : ''}" data-sub="${s.index}" ${s.text ? '' : 'disabled'}>${esc(s.label)}${s.text ? '' : '<small>Sous-titres en image : pas encore lisibles ici</small>'}</button>`).join('');
  $('#sheet-body').innerHTML = html;
  $('#sheet-body').querySelectorAll('[data-audio]').forEach(b => b.addEventListener('click', () => {
    closeSheet();
    const idx = +b.dataset.audio;
    if (idx === P.audio) return;
    playHere(P.info.f, abs(), idx);
  }));
  $('#sheet-body').querySelectorAll('[data-sub]').forEach(b => b.addEventListener('click', () => {
    closeSheet();
    P.sub = b.dataset.sub === 'off' ? null : +b.dataset.sub;
    attachSubtitle();
    if (P.sub != null) toast('Sous-titres en cours de chargement…', true);
  }));
}

// ———————————————————————————————— télécommande

async function remote() {
  view.innerHTML = '<div class="remote"><div class="lab">Télécommande</div><h1>Ce qui joue</h1><div id="r-body"><div class="loading">…</div></div></div>';
  let stop = false, timer;
  const tick = async () => {
    if (stop) return;
    try { drawRemote(await api('/api/now')); }
    catch (e) { const b = $('#r-body'); if (b) b.innerHTML = `<div class="empty">${esc(e.message)}</div>`; }
    if (!stop) timer = setTimeout(tick, 1000);
  };
  leaving = () => { stop = true; clearTimeout(timer); };
  tick();
}

let dragging = null;
function drawRemote(n) {
  const b = $('#r-body');
  if (!b || dragging) return;
  let html = '';
  if (n.mac) html += remoteCard('mac', '💻 Le Mac', n.mac.title, n.mac.subtitle, n.mac.paused ? 'En pause' : 'Lecture', null, n.mac.position, n.mac.duration, n.mac.volume, 100, n.mac.muted, n.mac);
  if (n.tv) {
    const st = { playing: 'Lecture', paused: 'En pause', buffering: 'Chargement…', preparing: n.tv.message || 'Préparation…', failed: 'Échec', ended: 'Terminé', reconnecting: 'Nouvel essai…' }[n.tv.phase] || n.tv.phase;
    html += remoteCard('tv', '📺 ' + n.tv.device, n.tv.title, n.tv.subtitle, st, n.tv.phase === 'failed' || n.tv.phase === 'reconnecting' ? n.tv.message : null, n.tv.position, n.tv.duration || 0, n.tv.volume ?? 0, 100, n.tv.muted, n.tv);
  }
  if (!html) html = `<div class="card glass"><div class="state">Rien ne joue sur le Mac ni sur une télé.</div><p class="state">Lance une vidéo depuis une fiche avec « Sur… ».</p></div>`;
  html += `<div class="lab sec" style="margin-top:22px">Télés du réseau</div>`;
  html += n.devices.length ? n.devices.map(d => `<div class="state">📺 ${esc(d.name)}${d.asleep ? ' · ne répond pas encore' : ''}</div>`).join('') : `<div class="state">Aucune télé trouvée${n.scanning ? ' (recherche…)' : ''}.</div>`;
  html += `<button class="btn alt small" style="margin-top:8px" data-r="tv" data-do="scan">Chercher les télés</button>`;
  b.innerHTML = html;
}

function remoteCard(who, where, title, sub, state, message, pos, dur, vol, volMax, muted, s) {
  const opts = (list, none) => (none ? `<option value="-1">${none}</option>` : '') + list.map(t => `<option value="${t.index}" ${t.isDefault ? 'selected' : ''}>${esc(t.label)}</option>`).join('');
  const subSelected = s.subtitles.some(t => t.isDefault);
  return `<div class="card glass">
    <div class="where"><span class="lab">${esc(where)}</span><span class="state">${esc(state)}</span></div>
    <h1>${esc(title)}</h1>${sub ? `<div class="state">${esc(sub)}</div>` : ''}
    ${message ? `<div class="msg">${esc(message)}</div>` : ''}
    ${dur > 0 ? `<div class="r-time"><span>${fmt(pos)}</span><input type="range" min="0" max="${Math.round(dur)}" value="${Math.round(pos)}" data-r="${who}" data-range="seek"><span>${fmt(dur)}</span></div>` : ''}
    <div class="ctrls">
      <button class="icon" data-r="${who}" data-do="previous" ${s.hasPrevious ? '' : 'disabled'} aria-label="Précédent">⏮</button>
      <button class="icon big" data-r="${who}" data-do="skip" data-v="-10" aria-label="Reculer de 10 s">↺<small>10</small></button>
      <button class="icon huge" data-r="${who}" data-do="pause" aria-label="Lecture ou pause">${state === 'En pause' ? '▶' : '❚❚'}</button>
      <button class="icon big" data-r="${who}" data-do="skip" data-v="30" aria-label="Avancer de 30 s">↻<small>30</small></button>
      <button class="icon" data-r="${who}" data-do="next" ${s.hasNext ? '' : 'disabled'} aria-label="Suivant">⏭</button>
    </div>
    <div class="vol"><button class="icon" data-r="${who}" data-do="mute" aria-label="Couper le son">${muted ? '🔇' : '🔊'}</button><input type="range" min="0" max="${volMax}" value="${Math.round(vol)}" data-r="${who}" data-range="volume"></div>
    <div class="selects">
      ${s.audio.length > 1 ? `<select data-r="${who}" data-sel="audio" aria-label="Piste son">${opts(s.audio)}</select>` : ''}
      ${s.subtitles.length ? `<select data-r="${who}" data-sel="sub" aria-label="Sous-titres">${opts(s.subtitles, 'Sans sous-titres').replace(subSelected ? '' : '<option value="-1">', subSelected ? '' : '<option value="-1" selected>')}</select>` : ''}
    </div>
    <div style="margin-top:12px">${who === 'mac' ? `<button class="btn alt small" data-r="mac" data-do="fullscreen">Plein écran</button><button class="btn alt small" data-r="mac" data-do="close">Fermer le lecteur</button>` : `${message ? `<button class="btn small" data-r="tv" data-do="retry">Réessayer</button>` : ''}<button class="btn alt small" data-r="tv" data-do="stop">Arrêter</button>`}</div>
  </div>`;
}

async function remoteCommand(who, what, v) {
  try {
    await api('/api/' + who, { do: what, ...(v != null ? { v } : {}) });
    if (what === 'scan') toast('Recherche des télés…', true);
  } catch (e) { toast(e.message); }
}

document.addEventListener('click', e => {
  const b = e.target.closest('button[data-r][data-do]');
  if (b && !b.disabled) remoteCommand(b.dataset.r, b.dataset.do, b.dataset.v ?? null);
});
document.addEventListener('input', e => { if (e.target.matches('input[data-range]')) dragging = e.target; });
// un menu ouvert ne doit pas être redessiné sous le doigt
document.addEventListener('focusin', e => { if (e.target.matches('select[data-sel]')) dragging = e.target; });
document.addEventListener('focusout', e => { if (e.target === dragging) dragging = null; });
document.addEventListener('change', e => {
  const t = e.target;
  if (t.matches('input[data-range]')) { dragging = null; remoteCommand(t.dataset.r, t.dataset.range, t.value); }
  if (t.matches('select[data-sel]')) { dragging = null; remoteCommand(t.dataset.r, t.dataset.sel, t.value); }
});

// ———————————————————————————————— point de la télécommande dans le menu

async function nowDot() {
  try { const n = await api('/api/now'); $('#nowdot').hidden = !(n.mac || n.tv); } catch (e) { /* silencieux : le message vient des pages */ }
}
setInterval(() => { if (!document.hidden) nowDot(); }, 8000);

route();
nowDot();
