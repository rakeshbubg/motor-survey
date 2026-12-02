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
  function showWho(me) {
    document.body.classList.toggle('is-admin', !!me.admin);
    const co = me.company || {};
    $('#who').innerHTML = `${co.logo ? `<img src="${esc(co.logo)}" alt="" class="co-logo">` : ''}<span><b>${esc(me.displayName)}</b><br><small>${esc(co.name || '')} · ${me.admin ? 'Company admin' : 'Staff'}</small></span>
      <button type="button" id="chgPw">Change password</button><button type="button" id="signOut">Sign out</button>`;
    $('#chgPw').onclick = () => acct.changePassword(false);
    $('#signOut').onclick = acct.signOut;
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
  function showLink(r) {
    const o = $('#linkOut'); o.classList.remove('hide');
    const d = r.claim.lastDelivery || '';
    const ok = /sent to/i.test(d) && !/failed|not configured/i.test(d);
    o.innerHTML = `<h3>Link ready · ${esc(r.claim.claimNo)}</h3>
      <p class="pill ${ok ? 'g' : 'y'}" style="white-space:normal">${esc(d || 'Not sent')}</p>
      <div class="msg" dir="auto" style="margin-top:10px">${esc(r.message)}</div>
      <p class="note">${ok ? 'The customer opens the link on their phone; the photos and signed report appear under UW records.' : 'Copy the message and send it yourself, or set up Gmail / Twilio in appsettings.json.'}</p>
      <div class="row"><button class="p" id="cpy">Copy message</button><a class="btn y" href="${esc(r.link)}" target="_blank" rel="noopener">Open link</a></div>`;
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
  ['#q', '#from', '#to', '#st'].forEach(s => $(s).addEventListener('input', () => { clearTimeout(qTimer); qTimer = setTimeout(loadClaims, 250); }));
  async function loadClaims() {
    const p = new URLSearchParams(); if ($('#q').value) p.set('q', $('#q').value); if ($('#from').value) p.set('from', $('#from').value); if ($('#to').value) p.set('to', $('#to').value); if ($('#st').value) p.set('status', $('#st').value);
    let list; try { list = await api('/claims?' + p); } catch { return; }
    $('#cnt').textContent = `${list.length} record${list.length === 1 ? '' : 's'} · ${list.filter(c => c.flagged && !c.reviewed && c.status === 'Filed').length} flagged for review`;
    $('#recList').innerHTML = list.length ? list.map(c => `<button class="item ${current === c.claimNo ? 'sel' : ''}" data-no="${esc(c.claimNo)}"><span><b>${esc(c.claimNo)}</b> · ${esc(c.customerName)}<br><span class="note">${esc(c.policyNo)} · ${esc(c.plate)} · ${c.findings} finding(s)</span></span><span class="row" style="gap:6px">${recPill(c.aiRec)}${statusPill(c)}</span></button>`).join('') : '<p class="mut">No matching records.</p>';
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
      r.reportUrl ? `<a class="btn p" href="${esc(r.reportUrl)}" target="_blank" rel="noopener">Open report</a><a class="btn" href="${esc(r.reportUrl)}&download=true">Download PDF</a><a class="btn" href="${esc(r.reportUrl)}&lang=ar&download=true">Arabic PDF</a>` : '',
      c.status === 'Filed' && c.flagged && !c.reviewed ? '<button class="y" id="rev">Mark reviewed</button>' : '',
      c.status === 'ErpFailed' ? '<button class="y" id="retry">Retry ERP upload</button>' : '',
      !['Filed', 'ErpFailed'].includes(c.status) ? '<button id="resend">New link</button>' : '',
      c.status === 'Filed' || c.status === 'ErpFailed' ? '<button id="pay">ERP payload</button>' : '',
    ].join('');
    D.innerHTML = `<div class="stack"><div class="row" style="justify-content:space-between"><div><h2 style="margin:0">${esc(c.claimNo)}</h2><span class="note">${esc(c.policyNo)} · ${esc(c.customerName)} · handler ${esc(c.handler)}</span></div>${statusPill(c)}</div>
      <div class="row">${btns}</div><pre id="payload" class="hide"></pre>
      ${c.erpError ? `<p class="err">ERP: ${esc(c.erpError)}</p>` : ''}${c.erpRef ? `<p class="note">ERP reference: ${esc(c.erpRef)} · filed ${fmt(c.filedAt)}</p>` : ''}
      ${r.dispute ? `<div class="banner-r"><b>Customer requested a manual review</b> · ${fmt(r.dispute.at)}<br>${esc(r.dispute.reasons.join('; ') || '—')}${r.dispute.note ? `<br><span style="white-space:pre-wrap">“${esc(r.dispute.note)}”</span>` : ''}${r.uwNotice ? `<br><span class="note">UW: ${esc(r.uwNotice)}</span>` : ''}${r.customerNotice ? `<br><span class="note">Customer: ${esc(r.customerNotice)}</span>` : ''}</div>` : (r.customerNotice ? `<p class="note">Customer email: ${esc(r.customerNotice)}</p>` : '')}
      ${r.aiMessage ? `<p class="pill r" style="white-space:normal">${esc(r.aiMessage)}</p>` : ''}
      ${r.aiReview ? `<div class="card ai-${esc(r.aiReview.recommendation)}"><div class="row" style="justify-content:space-between"><h3 style="margin:0">AI review</h3>${recPill(r.aiReview.recommendation)}</div>
        <p style="margin:8px 0">${esc(r.aiReview.summary)}</p>${r.aiReview.reasons.length ? `<ul style="margin:0;padding-inline-start:18px">${r.aiReview.reasons.map(x => `<li>${esc(x)}</li>`).join('')}</ul>` : ''}
        <p class="note">Confidence ${Math.round(r.aiReview.confidence * 100)}% · AI suggestion only, the underwriter decides.</p></div>` : ''}
      ${locCard(r)}${cmpCard(r)}
      <div class="card"><h3>Vehicle</h3><div class="kv">${[['Make', v.make], ['Model', v.model], ['Year', v.year], ['Colour', v.colour], ['Plate', v.plateNo], ['VIN', v.vin], ['Odometer', v.odometer || '—'], ['Incident', r.incidentDate || '—']].map(([k, x]) => `<div><span>${k}</span><b>${esc(x)}</b></div>`).join('')}</div></div>
      <div class="card"><h3>Findings (${r.findings.length})</h3>${r.findings.length ? `<table class="rs"><thead><tr><th>Fault</th><th>Part</th><th>Severity</th><th>Conf.</th><th>Photo</th></tr></thead><tbody>${r.findings.map(f => `<tr><td data-l="Fault">${esc(f.type)}</td><td data-l="Part">${esc(f.part)}</td><td data-l="Severity" class="sev-${esc(f.severity)}">${esc(f.severity)}</td><td data-l="Conf.">${Math.round(f.confidence * 100)}%${f.needsReview ? ' <span class="pill r">review</span>' : ''}</td><td data-l="Photo">${esc(f.photoLabel)}</td></tr>`).join('')}</tbody></table>` : `<p class="mut">${c.status === 'Filed' || c.status === 'ErpFailed' ? 'No automatic findings.' : 'Survey not finished yet.'}</p>`}</div>
      ${r.checks.length ? `<div class="card"><h3>Evidence checks</h3>${r.checks.map(x => `<div>${x.ok === true ? '✓' : x.ok === false ? '⚠' : '•'} ${esc(x.text)}</div>`).join('')}</div>` : ''}
      <div class="card"><h3>Photos (${r.photos.length})</h3><div class="imgs">${r.photos.map(p => `<figure><a href="${esc(p.url)}" target="_blank" rel="noopener"><img src="${esc(p.url)}" alt="${esc(p.label)}" loading="lazy"></a><figcaption><b>${esc(p.label)}</b><br>${fmt(p.receivedAt)}<br>${p.location ? `<a href="${esc(p.mapLink)}" target="_blank" rel="noopener">${esc(p.location.lat.toFixed(5) + ', ' + p.location.lng.toFixed(5))}</a>` : 'No GPS'}${p.liveCamera ? '' : ' · not live'}${p.place ? `<br>${esc(p.place)}` : ''}</figcaption></figure>`).join('') || '<p class="mut">No photos yet.</p>'}</div></div>
      ${r.signatureUrl ? `<div class="card"><h3>Signature</h3><img src="${esc(r.signatureUrl)}" alt="Client signature" style="max-width:300px;width:100%;background:#fff;border-radius:8px"><p class="note" style="overflow-wrap:anywhere">Signed ${fmt(r.signedAt)} · SHA-256 ${esc(r.reportHash)}</p></div>` : ''}</div>`;
    $('#rev')?.addEventListener('click', async () => { await api(`/claims/${encodeURIComponent(no)}/review`, { method: 'POST', body: JSON.stringify({ note: null }) }); openDetail(no); loadClaims(); });
    $('#retry')?.addEventListener('click', async e => { e.target.disabled = true; try { await api(`/claims/${encodeURIComponent(no)}/retry-erp`, { method: 'POST' }); } catch (err) { alert(err.message); } openDetail(no); loadClaims(); });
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
