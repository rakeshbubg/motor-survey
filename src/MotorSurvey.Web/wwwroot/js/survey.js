// Client survey: consent -> live photos -> AI check -> review & sign -> done.
(() => {
  'use strict';
  const token = decodeURIComponent(location.pathname.split('/').filter(Boolean).pop() || '');
  const $ = s => document.querySelector(s);
  const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const app = $('#app'), dock = $('#dock'), dockIn = $('#dockIn');

  const stored = () => { try { return localStorage.getItem('ms-lang'); } catch { return null; } };
  let lang = stored() || ((navigator.language || '').toLowerCase().startsWith('ar') ? 'ar' : 'en');
  let D = null;                 // survey data from the server
  let loc = null, locDenied = false, watchId = null;
  const thumbs = {}, upState = {};   // slot -> objectURL / 'up' | 'ok' | 'fail'
  let pollTimer = null;

  // Strings carry {co} for the insurance company that sent the link (from the server, per claim).
  const coName = () => { const c = D && D.company; return (c && (lang === 'ar' ? (c.nameAr || c.name) : c.name)) || (lang === 'ar' ? 'شركة التأمين' : 'your insurer'); };
  const sub = v => typeof v === 'string' ? v.split('{co}').join(coName()) : Array.isArray(v) ? v.map(sub) : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, sub(x)])) : v;
  let Lc = null, Lkey = '';
  const L = () => { const k = lang + '|' + coName(); if (k !== Lkey) { Lkey = k; Lc = sub(window.I18N[lang]); } return Lc; };
  // values (claim no., plate, names) are wrapped in Unicode isolates so they read correctly inside Arabic text
  const t = (k, vars) => String(L()[k] ?? k).replace(/\{(\w+)\}/g, (_, n) => '\u2068' + (vars?.[n] ?? '') + '\u2069');
  const slotName = s => L().slots[s.key] || s.label;

  function applyLang() {
    document.documentElement.lang = lang;
    document.documentElement.dir = lang === 'ar' ? 'rtl' : 'ltr';
    $('#lang').textContent = L().langBtn;
    document.querySelectorAll('[data-t=brand]').forEach(e => e.textContent = L().brand);
    document.querySelector('[data-t=brandSub]').textContent = L().brandSub;
    document.title = `${L().brand} · ${L().brandSub}`;
    const lg = $('#coLogo'), c = D && D.company;
    if (lg && c && c.logo && lg.dataset.src !== c.logo) { lg.dataset.src = c.logo; lg.onload = () => lg.classList.remove('hide'); lg.onerror = () => lg.classList.add('hide'); lg.src = c.logo; }
  }
  $('#lang').onclick = () => { lang = lang === 'ar' ? 'en' : 'ar'; try { localStorage.setItem('ms-lang', lang); } catch { } applyLang(); render(); };

  // ---------- API ----------
  async function api(path, opt = {}) {
    let r;
    try { r = await fetch(`/api/survey/${encodeURIComponent(token)}${path}`, opt); }
    catch { throw Object.assign(new Error('network'), { code: 'network' }); }
    const j = await r.json().catch(() => ({}));
    if (!r.ok) throw Object.assign(new Error(j.error || r.status), { code: j.error || 'network', status: r.status });
    return j;
  }
  const post = (p, body) => api(p, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body || {}) });

  // ---------- screens ----------
  function steps(i) { return `<ol class="steps">${L().steps.map((s, j) => `<li class="${j < i ? 'done' : j === i ? 'on' : ''}">${j + 1}. ${esc(s)}</li>`).join('')}</ol>`; }
  function setDock(html) { if (!html) { dock.classList.add('hide'); dockIn.innerHTML = ''; return; } dock.classList.remove('hide'); dockIn.innerHTML = html; }

  function render() {
    clearTimeout(pollTimer);
    if (!D) return;
    if (D.error) return renderError(D.error);
    if (D.done) return renderDone();
    if (!D.consent) return renderConsent();
    if (D.status === 'Analysing') return renderAnalysing();
    if (D.status === 'ReadyToSign') return renderReview();
    return renderCapture();
  }

  function renderError(code) {
    setDock('');
    const [h, p] = L().errors[code] || L().errors.network;
    app.innerHTML = `<div class="card" style="margin-top:24px"><h1>${esc(h)}</h1><p>${esc(p)}</p>${code === 'network' ? `<button class="p" id="rt">${esc(t('retry'))}</button>` : ''}</div>`;
    $('#rt')?.addEventListener('click', load);
  }

  function renderConsent() {
    const v = D.vehicle;
    app.innerHTML = `${steps(0)}<div class="grid2"><section>
      <p class="mut">${esc(t('hello', { name: D.customerName }))}</p>
      <h1>${esc(t('title', { claim: D.claimNo }))}</h1>
      <p>${esc(t('intro', { car: `${v.make} ${v.model}`, plate: v.plateNo }))}</p>
      <label class="check"><input type="checkbox" id="agree"><span>${esc(t('agree'))}</span></label>
      <p class="err" id="cErr" role="alert"></p></section>
      <section class="card"><h3>${esc(t('needTitle'))}</h3><p class="mut">${esc(t('need'))}</p></section></div>`;
    setDock(`<button class="p w100" id="go" disabled>${esc(t('start'))}</button>`);
    $('#agree').onchange = e => $('#go').disabled = !e.target.checked;
    $('#go').onclick = startConsent;
  }

  async function startConsent() {
    const go = $('#go'); go.disabled = true; go.textContent = t('locating');
    await getLocation();
    if (!loc) {
      if (!D.requireGps) return sendConsent();
      $('#cErr').innerHTML = '';
      gpsHelp($('#cErr'));
      setDock(`<button class="p w100" id="go">${esc(t('retry'))}</button>`);
      $('#go').onclick = startConsent;
      return;
    }
    await sendConsent();
  }
  async function sendConsent() {
    try { D = await post('/consent', { agree: true, lat: loc?.lat, lng: loc?.lng, acc: loc?.acc, language: lang }); startWatch(); render(); }
    catch (e) { fail(e); }
  }

  function getLocation() {
    return new Promise(res => {
      if (!navigator.geolocation) return res();
      navigator.geolocation.getCurrentPosition(p => { setLoc(p); res(); }, () => { locDenied = true; res(); }, { enableHighAccuracy: true, timeout: 10000, maximumAge: 30000 });
    });
  }
  function setLoc(p) { loc = { lat: +p.coords.latitude.toFixed(6), lng: +p.coords.longitude.toFixed(6), acc: Math.round(p.coords.accuracy), t: Date.now() }; }
  // GPS is required for every photo: fresh fix (under 2 min) or ask again
  async function ensureLocation() {
    if (!D.requireGps) return true;
    if (loc && Date.now() - loc.t < 120000) return true;
    await getLocation();
    if (loc) { startWatch(); return true; }
    const m = document.createElement('div'); m.className = 'modal'; m.setAttribute('role', 'dialog');
    m.innerHTML = `<div class="card stack" id="gpsBox"></div>`;
    gpsHelp(m.querySelector('#gpsBox'));
    m.querySelector('#gpsBox').insertAdjacentHTML('beforeend', `<button class="p w100" id="gpsOk">${esc(t('retry'))}</button><button class="ghost w100" id="gpsX">${esc(t('cancel'))}</button>`);
    document.body.appendChild(m);
    return await new Promise(res => {
      m.querySelector('#gpsX').onclick = () => { m.remove(); res(false); };
      m.querySelector('#gpsOk').onclick = async () => { m.remove(); res(await ensureLocation()); };
    });
  }
  function gpsHelp(el) {
    const ua = navigator.userAgent, ios = /iPhone|iPad|iPod/i.test(ua), android = /Android/i.test(ua);
    const inApp = /FBAN|FBAV|Instagram|WhatsApp|Line\/|Snapchat|wv\)/i.test(ua);
    el.insertAdjacentHTML('beforeend', `<div role="alert"><h3 style="margin:0 0 6px">📍 ${esc(t('gpsTitle'))}</h3><p>${esc(t('gpsIntro'))}</p>
      <ul style="padding-inline-start:18px;margin:0 0 10px">${inApp ? `<li><b>${esc(t('gpsInApp'))}</b></li>` : ''}${ios || !android ? `<li>${esc(t('gpsIos'))}</li>` : ''}${android || !ios ? `<li>${esc(t('gpsAndroid'))}</li>` : ''}</ul>
      <button class="sm" type="button" data-copy>${esc(t('copyLink'))}</button></div>`);
    el.querySelector('[data-copy]').onclick = async e => { try { await navigator.clipboard.writeText(location.href); e.target.textContent = t('copied'); } catch { } };
  }
  function startWatch() { if (navigator.geolocation && watchId == null) watchId = navigator.geolocation.watchPosition(setLoc, () => { }, { enableHighAccuracy: true, maximumAge: 15000 }); }

  // ---------- capture ----------
  const has = k => D.photos.some(p => p.slot === k);
  function carSvg() {
    const pos = { front: [100, 16], fr: [176, 56], right: [190, 200], rr: [176, 344], rear: [100, 384], rl: [24, 344], left: [10, 200], fl: [24, 56], top: [100, 220] };
    const dots = D.slots.filter(s => s.required).map((s, i) => [s, i]).filter(([s]) => pos[s.key]).map(([s, i]) => {
      const [x, y] = pos[s.key] || [0, 0], on = has(s.key);
      return `<g class="pdot" data-slot="${s.key}" role="button" tabindex="0" aria-label="${esc((i + 1) + '. ' + slotName(s))}" style="cursor:pointer"><circle cx="${x}" cy="${y}" r="22" fill="transparent"/><circle cx="${x}" cy="${y}" r="14" fill="${on ? '#FFE14D' : 'var(--bg)'}" stroke="currentColor" stroke-width="2"/><text x="${x}" y="${y + 5}" text-anchor="middle" font-size="13" font-weight="700" fill="${on ? '#111' : 'currentColor'}" pointer-events="none">${i + 1}</text></g>`;
    }).join('');
    return `<svg viewBox="-8 0 216 400" role="img" aria-label="${esc(t('count', { n: D.slots.filter(s => s.required && has(s.key)).length, total: D.slots.filter(s => s.required).length }))}" dir="ltr" style="color:var(--ink)">
      <rect x="48" y="44" width="104" height="312" rx="44" fill="var(--con2)" stroke="currentColor" stroke-width="2"/>
      <path d="M62 120 Q100 98 138 120 L132 160 Q100 150 68 160Z" fill="var(--bg)" stroke="currentColor" stroke-width="1.5"/>
      <path d="M68 280 Q100 290 132 280 L138 310 Q100 326 62 310Z" fill="var(--bg)" stroke="currentColor" stroke-width="1.5"/>
      ${[[40, 100], [148, 100], [40, 290], [148, 290]].map(([x, y]) => `<rect x="${x}" y="${y}" width="12" height="40" rx="4" fill="currentColor"/>`).join('')}
      <text x="100" y="68" text-anchor="middle" font-size="10" fill="currentColor" opacity=".7">${esc(L().front)}</text>${dots}</svg>`;
  }

  function renderCapture() {
    const req = D.slots.filter(s => s.required);
    app.innerHTML = `${steps(1)}<div class="grid2"><section><h2>${esc(t('takeTitle'))}</h2><p class="mut">${esc(t('takeHint'))}</p>
      <div class="plan" id="plan">${carSvg()}</div>${locDenied && !loc ? `<p class="err">${esc(t('gpsOff'))}</p>` : ''}</section>
      <section class="slots" id="slots">${D.slots.map((s, i) => slotHtml(s, i)).join('')}</section></div>`;
    app.querySelectorAll('#slots [data-slot]').forEach(b => b.onclick = () => chooseSource(D.slots.find(s => s.key === b.dataset.slot)));
    bindPlan();
    D.photos.forEach(p => { if (!thumbs[p.slot]) loadThumb(p.slot); });
    updateDock();
    loadDetector();   // start loading the car check in the background
  }
  function bindPlan() {
    document.querySelectorAll('#plan .pdot').forEach(g => {
      const go = () => { if (upState[g.dataset.slot] !== 'up') chooseSource(D.slots.find(s => s.key === g.dataset.slot)); };
      g.addEventListener('click', go);
      g.addEventListener('keydown', e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); go(); } });
    });
  }
  function slotHtml(s, i) {
    const st = upState[s.key], done = has(s.key);
    const status = st === 'up' ? t('uploading') : st === 'fail' ? t('failed') : done ? '✓ ' + t('uploaded') : t('notTaken');
    return `<div class="slot ${done ? 'done' : ''} ${st === 'fail' ? 'bad' : ''}" id="sl-${s.key}">
      ${thumbs[s.key] ? `<img class="th" src="${thumbs[s.key]}" alt="">` : '<div class="th"></div>'}
      <div><b>${s.required ? (i + 1) + '. ' : ''}${esc(slotName(s))}</b>${s.required ? ` <span class="req">${esc(t('required'))}</span>` : ''}<div class="st">${esc(status)}</div></div>
      <button class="sm ${done ? '' : 'p'}" data-slot="${s.key}" ${st === 'up' ? 'disabled' : ''}>${esc(done ? t('retake') : t('take'))}</button></div>`;
  }
  function refreshSlot(key) {
    const s = D.slots.find(x => x.key === key), i = D.slots.indexOf(s);
    const el = $('#sl-' + key); if (!el) return;
    el.outerHTML = slotHtml(s, i);
    $(`#slots [data-slot="${key}"]`).onclick = () => chooseSource(s);
    $('#plan').innerHTML = carSvg();
    bindPlan();
    updateDock();
  }
  function updateDock() {
    const total = D.slots.filter(s => s.required).length;
    const n = D.slots.filter(s => s.required && has(s.key)).length, busy = Object.values(upState).includes('up');
    setDock(`<div class="row" style="justify-content:space-between"><span>${esc(t('count', { n, total }))}</span></div><div class="bar"><i style="width:${n / total * 100}%"></i></div>
      <button class="p w100" id="runAi" ${n < total || busy ? 'disabled' : ''}>${esc(n < total ? t('needMore', { n: total - n }) : t('runAi'))}</button>`);
    $('#runAi').onclick = async () => { $('#runAi').disabled = true; try { D = await post('/analyze'); render(); } catch (e) { fail(e); } };
  }
  async function loadThumb(slot) {
    try { const r = await fetch(`/api/survey/${encodeURIComponent(token)}/photos/${slot}`); if (r.ok) { thumbs[slot] = URL.createObjectURL(await r.blob()); refreshSlot(slot); } } catch { }
  }

  // ---------- car check (TensorFlow.js COCO-SSD, runs on the phone; never blocks if it can't load) ----------
  const EXTERIOR = ['front', 'fr', 'right', 'rr', 'rear', 'rl', 'left', 'fl', 'top'];
  const tries = {};
  let detectorP = null;
  const loadScript = src => new Promise((ok, no) => { const s = document.createElement('script'); s.src = src; s.onload = ok; s.onerror = no; document.head.appendChild(s); });
  function loadDetector() {
    if (detectorP) return detectorP;
    detectorP = (async () => {
      try {
        if (!window.tf) await loadScript('/lib/tf.min.js');
        if (!window.cocoSsd) await loadScript('/lib/coco-ssd.min.js');
        // 1) weights hosted on our own server (downloaded at build), 2) Google's hosted copy
        for (const cfg of [{ base: 'lite_mobilenet_v2', modelUrl: '/lib/coco-ssd-lite/model.json' }, { base: 'lite_mobilenet_v2' }]) {
          try { return await window.cocoSsd.load(cfg); } catch { }
        }
      } catch { }
      return null;
    })();
    return detectorP;
  }
  async function carCheck(slot, img) {
    if (!EXTERIOR.includes(slot.key)) return { ok: true, skipped: true };
    const det = await Promise.race([loadDetector(), new Promise(r => setTimeout(() => r(null), 12000))]);
    if (!det) return { ok: true, skipped: true };
    const max = 640, sc = Math.min(1, max / Math.max(img.width, img.height));
    const c = document.createElement('canvas'); c.width = Math.round(img.width * sc); c.height = Math.round(img.height * sc);
    c.getContext('2d').drawImage(img, 0, 0, c.width, c.height);
    try {
      const preds = await det.detect(c, 10, 0.3);
      const best = preds.filter(p => ['car', 'truck', 'bus'].includes(p.class))
        .map(p => ({ score: p.score, area: (p.bbox[2] * p.bbox[3]) / (c.width * c.height) }))
        .sort((x, y) => y.score * y.area - x.score * x.area)[0];
      return { ok: !!best && best.score >= 0.5 && best.area >= 0.12, best };
    } catch { return { ok: true, skipped: true }; }
  }

  // ---------- choose: live camera or gallery ----------
  function chooseSource(slot) {
    if (!D.allowGallery) return openCamera(slot);
    const m = document.createElement('div'); m.className = 'modal sheet'; m.setAttribute('role', 'dialog');
    m.innerHTML = `<div class="card stack"><h3 style="margin:0">${esc(t('srcTitle', { slot: slotName(slot) }))}</h3>
      <button class="p w100" id="srcCam">📷 ${esc(t('srcCamera'))}</button>
      <button class="w100" id="srcGal">🖼 ${esc(t('srcGallery'))}</button>
      <button class="ghost w100" id="srcX">${esc(t('cancel'))}</button></div>`;
    document.body.appendChild(m);
    const close = () => m.remove();
    m.onclick = e => { if (e.target === m) close(); };
    m.querySelector('#srcX').onclick = close;
    m.querySelector('#srcCam').onclick = () => { close(); openCamera(slot); };
    m.querySelector('#srcGal').onclick = () => { close(); pickFile(slot, '#fileGal'); };
    m.querySelector('#srcCam').focus();
  }
  function pickFile(slot, sel) {
    const inp = $(sel); inp.value = '';
    inp.onchange = async () => {
      const f = inp.files[0]; if (!f) return;
      try { review(slot, await loadImage(f), false); } catch { alertBox(t('camErr')); }
    };
    inp.click();
  }

  // ---------- which way the phone is held (tilt sensor; works even with rotation lock on) ----------
  let tilt = 0;            // degrees to turn the photo clockwise: 0, 90, -90 or 180
  let tiltOn = false;
  function onTilt(e) {
    const b = e.beta, g = e.gamma; if (b == null || g == null) return;
    if (Math.abs(g) > 55 && Math.abs(b) < 45) tilt = g > 0 ? 90 : -90;   // landscape: right side down -> turn clockwise
    else if (b < -45) tilt = 180;                                       // upside down
    else if (b > 35) tilt = 0;                                          // normal upright portrait
  }
  async function startTilt() {
    if (tiltOn || !window.DeviceOrientationEvent) return;
    try { if (typeof DeviceOrientationEvent.requestPermission === 'function' && (await DeviceOrientationEvent.requestPermission()) !== 'granted') return; } catch { return; }
    addEventListener('deviceorientation', onTilt); tiltOn = true;
  }
  /** The page itself already turned (rotation lock off): the camera image is upright, no extra turn. */
  const pageTurned = () => Math.abs((screen.orientation && screen.orientation.angle) ?? window.orientation ?? 0) % 180 === 90;
  function rotateCanvas(src, deg) {
    deg = ((deg % 360) + 360) % 360; if (!deg) return src;
    const c = document.createElement('canvas'), q = deg % 180 !== 0;
    c.width = q ? src.height : src.width; c.height = q ? src.width : src.height;
    const x = c.getContext('2d'); x.translate(c.width / 2, c.height / 2); x.rotate(deg * Math.PI / 180); x.drawImage(src, -src.width / 2, -src.height / 2);
    return c;
  }

  // ---------- live camera ----------
  let stream = null;
  async function openCamera(slot) {
    startTilt();
    if (!(await ensureLocation())) return;
    const live = window.isSecureContext && navigator.mediaDevices?.getUserMedia;
    if (!live) {
      if (!D.allowFileFallback && !D.allowGallery) return alertBox(t('httpsNeeded'));
      return pickFile(slot, '#fileCam');
    }
    const ov = document.createElement('div');
    ov.className = 'cam'; ov.setAttribute('role', 'dialog'); ov.setAttribute('aria-label', slotName(slot));
    ov.innerHTML = `<video playsinline autoplay muted></video><div class="frame"></div>
      <div class="ctop"><b>${esc(slotName(slot))}</b><button class="sm" id="camX">${esc(t('camClose'))}</button></div>
      <div class="cbot"><span class="qmsg">${esc((L().hints || {})[/^close/.test(slot.key) ? 'close' : slot.key] || t('camHint'))}</span><button class="shutter" id="shot" aria-label="${esc(t('shutter'))}"></button></div>`;
    document.body.appendChild(ov);
    const close = () => { stopStream(); ov.remove(); };
    ov.querySelector('#camX').onclick = close;
    try {
      stream = await navigator.mediaDevices.getUserMedia({ audio: false, video: { facingMode: { ideal: 'environment' }, width: { ideal: 1920 }, height: { ideal: 1440 } } });
      const v = ov.querySelector('video'); v.srcObject = stream; await v.play().catch(() => { });
      ov.querySelector('#shot').onclick = () => {
        if (!v.videoWidth) return;
        let c = document.createElement('canvas'); c.width = v.videoWidth; c.height = v.videoHeight;
        c.getContext('2d').drawImage(v, 0, 0);
        if (!pageTurned() && c.height > c.width) c = rotateCanvas(c, tilt);   // phone turned sideways with rotation lock on
        close(); review(slot, c, true, new Date());
      };
    } catch {
      close();
      if (D.allowFileFallback || D.allowGallery) pickFile(slot, '#fileCam');
      else alertBox(t('camErr'));
    }
  }
  function stopStream() { stream?.getTracks().forEach(tr => tr.stop()); stream = null; }
  async function loadImage(file) {
    try { return await createImageBitmap(file, { imageOrientation: 'from-image' }); }
    catch { return await new Promise((ok, no) => { const i = new Image(); i.onload = () => ok(i); i.onerror = no; i.src = URL.createObjectURL(file); }); }
  }

  function quality(img, slot) {
    const w = 200, h = Math.max(2, Math.round(200 * img.height / img.width));
    const c = document.createElement('canvas'); c.width = w; c.height = h;
    const x = c.getContext('2d', { willReadFrequently: true }); x.drawImage(img, 0, 0, w, h);
    const d = x.getImageData(0, 0, w, h).data, g = new Float32Array(w * h); let sum = 0;
    for (let i = 0; i < w * h; i++) { g[i] = .299 * d[i * 4] + .587 * d[i * 4 + 1] + .114 * d[i * 4 + 2]; sum += g[i]; }
    const mean = sum / (w * h); let m = 0, m2 = 0, n = 0;
    const sorted = Float32Array.from(g).sort(), med = sorted[sorted.length >> 1];
    let same = 0; for (let i = 0; i < w * h; i++) if (Math.abs(g[i] - med) < 14) same++;
    // black frame / covered lens anywhere; "camera off" placeholder (one flat colour) only on whole-car positions,
    // because a close-up of a plain panel, the plate or the odometer can legitimately be mostly one colour
    const wholeCar = slot && !/^(close|plate|odo|vin|civil)/.test(slot.key);
    if (mean < 14 || (wholeCar && same / (w * h) > .92)) return ['blank'];
    for (let y = 1; y < h - 1; y++) for (let xx = 1; xx < w - 1; xx++) { const i = y * w + xx, l = 4 * g[i] - g[i - 1] - g[i + 1] - g[i - w] - g[i + w]; m += l; m2 += l * l; n++; }
    const sharp = n ? m2 / n - (m / n) ** 2 : 0, issues = [];
    if (img.width < 640 || img.height < 480) issues.push('low resolution');
    if (mean < 45) issues.push('too dark'); if (mean > 220) issues.push('too bright'); if (sharp < 35) issues.push('blurry');
    // glare / haze: a big washed-out bright area, or very low contrast across the photo
    let hot = 0, v2 = 0; for (let i = 0; i < w * h; i++) { if (g[i] > 235) hot++; v2 += (g[i] - mean) ** 2; }
    const contrast = Math.sqrt(v2 / (w * h));
    if (!issues.includes('too bright') && (hot / (w * h) > .22 || (contrast < 28 && mean > 90))) issues.push('glare');
    return issues;
  }
  function toJpeg(img, max = 1600, q = .85, lines = null) {
    const s = Math.min(1, max / Math.max(img.width, img.height));
    const c = document.createElement('canvas'); c.width = Math.round(img.width * s); c.height = Math.round(img.height * s);
    const x = c.getContext('2d'); x.drawImage(img, 0, 0, c.width, c.height);
    if (lines?.length) drawStamp(x, c.width, c.height, lines);
    return new Promise(r => c.toBlob(r, 'image/jpeg', q));
  }

  // ---------- photo stamp (date, time, location burned into the image) ----------
  let geoCache = null;
  async function placeName(p) {
    if (!p) return '';
    if (geoCache && Math.abs(geoCache.lat - p.lat) < .002 && Math.abs(geoCache.lng - p.lng) < .002 && geoCache.lang === lang) return geoCache.name;
    try {
      const ac = new AbortController(), tm = setTimeout(() => ac.abort(), 3000);
      const r = await fetch(`https://nominatim.openstreetmap.org/reverse?format=jsonv2&zoom=17&lat=${p.lat}&lon=${p.lng}&accept-language=${lang === 'ar' ? 'ar,en' : 'en'}`, { signal: ac.signal });
      clearTimeout(tm);
      const j = await r.json(), a = j.address || {};
      const name = [a.road || a.pedestrian || a.neighbourhood, a.suburb || a.city_district || a.quarter, a.city || a.town || a.village || a.state, a.country].filter(Boolean).filter((v, i, arr) => arr.indexOf(v) === i).join(', ') || j.display_name || '';
      geoCache = { lat: p.lat, lng: p.lng, lang, name }; return name;
    } catch { return ''; }
  }
  function stampLines(slot, at, p, place) {
    const pad = n => String(n).padStart(2, '0'), off = -at.getTimezoneOffset();
    const tz = 'GMT' + (off >= 0 ? '+' : '-') + pad(Math.floor(Math.abs(off) / 60)) + ':' + pad(Math.abs(off) % 60);
    const date = `${pad(at.getDate())} ${['Jan','Feb','Mar','Apr','May','Jun','Jul','Aug','Sep','Oct','Nov','Dec'][at.getMonth()]} ${at.getFullYear()}`;
    const time = `${pad(at.getHours())}:${pad(at.getMinutes())}:${pad(at.getSeconds())} ${tz}`;
    const out = [`${date}  ${time}`];
    if (place) out.push(place);
    out.push(p ? `GPS ${p.lat.toFixed(6)}, ${p.lng.toFixed(6)}${p.acc ? `  (±${p.acc} m)` : ''}` : 'GPS unavailable');
    out.push(`${D.claimNo} · ${slotName(slot)} · Uni Claims`);
    return out;
  }
  function drawStamp(x, w, h, lines) {
    const fs = Math.max(14, Math.round(Math.min(w, h) / 34)), lh = Math.round(fs * 1.3), padX = Math.round(fs * .7), padY = Math.round(fs * .55);
    x.font = `600 ${fs}px system-ui, -apple-system, "Segoe UI", Roboto, Arial, sans-serif`;
    const maxW = w - padX * 2, fit = [];
    for (const ln of lines) {             // wrap long lines (addresses)
      let cur = '';
      for (const word of ln.split(' ')) { const t2 = cur ? cur + ' ' + word : word; if (x.measureText(t2).width > maxW && cur) { fit.push(cur); cur = word; } else cur = t2; }
      if (cur) fit.push(cur);
    }
    const bh = fit.length * lh + padY * 2;
    x.fillStyle = 'rgba(0,0,0,.58)'; x.fillRect(0, h - bh, w, bh);
    x.fillStyle = '#FFE14D'; x.fillRect(0, h - bh, Math.max(4, Math.round(fs / 4)), bh);
    x.textBaseline = 'top'; x.direction = 'ltr'; x.textAlign = 'left';
    fit.forEach((ln, i) => { x.fillStyle = i === 0 ? '#FFE14D' : '#fff'; x.fillText(ln, padX, h - bh + padY + i * lh, maxW); });
  }

  const VIEW_KEY = { 'front': 'front', 'front-right corner': 'fr', 'right side': 'right', 'rear-right corner': 'rr', 'rear': 'rear', 'rear-left corner': 'rl',
    'left side': 'left', 'front-left corner': 'fl', 'roof': 'top', 'number plate': 'plate', 'vin': 'vin', 'odometer': 'odo', 'civil id card': 'civil' };
  const viewName = v => { const k = VIEW_KEY[String(v || '').toLowerCase()]; const sl = k && (D.slots || []).find(x => x.key === k); return sl ? slotName(sl) : v; };
  /** Ask the server's AI: is this the right side, and clear enough to see small damage? (skipped if no AI or slow) */
  async function aiCheck(slot, blob) {
    try {
      const fd = new FormData(); fd.append('slot', slot.key); fd.append('photo', blob, 'p.jpg');
      const ac = new AbortController(), tm = setTimeout(() => ac.abort(), 14000);
      const r = await fetch(`/api/survey/${encodeURIComponent(token)}/check-photo`, { method: 'POST', body: fd, signal: ac.signal });
      clearTimeout(tm);
      return r.ok ? await r.json() : null;
    } catch { return null; }
  }
  function toCanvas(img) {
    if (img instanceof HTMLCanvasElement) return img;
    const c = document.createElement('canvas'); c.width = img.width; c.height = img.height; c.getContext('2d').drawImage(img, 0, 0); return c;
  }
  async function review(slot, img, live, at = new Date()) {
    const p = loc ? { ...loc } : null;
    const place = await placeName(p), issues = quality(img, slot), lines = stampLines(slot, at, p, place);
    const blob = await toJpeg(img, 1600, .85, lines), url = URL.createObjectURL(blob);
    const ov = document.createElement('div'); ov.className = 'cam'; ov.setAttribute('role', 'dialog');
    ov.innerHTML = `<img class="pv" src="${url}" alt=""><div class="ctop"><b>${esc(slotName(slot))}</b></div>
      <div class="cbot"><span class="qmsg" role="status">${esc(t('checking'))}</span></div>`;
    document.body.appendChild(ov);
    const car = await carCheck(slot, img);
    if (!car.ok) issues.push('no car detected');
    const qEl = ov.querySelector('.cbot .qmsg'); if (qEl) qEl.textContent = t('aiChecking');
    const ai = await aiCheck(slot, blob);
    if (ai && !ai.skipped) {
      if (ai.rightView === false && !issues.includes('no car detected')) issues.push('wrong view');
      else if (ai.clear === false) issues.push('unclear');
    }
    if (issues.length) tries[slot.key] = (tries[slot.key] || 0) + 1;
    const blank = issues.includes('blank'), noCar = !car.ok && !blank, canOverride = !blank && (!issues.length || tries[slot.key] >= 2);
    const advice = ai && !ai.skipped ? (lang === 'ar' ? ai.adviceAr : ai.advice) || '' : '';
    let qtxt = blank ? t('blank') : noCar ? t('noCar') : issues.length ? t('qMsg', { issues: issues.map(i => L().q[i] || i).join(lang === 'ar' ? '، ' : ', ') }) : '';
    if (issues.includes('wrong view') && ai.view) qtxt = t('wrongView', { seen: viewName(ai.view), want: slotName(slot) }) + ' ' + (advice || (L().hints || {})[slot.key] || '');
    else if ((issues.includes('unclear') || issues.includes('glare')) && !blank) qtxt += ' ' + (advice || t('glareTip'));
    ov.querySelector('.cbot').innerHTML = `${qtxt ? `<span class="qmsg" role="alert">${esc(qtxt)}</span>` : ''}
      <button id="rot" aria-label="${esc(t('rotateBtn'))}">⟳ ${esc(t('rotateBtn'))}</button>
      <button ${issues.length ? 'class="y"' : ''} id="rt">${esc(t('retakeBtn'))}</button>
      ${canOverride ? `<button ${issues.length ? '' : 'class="y"'} id="ok">${esc(issues.length ? t('useReview') : t('usePhoto'))}</button>` : ''}`;
    ov.querySelector('#rot').onclick = () => { ov.remove(); URL.revokeObjectURL(url); review(slot, rotateCanvas(toCanvas(img), 90), live, at); };
    ov.querySelector('#rt').onclick = () => { ov.remove(); URL.revokeObjectURL(url); live ? openCamera(slot) : chooseSource(slot); };
    ov.querySelector('#ok')?.addEventListener('click', async () => {
      ov.remove(); tries[slot.key] = 0;
      const far = await farCheck(slot, p || loc);
      if (far === 'retake') { URL.revokeObjectURL(url); return live ? openCamera(slot) : chooseSource(slot); }
      upload(slot, blob, url, live, issues, at, p, place, far === 'far');
    });
  }

  // ---------- distance from the car: compare with the first photo that has GPS ----------
  function metres(a, b) {
    const r = Math.PI / 180, dLat = (b.lat - a.lat) * r, dLng = (b.lng - a.lng) * r;
    const h = Math.sin(dLat / 2) ** 2 + Math.cos(a.lat * r) * Math.cos(b.lat * r) * Math.sin(dLng / 2) ** 2;
    return 2 * 6371000 * Math.asin(Math.min(1, Math.sqrt(h)));
  }
  /** Resolves 'ok', 'far' (customer chose to continue) or 'retake'. */
  function farCheck(slot, g) {
    const limit = +D.distanceLimitM || 5;
    const first = (D.photos || []).filter(x => x.slot !== slot.key && x.lat != null && x.lng != null).sort((a, b) => new Date(a.receivedAt) - new Date(b.receivedAt))[0];
    if (!g || !first) return Promise.resolve('ok');
    const m = metres({ lat: first.lat, lng: first.lng }, g);
    const slack = Math.min(20, (+first.acc || 0) + (+g.acc || 0));   // phone GPS error, both readings
    if (m - slack <= limit) return Promise.resolve('ok');
    return new Promise(res => {
      const box = document.createElement('div');
      box.className = 'modal'; box.setAttribute('role', 'alertdialog'); box.setAttribute('aria-modal', 'true');
      box.innerHTML = `<div class="card far-box"><div class="far-ic" aria-hidden="true">!</div><h2>${esc(t('farTitle'))}</h2>
        <p>${esc(t('farText', { m: Math.round(m), ft: Math.round(m * 3.28084) }))}</p>
        <div class="row" style="margin-top:14px"><button class="y" id="farRt">${esc(t('farRetake'))}</button><button id="farGo">${esc(t('farContinue'))}</button></div></div>`;
      document.body.appendChild(box);
      box.querySelector('#farRt').focus();
      box.querySelector('#farRt').onclick = () => { box.remove(); res('retake'); };
      box.querySelector('#farGo').onclick = () => { box.remove(); res('far'); };
    });
  }

  async function upload(slot, blob, url, live, issues, at = new Date(), p = null, place = '', farWarned = false) {
    if (D.requireGps && !loc) { if (!(await ensureLocation())) { upState[slot.key] = 'fail'; refreshSlot(slot.key); return; } }
    if (thumbs[slot.key]) URL.revokeObjectURL(thumbs[slot.key]);
    thumbs[slot.key] = url; upState[slot.key] = 'up'; refreshSlot(slot.key);
    const fd = new FormData();
    fd.append('slot', slot.key); fd.append('photo', blob, slot.key + '.jpg');
    fd.append('capturedAt', at.toISOString()); fd.append('live', String(live));
    const g = p || loc;
    if (g) { fd.append('lat', g.lat); fd.append('lng', g.lng); fd.append('acc', g.acc); }
    if (issues.length) { fd.append('quality', issues.join(', ')); fd.append('qualityOverride', 'true'); }
    if (place) fd.append('place', place);
    if (farWarned) fd.append('farWarned', 'true');
    try {
      const p = await api('/photos', { method: 'POST', body: fd });
      D.photos = D.photos.filter(x => x.slot !== p.slot).concat({ ...p, lat: g ? g.lat : null, lng: g ? g.lng : null, acc: g ? g.acc : null });
      upState[slot.key] = 'ok';
    } catch (e) {
      if (e.status === 410 || e.status === 404) return fail(e);
      if (e.code === 'gps-required') { loc = null; alertBox(t('gpsLost')); }
      else if (e.code === 'blank-photo') alertBox(t('blank'));
      else if (e.code === 'duplicate-photo') alertBox(t('dupPhoto'));
      upState[slot.key] = 'fail';
    }
    refreshSlot(slot.key);
  }

  // ---------- analysing ----------
  function renderAnalysing() {
    setDock('');
    app.innerHTML = `${steps(2)}<div class="card" style="text-align:center;padding:40px 20px"><div class="spin" style="margin:0 auto 18px"></div>
      <h2>${esc(t('analysing'))}</h2><p class="mut">${esc(t('analysingHint'))}</p></div>`;
    const poll = async () => { try { D = await api(''); } catch (e) { if (e.status) return fail(e); } if (D.status === 'Analysing') pollTimer = setTimeout(poll, 2500); else render(); };
    pollTimer = setTimeout(poll, 2000);
  }

  // ---------- review & sign ----------
  let reportLang = null;   // report language chosen by the customer (defaults to the screen language)
  const rLang = () => reportLang || lang;
  const reportUrl = (dl, l = rLang()) => `/api/survey/${encodeURIComponent(token)}/report?lang=${l}${dl ? '&download=true' : ''}`;
  function langPick() {
    return `<div class="seg" role="radiogroup" aria-label="${esc(t('reportLang'))}"><span class="note">${esc(t('reportLang'))}</span>
      <label><input type="radio" name="rl" value="en" ${rLang() === 'en' ? 'checked' : ''}><span>English</span></label>
      <label><input type="radio" name="rl" value="ar" ${rLang() === 'ar' ? 'checked' : ''}><span>العربية</span></label></div>`;
  }
  function bindLangPick() {
    document.querySelectorAll('input[name=rl]').forEach(r => r.onchange = () => {
      reportLang = r.value;
      document.querySelectorAll('[data-rep]').forEach(a => a.href = reportUrl(a.dataset.rep === 'dl'));
    });
  }
  function mapCard() {
    const place = (D.photos.find(p => p.place) || {}).place;
    if (!D.map) return `<div class="card"><h3>${esc(t('location'))}</h3><p class="mut">${esc(t('noGps'))}</p></div>`;
    return `<div class="card"><h3>${esc(t('location'))}</h3>${place ? `<p><b>${esc(place)}</b></p>` : ''}
      <iframe class="mapf" src="${esc(D.map.embed)}" title="${esc(t('location'))}" loading="lazy"></iframe>
      <p class="note" style="margin-top:8px">${esc(t('gpsAll', { n: D.photos.filter(p => p.gps).length, total: D.photos.length }))} · <a href="${esc(D.map.link)}" target="_blank" rel="noopener">${esc(t('openMap'))}</a></p></div>`;
  }
  function renderReview() {
    const v = D.vehicle, F = L().fields, cols = L().cols;
    const rows = [[F.make, v.make], [F.model, v.model], [F.year, v.year], [F.colour, v.colour], [F.plate, v.plateNo], [F.vin, v.vin], [F.odometer, v.odometer || '—']];
    const findings = D.findings.length
      ? `<table class="rs"><thead><tr>${cols.map(c => `<th>${esc(c)}</th>`).join('')}</tr></thead><tbody>${D.findings.map(f => `<tr>
          <td data-l="${esc(cols[0])}">${esc(L().types[f.type] || f.type)}</td><td data-l="${esc(cols[1])}">${esc(lang === 'ar' && f.partAr ? f.partAr : f.part)}</td>
          <td data-l="${esc(cols[2])}" class="sev-${esc(f.severity)}">${esc(L().sev[f.severity] || f.severity)}</td><td data-l="${esc(cols[3])}">${esc(slotName(D.slots.find(s => s.label === f.photoLabel) || { key: '', label: f.photoLabel }))}</td></tr>`).join('')}</tbody></table>`
      : `<p><b>${esc(D.aiStatus === 'ok' ? t('noDamage') : t('manual'))}</b></p>`;
    const R = L().reasons;
    app.innerHTML = `${steps(3)}<h1>${esc(t('review'))}</h1><p class="mut">${esc(t('reviewHint'))}</p><div class="grid2"><section class="stack">
      <div class="card"><h3>${esc(t('findings'))}</h3>${findings}</div>
      <div class="card"><h3>${esc(t('photos'))}</h3><div class="imgs">${D.photos.map(p => { const s = D.slots.find(x => x.key === p.slot); const src = `/api/survey/${encodeURIComponent(token)}/photos/${p.slot}`; return `<figure><a href="${src}" target="_blank" rel="noopener"><img src="${thumbs[p.slot] || src}" alt="" loading="lazy"></a><figcaption>${esc(slotName(s))}</figcaption></figure>`; }).join('')}</div></div>
      ${mapCard()}
      <div class="card"><h3>${esc(t('vehicle'))}</h3><div class="kv">${rows.map(([k, x]) => `<div><span>${esc(k)}</span><b>${esc(x)}</b></div>`).join('')}</div></div>
      </section><section class="stack">
      <div class="card"><h3>${esc(t('reportTitle'))}</h3><p class="mut">${esc(t('reportHint'))}</p>${langPick()}
        <div class="row"><a class="btn" data-rep="view" href="${reportUrl(false)}" target="_blank" rel="noopener">${esc(t('viewReport'))}</a><a class="btn y" data-rep="dl" href="${reportUrl(true)}">${esc(t('download'))}</a></div></div>
      <div class="card"><h3>${esc(t('agreeQ'))}</h3>
        <div class="choice" role="radiogroup">
          <label class="opt"><input type="radio" name="ok" value="yes"><span>${esc(t('optOk'))}</span></label>
          <label class="opt"><input type="radio" name="ok" value="review"><span>${esc(t('optReview'))}</span></label>
        </div>
        <div id="why" class="hide" style="margin-top:12px"><p style="margin-bottom:4px"><b>${esc(t('reviewWhat'))}</b></p>
          ${Object.keys(R).map(k => `<label class="check" style="margin:8px 0"><input type="checkbox" name="why" value="${k}"><span>${esc(R[k])}</span></label>`).join('')}
          <label class="f" style="margin-top:8px">${esc(t('reviewNote'))}<textarea id="note" rows="3" maxlength="1000"></textarea></label>
          <p class="note">${esc(t('reviewInfo'))}</p></div></div>
      <div class="card"><h3>${esc(t('sign'))}</h3><p class="mut">${esc(t('signHint'))}</p>
      <canvas class="sig" id="sig" aria-label="${esc(t('sign'))}"></canvas><div class="row" style="margin-top:8px"><button class="sm" id="clr">${esc(t('clear'))}</button></div>
      <label class="check"><input type="checkbox" id="decl"><span id="declTxt">${esc(t('declare'))}</span></label><p class="err" id="sErr" role="alert"></p></div></section></div>`;
    setDock(`<button class="p w100" id="submit" disabled>${esc(t('submit'))}</button>`);
    bindLangPick();
    const cv = $('#sig'), ctx = cv.getContext('2d'); let drew = false, down = false;
    const choice = () => (document.querySelector('input[name=ok]:checked') || {}).value;
    const fit = () => { const r = cv.getBoundingClientRect(), d = window.devicePixelRatio || 1; cv.width = r.width * d; cv.height = r.height * d; ctx.setTransform(d, 0, 0, d, 0, 0); ctx.lineWidth = 2.4; ctx.lineCap = 'round'; ctx.lineJoin = 'round'; ctx.strokeStyle = '#111'; drew = false; upd(); };
    const pt = e => { const r = cv.getBoundingClientRect(); return [e.clientX - r.left, e.clientY - r.top]; };
    cv.onpointerdown = e => { down = true; cv.setPointerCapture(e.pointerId); ctx.beginPath(); ctx.moveTo(...pt(e)); e.preventDefault(); };
    cv.onpointermove = e => { if (!down) return; ctx.lineTo(...pt(e)); ctx.stroke(); if (!drew) { drew = true; upd(); } };
    cv.onpointerup = cv.onpointercancel = () => down = false;
    const upd = () => {
      const c = choice(), b = $('#submit'); if (!b) return;
      $('#why').classList.toggle('hide', c !== 'review');
      $('#declTxt').textContent = t(c === 'review' ? 'declareReview' : 'declare');
      b.textContent = t(c === 'review' ? 'submitReview' : 'submit');
      b.disabled = !(c && drew && $('#decl').checked);
    };
    document.querySelectorAll('input[name=ok]').forEach(r => r.onchange = () => { $('#sErr').textContent = ''; upd(); });
    $('#clr').onclick = fit; $('#decl').onchange = upd;
    let lastW = 0; const ro = new ResizeObserver(() => { const w = cv.getBoundingClientRect().width; if (Math.abs(w - lastW) > 2) { lastW = w; fit(); } }); ro.observe(cv);
    $('#submit').onclick = async () => {
      let dispute = null;
      if (choice() === 'review') {
        const keys = [...document.querySelectorAll('input[name=why]:checked')].map(x => x.value), note = $('#note').value.trim();
        if (!keys.length && !note) { $('#sErr').textContent = t('reviewErr'); $('#why').scrollIntoView({ behavior: 'smooth', block: 'center' }); return; }
        if (keys.length === 1 && keys[0] === 'other' && note.length < 3) { $('#sErr').textContent = t('reviewNoteErr'); $('#note').focus(); return; }
        dispute = { reasons: keys.map(k => I18N.en.reasons[k]), note };
      }
      const b = $('#submit'); b.disabled = true; b.textContent = t('submitting');
      // white background so the signature is readable anywhere
      const out = document.createElement('canvas'); out.width = cv.width; out.height = cv.height;
      const o = out.getContext('2d'); o.fillStyle = '#fff'; o.fillRect(0, 0, out.width, out.height); o.drawImage(cv, 0, 0);
      try { const r = await post('/sign', { agree: true, signaturePng: out.toDataURL('image/png'), dispute, language: rLang() }); ro.disconnect(); D.done = r; render(); }
      catch (e) { if (e.status === 410) return fail(e); $('#sErr').textContent = e.code === 'network' ? L().errors.network[1] : e.message; upd(); }
    };
  }

  let doneTimer = null;
  function renderDone() {
    setDock(''); if (watchId != null) navigator.geolocation.clearWatch(watchId);
    clearInterval(doneTimer);
    const d = D.done, closes = d.closesAt ? new Date(d.closesAt).getTime() : Date.now() + 15 * 60000;
    const mmss = ms => { const s = Math.max(0, Math.ceil(ms / 1000)); return `${Math.floor(s / 60)}:${String(s % 60).padStart(2, '0')}`; };
    if (Date.now() >= closes) {
      app.innerHTML = `<div class="card" style="margin-top:8px"><h1>${esc(t('closedTitle'))}</h1>
        <p>${esc(d.emailTo ? t('closedMail', { email: d.emailTo }) : t('closedNoMail'))}</p></div>`;
      return;
    }
    app.innerHTML = `${steps(4)}<div class="card" style="margin-top:8px"><h1>${esc(t('doneTitle', { name: D.customerName }))}</h1>
      <p>${esc(t(d.filed ? 'doneText' : 'doneLate', { claim: D.claimNo }))}</p>
      ${d.disputed ? `<p class="banner-r">${esc(t('doneReview'))}</p>` : ''}
      <div class="save-box"><h2>${esc(t('saveTitle'))}</h2>
        <p class="count" aria-live="polite" id="closeIn">${esc(t('closesIn', { t: mmss(closes - Date.now()) }))}</p>
        ${langPick()}
        <div class="row" style="margin:10px 0 6px;flex-wrap:wrap"><a class="btn y" data-rep="dl" href="${reportUrl(true)}">${esc(t('downloadSigned'))}</a><a class="btn" data-rep="view" href="${reportUrl(false)}" target="_blank" rel="noopener">${esc(t('viewReport'))}</a></div>
        ${d.shareEn ? `<div class="row" style="margin:4px 0 6px;flex-wrap:wrap"><a class="btn wa" id="waSave" target="_blank" rel="noopener" href="${esc('https://wa.me/' + String(d.mobile || '').replace(/[^0-9]/g, '') + '?text=' + encodeURIComponent(L().waMsg.split('{claim}').join(D.claimNo).split('{en}').join(d.shareEn).split('{ar}').join(d.shareAr)))}">${esc(t('waSave'))}</a>
          ${navigator.share ? `<button class="btn" id="shPdf" type="button">${esc(t('sharePdf'))}</button>` : ''}</div><p class="note">${esc(t('waNote'))}</p>` : ''}
        <p class="note">${esc(d.emailTo ? t('emailedTo', { email: d.emailTo }) : t('noEmail'))}</p></div>
      <p class="note" dir="ltr" style="overflow-wrap:anywhere">SHA-256 ${esc((d.reportHash || '').slice(0, 32))}…</p></div>`;
    bindLangPick();
    $('#shPdf')?.addEventListener('click', async e => {
      const b = e.currentTarget; b.disabled = true;
      try {
        const r = await fetch(reportUrl(true)); const blob = await r.blob();
        const file = new File([blob], `survey-report-${D.claimNo}${lang === 'ar' ? '-ar' : ''}.pdf`, { type: blob.type || 'application/pdf' });
        if (navigator.canShare && navigator.canShare({ files: [file] })) await navigator.share({ files: [file], title: D.claimNo });
        else await navigator.share({ title: D.claimNo, url: lang === 'ar' ? d.shareAr : d.shareEn });
      } catch { } finally { b.disabled = false; }
    });
    doneTimer = setInterval(() => {
      const left = closes - Date.now();
      if (left <= 0) { clearInterval(doneTimer); return renderDone(); }
      const el = $('#closeIn'); if (el) el.textContent = t('closesIn', { t: mmss(left) });
    }, 1000);
  }

  function alertBox(msg) {
    const m = document.createElement('div'); m.className = 'modal';
    m.innerHTML = `<div class="card"><p>${esc(msg)}</p><button class="p w100">OK</button></div>`;
    m.querySelector('button').onclick = () => m.remove(); document.body.appendChild(m);
  }
  function fail(e) { D = { ...(D || {}), error: ['link-invalid', 'link-used', 'link-expired', 'gps-required', 'service-unavailable'].includes(e.code) ? e.code : 'network' }; render(); }

  async function load() {
    try { D = await api(''); if (D.language && !stored()) lang = D.language; applyLang(); }
    catch (e) { D = { error: ['link-invalid', 'link-used', 'link-expired', 'gps-required', 'service-unavailable'].includes(e.code) ? e.code : 'network' }; }
    render();
  }
  applyLang(); load();
})();
