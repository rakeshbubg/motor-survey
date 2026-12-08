// Staff console: claims desk + UW records.
(() => {
  'use strict';
  const $ = s => document.querySelector(s);
  const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const fmt = t => t ? new Date(t).toLocaleString('en-GB', { day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : '—';
  const acct = window.UniAccount({ portal: 'staff', storage: 'uc-staff', title: '<img src="/img/uniclaims-logo.png" alt="Uni Claims" style="height:46px">', hint: 'Sign in with your username or email ID.' });
  const key = () => acct.token;
  let policies = [], claims = [], current = null;

  async function api(path, opt = {}) {
    const r = await fetch('/api/staff' + path, { ...opt, headers: { 'X-Staff-Key': key(), ...(opt.body && !opt.raw ? { 'Content-Type': 'application/json' } : {}), ...(opt.headers || {}) } });
    if (r.status === 401) { acct.setToken(''); location.reload(); throw new Error('Staff key required'); }
    if (r.status === 402) { expired(); throw new Error('Staff key required'); }
    if (r.status === 403 && (await r.clone().json().catch(() => ({}))).error === 'password-change') { await acct.changePassword(true); location.reload(); throw new Error('Staff key required'); }
    const j = r.status === 204 ? {} : await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(j.error || ('HTTP ' + r.status));
    return j;
  }
  // ---------- sign-in ----------
  let meNow = null;
  const initials = n => (n || '?').split(/\s+/).filter(Boolean).slice(0, 2).map(w => w[0]).join('').toUpperCase();
  const avatar = (me, cls = '') => me.photo ? `<img src="${esc(me.photo)}&k=${encodeURIComponent(key())}" alt="" class="av ${cls}">` : `<span class="av ${cls}" aria-hidden="true">${esc(initials(me.displayName))}</span>`;
  function showWho(me) {
    meNow = me;
    document.body.classList.toggle('is-admin', !!me.admin);
    const co = me.company || {};
    $('#who').innerHTML = `${co.logo ? `<img src="${esc(co.logo)}" alt="" class="co-logo">` : ''}
      <div class="menu-wrap"><button type="button" class="who-btn" id="whoBtn" aria-haspopup="menu" aria-expanded="false">
        <span class="who-txt"><b>${esc(me.displayName)}</b><small>${esc(co.name || '')} · ${me.admin ? 'Company admin' : 'Staff'}</small></span>${avatar(me)}<span class="chev" aria-hidden="true">▾</span></button>
        <div class="menu hide" id="whoMenu" role="menu">
          <button type="button" role="menuitem" data-m="profile">My profile</button>
          <button type="button" role="menuitem" data-m="pw">Change password</button>
          ${me.admin ? '<button type="button" role="menuitem" data-m="brand">Report branding</button><button type="button" role="menuitem" data-m="store">Storage folder</button>' : ''}
          <hr><button type="button" role="menuitem" data-m="out" class="danger-txt">Sign out</button>
        </div></div>`;
    const btn = $('#whoBtn'), menu = $('#whoMenu');
    const close = () => { menu.classList.add('hide'); btn.setAttribute('aria-expanded', 'false'); };
    btn.onclick = e => { e.stopPropagation(); const open = menu.classList.toggle('hide') === false; btn.setAttribute('aria-expanded', open); if (open) menu.querySelector('button').focus(); };
    document.addEventListener('click', e => { if (!e.target.closest('.menu-wrap')) close(); });
    document.addEventListener('keydown', e => { if (e.key === 'Escape') close(); });
    menu.querySelectorAll('[data-m]').forEach(b => b.onclick = () => { close(); ({ profile: openProfile, brand: openBranding, store: openStorage, pw: () => acct.changePassword(false), out: acct.signOut })[b.dataset.m](); });
  }

  async function openBranding() {
    let b; try { b = await api('/branding'); } catch (x) { return acct.popup("Can't open", x.message, 'error'); }
    const host = document.createElement('div'); host.className = 'modal'; host.setAttribute('role', 'dialog'); host.setAttribute('aria-modal', 'true'); document.body.appendChild(host);
    const pv = l => `/api/staff/branding/preview?lang=${l}&k=${encodeURIComponent(key())}`;
    const draw = () => {
      host.innerHTML = `<form class="card acct wide" novalidate><h3>Report branding · ${esc(b.name)}</h3>
        <p class="note">Your logo shows at the top right of every report. The footer prints at the bottom of every page.</p>
        <div class="row" style="gap:12px;align-items:center;margin:8px 0 14px;flex-wrap:wrap">
          <div class="logo-box">${b.logo ? `<img src="${esc(b.logo)}?v=${Date.now()}" alt="Company logo">` : '<span class="note">No logo yet</span>'}</div>
          <label class="btn sm">Upload logo<input type="file" id="bLogo" accept="image/png,image/jpeg,image/webp" hidden></label>${b.logo ? '<button type="button" class="sm" id="bRm">Remove</button>' : ''}</div>
        <label class="f">Footer · English (up to 3 lines; empty = company name)<textarea name="en" rows="3" maxlength="400" placeholder="${esc(b.defaultEn)}">${esc(b.footerEn)}</textarea></label>
        <label class="f">Footer · Arabic (English is used if empty)<textarea name="ar" rows="3" dir="rtl" maxlength="400" placeholder="${esc(b.defaultAr)}">${esc(b.footerAr)}</textarea></label>
        <label class="check"><input type="checkbox" name="cn" ${b.showClaim !== false ? 'checked' : ''}><span>Show the claim number on the right of the footer</span></label>
        <label class="f" style="margin:0">Photo distance warning (metres)<input type="number" name="dist" min="1" max="1000" step="0.5" value="${esc(b.distanceM ?? 5)}" style="max-width:160px">
            <span class="note">The customer sees a pop-up when a photo is taken further than this from their first photo (phone GPS error is allowed for). 5 m ≈ 16 ft.</span></label>
        <p class="err" role="alert"></p>
        <div class="row" style="justify-content:space-between;gap:8px;flex-wrap:wrap">
          <div class="row" style="gap:8px"><a class="btn sm" href="${pv('en')}" target="_blank" rel="noopener">Preview (English)</a><a class="btn sm" href="${pv('ar')}" target="_blank" rel="noopener">Preview (Arabic)</a></div>
          <div class="row" style="gap:8px"><button type="button" data-x>Close</button><button class="p">Save</button></div></div></form>`;
      const f = host.querySelector('form'), err = f.querySelector('.err');
      f.querySelector('[data-x]').onclick = () => host.remove();
      f.querySelector('#bLogo').onchange = async e => {
        const file = e.target.files[0]; if (!file) return;
        if (file.size > 1024 * 1024) { err.textContent = 'The logo must be under 1 MB.'; return; }
        const fd = new FormData(); fd.append('logo', file);
        const r = await fetch('/api/staff/branding/logo', { method: 'POST', headers: { 'X-Staff-Key': key() }, body: fd });
        const j = await r.json().catch(() => ({}));
        if (!r.ok) { err.textContent = j.error || j.detail || 'Could not upload the logo.'; return; }
        b = { ...b, ...j, footerEn: f.en.value, footerAr: f.ar.value, showClaim: f.cn.checked }; draw(); refreshMe();
      };
      f.querySelector('#bRm')?.addEventListener('click', async () => { try { b = { ...b, ...(await api('/branding/logo', { method: 'DELETE' })), footerEn: f.en.value, footerAr: f.ar.value, showClaim: f.cn.checked }; draw(); refreshMe(); } catch (x) { err.textContent = x.message; } });
      f.onsubmit = async e => {
        e.preventDefault(); err.textContent = '';
        try { b = await api('/branding', { method: 'PUT', body: JSON.stringify({ footerEn: f.en.value, footerAr: f.ar.value, showClaim: f.cn.checked, distanceM: +f.dist.value }) }); host.remove(); acct.popup('Branding saved', 'New reports will use your logo and footer. Use Preview to check how they look.'); }
        catch (x) { err.textContent = x.message; }
      };
    };
    draw();
    host.addEventListener('keydown', e => { if (e.key === 'Escape') host.remove(); });
  }
  async function openStorage() {
    let st; try { st = await api('/storage'); } catch (x) { return acct.popup("Can't open", x.message, 'error'); }
    const host = document.createElement('div'); host.className = 'modal'; host.setAttribute('role', 'dialog'); host.setAttribute('aria-modal', 'true'); document.body.appendChild(host);
    host.innerHTML = `<form class="card acct wide" novalidate><h3>Storage folder</h3>
      <p class="note" style="margin-top:0">After the customer signs, all photos and the report are also saved in this folder, in a sub-folder named <b>mobile_civilID</b> (for example <code>96550012345_290010112345</code>).</p>
      <label class="f">Folder path on the server<input type="text" name="folder" spellcheck="false" autocapitalize="none" placeholder="${esc(st.suggested)}" value="${esc(st.folder || '')}"></label>
      <p class="note">On your AWS server, <code>/storage</code> is the folder <code>~/motor-survey/deploy/storage</code>. You can use sub-folders, e.g. <code>/storage/claims</code>. Leave empty to switch off.</p>
      <p class="err" role="alert"></p>
      <div class="row" style="justify-content:flex-end;gap:8px"><button type="button" data-x>Cancel</button><button class="p">Save</button></div></form>`;
    const f = host.querySelector('form'), err = f.querySelector('.err');
    f.querySelector('[data-x]').onclick = () => host.remove();
    host.addEventListener('keydown', e => { if (e.key === 'Escape') host.remove(); });
    f.folder.focus();
    f.onsubmit = async e => {
      e.preventDefault(); err.textContent = '';
      const btn = f.querySelector('.p'); btn.disabled = true;
      try { const r = await api('/storage', { method: 'PUT', body: JSON.stringify({ folder: f.folder.value }) }); host.remove();
        acct.popup('Storage folder saved', r.folder ? `Signed claims will be saved in ${r.folder}/mobile_civilID` : 'Saving to a folder is switched off.'); }
      catch (x) { err.textContent = x.message; btn.disabled = false; }
    };
  }
  async function refreshMe() { try { showWho(await api('/me')); } catch { } }

  function openProfile() {
    const me = meNow, host = document.createElement('div');
    host.className = 'modal'; host.setAttribute('role', 'dialog'); host.setAttribute('aria-modal', 'true'); document.body.appendChild(host);
    const draw = () => {
      host.innerHTML = `<form class="card acct" novalidate><h3>My profile</h3>
        <div class="row" style="gap:14px;align-items:center;margin:6px 0 14px">${avatar(me, 'big')}
          <div class="row" style="gap:8px;flex-wrap:wrap"><label class="btn sm">Upload photo<input type="file" id="pfPhoto" accept="image/png,image/jpeg,image/webp" hidden></label>${me.photo ? '<button type="button" class="sm" id="pfRm">Remove</button>' : ''}</div></div>
        <label class="f">Full name<input type="text" name="full" maxlength="80" value="${esc(me.displayName)}" required></label>
        <label class="f">Username<input type="text" name="user" maxlength="40" autocapitalize="none" spellcheck="false" value="${esc(me.username)}" required></label>
        <label class="f">Email ID<input type="email" name="email" value="${esc(me.email || '')}" required></label>
        <p class="note" style="margin-top:-4px">You can sign in with your username or your email ID.</p>
        <p class="err" role="alert"></p>
        <div class="row" style="justify-content:flex-end;gap:8px"><button type="button" data-x>Cancel</button><button class="p">Save</button></div></form>`;
      const f = host.querySelector('form'), err = f.querySelector('.err');
      f.querySelector('[data-x]').onclick = () => host.remove();
      f.full.focus();
      f.querySelector('#pfPhoto').onchange = async e => {
        const file = e.target.files[0]; if (!file) return;
        if (file.size > 2 * 1024 * 1024) { err.textContent = 'The photo must be under 2 MB.'; return; }
        const fd = new FormData(); fd.append('photo', file);
        const r = await fetch('/api/staff/me/photo', { method: 'POST', headers: { 'X-Staff-Key': key() }, body: fd });
        const j = await r.json().catch(() => ({}));
        if (!r.ok) { err.textContent = j.error || j.detail || 'Could not upload the photo.'; return; }
        Object.assign(me, j); showWho(me); draw();
      };
      f.querySelector('#pfRm')?.addEventListener('click', async () => { try { Object.assign(me, await api('/me/photo', { method: 'DELETE' })); showWho(me); draw(); } catch (x) { err.textContent = x.message; } });
      f.onsubmit = async e => {
        e.preventDefault(); err.textContent = '';
        const r = await fetch('/api/staff/me/profile', { method: 'PUT', headers: { 'X-Staff-Key': key(), 'Content-Type': 'application/json' }, body: JSON.stringify({ fullName: f.full.value, username: f.user.value, email: f.email.value }) });
        const j = await r.json().catch(() => ({}));
        if (!r.ok) { err.textContent = j.error || j.detail || 'Could not save.'; return; }
        if (j.token) acct.setToken(j.token);
        Object.assign(me, j.me); showWho(me); host.remove();
        acct.popup('Profile saved', j.token ? `Your profile is saved. From now on, sign in with ${me.username} or ${me.email}.` : 'Your profile is saved.');
      };
    };
    draw();
    host.addEventListener('keydown', e => { if (e.key === 'Escape') host.remove(); });
  }
  function expired(me) {
    document.querySelectorAll('main.wrap').forEach(m => m.classList.add('hide'));
    document.body.classList.add('locked');
    let el = $('#v-lock');
    if (!el) { el = document.createElement('main'); el.id = 'v-lock'; el.className = 'wrap lock'; document.querySelector('header').after(el); }
    el.classList.remove('hide');
    const lic = me && me.license;
    el.innerHTML = `<div class="card"><h1 style="margin-top:0">License expired</h1>
      <p>Your company's Uni Claims license ${lic ? `ended on <b>${esc(acct.fmtDate(lic.expires))}</b>` : 'has ended'}. Please contact UBG to renew it.</p>
      <p class="mut">Your claims and photos are kept safe. Customer survey links are paused until the license is renewed.</p>
      <button type="button" class="p" id="lockOut">Sign out</button></div>`;
    $('#lockOut').onclick = acct.signOut;
  }

  // ---------- routing ----------
  const erpTab = window.ErpTab(api, esc);
  function route() {
    if (document.body.classList.contains('locked')) return;
    let v = ({ '#records': 'records', '#erp': 'erp' })[location.hash] || 'desk';
    if (v === 'erp' && !document.body.classList.contains('is-admin')) v = 'desk';
    ['desk', 'records', 'erp'].forEach(x => $('#v-' + x).classList.toggle('hide', x !== v));
    if (v === 'erp') erpTab.load().catch(e => $('#erpNow').textContent = 'Error: ' + e.message);
    document.querySelectorAll('nav a').forEach(a => a.dataset.v === v ? a.setAttribute('aria-current', 'page') : a.removeAttribute('aria-current'));
    if (v === 'records') loadClaims();
  }
  addEventListener('hashchange', route);

  function recPill(rec) {
    const cls = { Approve: 'g', Inspect: 'y', Refer: 'r' }[rec] || '';
    return rec ? `<span class="pill ${cls}">AI: ${esc(rec)}</span>` : '';
  }
  function statusPill(c) {
    if (c.status === 'Filed' && c.disputed && !c.reviewed) return '<span class="pill r">Disputed · review</span>';
    if (c.status === 'Filed') return c.flagged && !c.reviewed ? '<span class="pill r">Filed · review</span>' : `<span class="pill g">${c.reviewed ? 'Reviewed' : 'Filed'}</span>`;
    if (c.status === 'ErpFailed') return '<span class="pill r">ERP upload failed</span>';
    if (new Date(c.expiresAt) < new Date()) return '<span class="pill">Link expired</span>';
    const label = { LinkSent: 'Link sent', InSurvey: 'In survey', Analysing: 'AI check', ReadyToSign: 'Awaiting signature' }[c.status] || c.status;
    return `<span class="pill y">${esc(label)}</span>`;
  }

  // ---------- desk ----------
  function polInfo() {
    const p = policies.find(x => x.policyNo === $('#fPolicy').value); if (!p) return;
    $('#polInfo').innerHTML = [['Customer', p.customerName], ['Vehicle', `${p.make} ${p.model} ${p.year}`], ['Plate', p.plateNo], ['VIN', p.vin], ['Cover', p.coverType], ['Mobile', p.mobile]]
      .map(([k, v]) => `<div><span>${k}</span><b>${esc(v)}</b></div>`).join('');
    $('#fHandler').value = p.uwHandler || '';
  }
  $('#fPolicy').onchange = polInfo;
  $('#fDate').value = new Date().toISOString().slice(0, 10);
  $('#newClaim').onsubmit = async e => {
    e.preventDefault(); const b = e.submitter; b.disabled = true; $('#dErr').textContent = '';
    try {
      const r = await api('/claims', { method: 'POST', body: JSON.stringify({ policyNo: $('#fPolicy').value, claimNo: $('#fClaim').value || null, incidentDate: $('#fDate').value || null, handler: $('#fHandler').value || null, channel: $('#fChannel').value }) });
      $('#fClaim').value = ''; showLink(r); loadDesk();
    } catch (err) { $('#dErr').textContent = err.message; }
    b.disabled = false;
  };
  // WhatsApp click-to-chat: opens WhatsApp (app or web) with the customer's number and the message typed in
  const waLink = (mobile, text) => `https://wa.me/${String(mobile || '').replace(/[^0-9]/g, '')}?text=${encodeURIComponent(text)}`;
  const waBtn = (mobile, text, label) => mobile ? `<a class="btn wa" href="${esc(waLink(mobile, text))}" target="_blank" rel="noopener">${esc(label)}</a>` : '';

  function showLink(r) {
    const o = $('#linkOut'); o.classList.remove('hide');
    const d = r.claim.lastDelivery || '';
    const ok = /sent to/i.test(d) && !/failed|not configured/i.test(d);
    o.innerHTML = `<h3>Link ready · ${esc(r.claim.claimNo)}</h3>
      <p class="pill ${ok ? 'g' : 'y'}" style="white-space:normal">${esc(d || 'Not sent')}</p>
      <div class="msg" dir="auto" style="margin-top:10px">${esc(r.message)}</div>
      <p class="note">${ok ? 'The customer opens the link on their phone; the photos and signed report appear under UW records.' : 'Copy the message and send it yourself, or set up Gmail / Twilio in appsettings.json.'}</p>
      <div class="row">${waBtn(r.claim.mobile, r.message, 'Send on WhatsApp')}<button class="p" id="cpy">Copy message</button><a class="btn y" href="${esc(r.link)}" target="_blank" rel="noopener">Open link</a></div>
      ${r.claim.mobile ? `<p class="note">“Send on WhatsApp” opens WhatsApp with ${esc(r.claim.mobile)} and the message ready — press send.</p>` : ''}`;
    $('#cpy').onclick = async () => { try { await navigator.clipboard.writeText(r.message); $('#cpy').textContent = 'Copied'; } catch { $('#cpy').textContent = 'Select and copy the text'; } };
    o.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
  }
  async function loadDesk() {
    try { claims = await api('/claims'); } catch { return; }
    $('#deskCount').textContent = claims.length ? `${claims.length} total` : '';
    $('#deskList').innerHTML = claims.length ? claims.slice(0, 200).map(c => `<button class="item" data-no="${esc(c.claimNo)}"><span><b>${esc(c.claimNo)}</b> · ${esc(c.customerName)}<br><span class="note">${esc(c.vehicle)} · ${fmt(c.createdAt)}</span></span>${statusPill(c)}</button>`).join('') : '<p class="mut">No claims yet.</p>';
    $('#deskList').querySelectorAll('.item').forEach(b => b.onclick = () => { location.hash = 'records'; openDetail(b.dataset.no); });
  }

  // ---------- records ----------
  let qTimer;
  let bucket = '', handlersLoaded = false;
  ['#q', '#from', '#to', '#uw'].forEach(s => $(s).addEventListener('input', () => { clearTimeout(qTimer); qTimer = setTimeout(loadClaims, 250); }));
  document.querySelectorAll('#tiles [data-b]').forEach(t => t.onclick = () => {
    bucket = t.dataset.b;
    document.querySelectorAll('#tiles [data-b]').forEach(x => x.setAttribute('aria-selected', x === t));
    loadClaims();
  });
  const filters = () => { const p = new URLSearchParams(); if ($('#q').value) p.set('q', $('#q').value); if ($('#from').value) p.set('from', $('#from').value); if ($('#to').value) p.set('to', $('#to').value); if ($('#uw').value) p.set('uw', $('#uw').value); return p; };
  $('#exportX').onclick = () => { const p = filters(); if (bucket) p.set('status', bucket); p.set('k', key()); location.href = '/api/staff/claims/export?' + p; };
  async function loadHandlers() {
    if (handlersLoaded) return;
    try { const hs = await api('/claims/handlers'); $('#uw').innerHTML = '<option value="">All handlers</option>' + hs.map(h => `<option>${esc(h)}</option>`).join(''); handlersLoaded = true; } catch { }
  }
  async function loadClaims() {
    loadHandlers();
    let all; try { all = await api('/claims?' + filters()); } catch { return; }
    const n = b => all.filter(c => c.bucket === b).length;
    $('#nAll').textContent = all.length; $('#nPending').textContent = n('pending'); $('#nCompleted').textContent = n('completed'); $('#nOpen').textContent = n('open');
    const list = bucket ? all.filter(c => c.bucket === bucket) : all;
    $('#cnt').textContent = `${list.length} record${list.length === 1 ? '' : 's'}${$('#uw').value ? ' · ' + $('#uw').value : ''}`;
    $('#recList').innerHTML = list.length ? list.map(c => `<button class="item ${current === c.claimNo ? 'sel' : ''}" data-no="${esc(c.claimNo)}"><span><b>${esc(c.claimNo)}</b> · ${esc(c.customerName)}<br><span class="note">${esc(c.policyNo)} · ${esc(c.plate)} · ${esc(c.handler || 'No UW handler')}</span></span><span class="row" style="gap:6px">${recPill(c.aiRec)}${statusPill(c)}</span></button>`).join('') : '<p class="mut">No matching records.</p>';
    $('#recList').querySelectorAll('.item').forEach(b => b.onclick = () => openDetail(b.dataset.no));
  }

  function locCard(r) {
    if (!r.photos.length) return '';
    const place = (r.photos.find(p => p.place) || {}).place, n = r.photos.filter(p => p.location).length;
    if (!r.map) return `<div class="card"><h3>Location</h3><p class="mut">No GPS on the photos.</p></div>`;
    const far = r.map.spread > 300;
    return `<div class="card"><div class="row" style="justify-content:space-between"><h3 style="margin:0">Location</h3><a class="btn sm" style="min-height:36px" href="${esc(r.map.link)}" target="_blank" rel="noopener">Open map</a></div>
      ${place ? `<p style="margin:8px 0 0"><b>${esc(place)}</b></p>` : ''}
      <p class="note" style="margin:4px 0 8px">${n} of ${r.photos.length} photos with GPS · ${far ? `<b style="color:var(--red)">spread over ${r.map.spread} m</b>` : `all within ${Math.max(5, Math.round(r.map.spread / 5) * 5)} m`}</p>
      <iframe class="mapf" src="${esc(r.map.embed)}" title="Photo location map" loading="lazy"></iframe></div>`;
  }
  function cmpCard(r) {
    const c = r.comparison; if (!c) return '';
    const vp = v => ({ 'New damage': 'y', 'Pre-existing': 'r', 'Different vehicle': 'r', 'Repaired': 'g', 'No change': 'g' })[v] || '';
    return `<div class="card"><h3>Compared with previous photos</h3><p class="${c.status === 'none' ? 'mut' : ''}" style="margin:0 0 6px">${esc(c.message)}</p>
      ${c.summary ? `<p style="margin:0 0 6px"><b>${esc(c.summary)}</b></p>` : ''}
      ${c.items.map(i => `<div class="cmp-row"><div class="row" style="justify-content:space-between"><b>${esc(i.label)}</b><span class="pill ${vp(i.verdict)}">${esc(i.verdict)}</span></div>${i.note ? `<div class="note">${esc(i.note)}</div>` : ''}
        <div class="pair"><figure><a href="${esc(i.previousUrl)}" target="_blank" rel="noopener"><img src="${esc(i.previousUrl)}" alt="Before" loading="lazy"></a><figcaption>Before · ${esc(c.previousClaimNo)} · ${fmt(c.previousDate)}</figcaption></figure>
        <figure><a href="${esc(i.currentUrl)}" target="_blank" rel="noopener"><img src="${esc(i.currentUrl)}" alt="Now" loading="lazy"></a><figcaption>Now</figcaption></figure></div></div>`).join('')}</div>`;
  }

  async function openDetail(no) {
    current = no; const D = $('#detail'); D.innerHTML = '<div class="spin"></div>';
    let r; try { r = await api('/claims/' + encodeURIComponent(no)); } catch (e) { D.innerHTML = `<p class="err">${esc(e.message)}</p>`; return; }
    const c = r.summary, v = r.vehicle;
    const btns = [
      r.signatureUrl ? '<button class="wa" id="waRep">Send report on WhatsApp</button>' : '',
      r.reportUrl ? `<a class="btn p" href="${esc(r.reportUrl)}" target="_blank" rel="noopener">Open report</a><a class="btn" href="${esc(r.reportUrl)}&download=true">Download PDF</a><a class="btn" href="${esc(r.reportUrl)}&lang=ar&download=true">Arabic PDF</a>` : '',
      r.photos.length ? `<a class="btn" href="/api/staff/claims/${encodeURIComponent(no)}/zip?k=${encodeURIComponent(key())}">Download all (ZIP)</a>` : '',
      r.signedAt ? '<button id="saveFolder">Save to folder</button>' : '',
      c.status === 'Filed' && c.flagged && !c.reviewed ? '<button class="y" id="rev">Mark reviewed</button>' : '',
      c.status === 'ErpFailed' ? '<button class="y" id="retry">Retry ERP upload</button>' : '',
      !['Filed', 'ErpFailed'].includes(c.status) ? '<button id="resend">New link</button>' : '',
      c.status === 'Filed' || c.status === 'ErpFailed' ? '<button id="pay">ERP payload</button>' : '',
    ].join('');
    D.innerHTML = `<div class="stack"><div class="row" style="justify-content:space-between"><div><h2 style="margin:0">${esc(c.claimNo)}</h2><span class="note">${esc(c.policyNo)} · ${esc(c.customerName)} · handler ${esc(c.handler)}</span></div>${statusPill(c)}</div>
      <div class="row">${btns}</div><pre id="payload" class="hide"></pre>
      ${r.exportNote ? `<p class="note" id="expNote">📁 ${esc(r.exportNote)}</p>` : '<p class="note hide" id="expNote"></p>'}
      ${c.erpError ? `<p class="err">ERP: ${esc(c.erpError)}</p>` : ''}${c.erpRef ? `<p class="note">ERP reference: ${esc(c.erpRef)} · filed ${fmt(c.filedAt)}</p>` : ''}
      ${r.dispute ? `<div class="banner-r"><b>Customer requested a manual review</b> · ${fmt(r.dispute.at)}<br>${esc(r.dispute.reasons.join('; ') || '—')}${r.dispute.note ? `<br><span style="white-space:pre-wrap">“${esc(r.dispute.note)}”</span>` : ''}${r.uwNotice ? `<br><span class="note">UW: ${esc(r.uwNotice)}</span>` : ''}${r.customerNotice ? `<br><span class="note">Customer: ${esc(r.customerNotice)}</span>` : ''}</div>` : (r.customerNotice ? `<p class="note">Customer email: ${esc(r.customerNotice)}</p>` : '')}
      ${r.aiMessage ? `<p class="pill r" style="white-space:normal">${esc(r.aiMessage)}</p>` : ''}
      ${r.aiReview ? `<div class="card ai-${esc(r.aiReview.recommendation)}"><div class="row" style="justify-content:space-between"><h3 style="margin:0">AI review</h3>${recPill(r.aiReview.recommendation)}</div>
        <p style="margin:8px 0">${esc(r.aiReview.summary)}</p>${r.aiReview.reasons.length ? `<ul style="margin:0;padding-inline-start:18px">${r.aiReview.reasons.map(x => `<li>${esc(x)}</li>`).join('')}</ul>` : ''}
        <p class="note">Confidence ${Math.round(r.aiReview.confidence * 100)}% · AI suggestion only, the underwriter decides.</p></div>` : ''}
      ${locCard(r)}${cmpCard(r)}
      <div class="card"><h3>Vehicle</h3><div class="kv">${[['Make', v.make], ['Model', v.model], ['Year', v.year], ['Colour', v.colour], ['Plate', v.plateNo], ['VIN', v.vin], ['Odometer', v.odometer || '—'], ['Incident', r.incidentDate || '—'], ['Civil ID (read by AI)', r.civilIdRead || r.civilId || 'not read yet'], ['Folder', r.folderName]].map(([k, x]) => `<div><span>${k}</span><b>${esc(x)}</b></div>`).join('')}</div></div>
      <div class="card"><h3>Findings (${r.findings.length})</h3>${r.findings.length ? `<table class="rs"><thead><tr><th>Fault</th><th>Part</th><th>Severity</th><th>Conf.</th><th>Photo</th></tr></thead><tbody>${r.findings.map(f => `<tr><td data-l="Fault">${esc(f.type)}</td><td data-l="Part">${esc(f.part)}</td><td data-l="Severity" class="sev-${esc(f.severity)}">${esc(f.severity)}</td><td data-l="Conf.">${Math.round(f.confidence * 100)}%${f.needsReview ? ' <span class="pill r">review</span>' : ''}</td><td data-l="Photo">${esc(f.photoLabel)}</td></tr>`).join('')}</tbody></table>` : `<p class="mut">${c.status === 'Filed' || c.status === 'ErpFailed' ? 'No automatic findings.' : 'Survey not finished yet.'}</p>`}</div>
      ${r.checks.length ? `<div class="card"><h3>Evidence checks</h3>${r.checks.map(x => `<div>${x.ok === true ? '✓' : x.ok === false ? '⚠' : '•'} ${esc(x.text)}</div>`).join('')}</div>` : ''}
      <div class="card"><h3>Photos (${r.photos.length})</h3><div class="imgs">${r.photos.map(p => `<figure><a href="${esc(p.url)}" target="_blank" rel="noopener"><img src="${esc(p.url)}" alt="${esc(p.label)}" loading="lazy"></a><figcaption><b>${esc(p.label)}</b>${p.damagePct ? ` <span class="pill r">Damage ${p.damagePct}%</span>` : ''}<br>${fmt(p.receivedAt)}<br>${p.location ? `<a href="${esc(p.mapLink)}" target="_blank" rel="noopener">${esc(p.location.lat.toFixed(5) + ', ' + p.location.lng.toFixed(5))}</a>` : 'No GPS'}${p.liveCamera ? '' : ' · not live'}${p.place ? `<br>${esc(p.place)}` : ''}</figcaption></figure>`).join('') || '<p class="mut">No photos yet.</p>'}</div></div>
      ${r.signatureUrl ? `<div class="card"><h3>Signature</h3><img src="${esc(r.signatureUrl)}" alt="Client signature" style="max-width:300px;width:100%;background:#fff;border-radius:8px"><p class="note" style="overflow-wrap:anywhere">Signed ${fmt(r.signedAt)} · SHA-256 ${esc(r.reportHash)}</p></div>` : ''}</div>`;
    $('#rev')?.addEventListener('click', async () => { await api(`/claims/${encodeURIComponent(no)}/review`, { method: 'POST', body: JSON.stringify({ note: null }) }); openDetail(no); loadClaims(); });
    $('#retry')?.addEventListener('click', async e => { e.target.disabled = true; try { await api(`/claims/${encodeURIComponent(no)}/retry-erp`, { method: 'POST' }); } catch (err) { alert(err.message); } openDetail(no); loadClaims(); });
    $('#saveFolder')?.addEventListener('click', async e => {
      e.target.disabled = true; const n = $('#expNote');
      try { const x = await api(`/claims/${encodeURIComponent(no)}/save-folder`, { method: 'POST' }); n.textContent = '📁 ' + x.exportNote; }
      catch (err) { n.textContent = err.message; }
      n.classList.remove('hide'); e.target.disabled = false;
    });
    $('#waRep')?.addEventListener('click', async () => {
      const w = window.open('', '_blank');   // open now so the browser doesn't block it
      try {
        const x = await api(`/claims/${encodeURIComponent(no)}/share-report`, { method: 'POST' });
        if (!x.mobile) { w?.close(); return alert('No mobile number on this policy.'); }
        const url = waLink(x.mobile, x.message);
        if (w) w.location = url; else location.href = url;
      } catch (e) { w?.close(); alert(e.message); }
    });
    $('#resend')?.addEventListener('click', async () => { const x = await api(`/claims/${encodeURIComponent(no)}/resend`, { method: 'POST' }); location.hash = 'desk'; showLink(x); loadDesk(); });
    $('#pay')?.addEventListener('click', async () => { const p = $('#payload'); if (p.classList.contains('hide')) p.textContent = JSON.stringify(await api(`/claims/${encodeURIComponent(no)}/payload`), null, 2); p.classList.toggle('hide'); });
    if (innerWidth < 760) D.scrollIntoView({ behavior: 'smooth' });
  }

  async function loadPolicies() {
    try { policies = await api('/policies'); $('#dErr').textContent = ''; }
    catch (e) { policies = []; $('#dErr').textContent = 'Could not read policies from the ERP: ' + e.message + ' — check the ERP connection tab.'; }
  }
  window.addEventListener('erp-changed', async () => { await loadPolicies(); fillPolicies(); const i = await api('/info'); setInfo(i); });
  const setInfo = i => $('#info').textContent = `ERP: ${i.erp} · AI: ${i.ai} · Email: ${i.email ? 'on' : 'off'} · SMS: ${i.sms ? 'on' : 'off'}`;
  function fillPolicies() {
    $('#fPolicy').innerHTML = policies.map(p => `<option value="${esc(p.policyNo)}">${esc(p.policyNo)} · ${esc(p.customerName)}</option>`).join('');
    polInfo();
  }
  let booting = false;
  async function boot() {
    if (booting) return; booting = true;
    try {
      let fresh = null;
      if (!key()) fresh = await acct.login();
      const me = await api('/me');
      showWho(me);
      if (me.mustChange) { await acct.changePassword(true); me.mustChange = false; }
      if (me.license && me.license.daysLeft < 0) return expired(me);
      await acct.licenseWarning(fresh ? fresh.license : me.license);
      const i = await api('/info');
      setInfo(i);
      await loadPolicies();
      fillPolicies(); loadDesk(); route();
    } catch (e) { if (e.message !== 'Staff key required') $('#info').textContent = 'Error: ' + e.message; }
    finally { booting = false; }
  }
  boot();
})();
