// UBG admin portal: client companies, their users (up to 100 each) and licenses.
(() => {
  'use strict';
  const $ = s => document.querySelector(s);
  const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const acct = window.UniAccount({ portal: 'ubg', storage: 'uc-ubg', title: '<img src="/img/ubgroup-logo.png" alt="UBGroup" style="height:56px">', hint: 'UBG administrators only.' });
  const fmtD = d => d ? acct.fmtDate(d) : '—';
  const fmtT = t => t ? new Date(t).toLocaleString('en-GB', { day: '2-digit', month: 'short', year: 'numeric', hour: '2-digit', minute: '2-digit' }) : 'Never';
  let companies = [], open = null; // open = company id being viewed

  async function api(path, opt = {}) {
    const r = await fetch('/api/ubg' + path, { ...opt, headers: { 'X-Staff-Key': acct.token, ...(opt.body && !(opt.body instanceof FormData) ? { 'Content-Type': 'application/json' } : {}) } });
    if (r.status === 401) { acct.setToken(''); location.reload(); throw new Error('Signed out'); }
    if (r.status === 403) { await acct.changePassword(true); location.reload(); throw new Error('Signed out'); }
    const j = await r.json().catch(() => ({}));
    if (!r.ok) throw new Error(j.error || j.detail || j.title || ('HTTP ' + r.status));
    return j;
  }
  const json = (method, body) => ({ method, body: JSON.stringify(body ?? {}) });
  const oops = e => acct.popup('Something went wrong', e.message, 'error');

  const statusPill = c => `<span class="pill ${c.status === 'Active' ? 'g' : c.status === 'Expiring soon' ? 'y' : 'r'}">${esc(c.status)}</span>`;
  const daysText = c => c.daysLeft < 0 ? `Expired ${-c.daysLeft} day${c.daysLeft === -1 ? '' : 's'} ago` : c.daysLeft === 0 ? 'Ends today' : `${c.daysLeft} day${c.daysLeft === 1 ? '' : 's'} left`;

  // ---------- form pop-up ----------
  const modal = document.createElement('div'); modal.className = 'modal hide'; modal.setAttribute('role', 'dialog'); modal.setAttribute('aria-modal', 'true'); document.body.appendChild(modal);
  function form(title, fields, submitLabel, onSubmit) {
    modal.innerHTML = `<form class="card acct" novalidate><h3>${esc(title)}</h3>${fields}<p class="err" role="alert"></p>
      <div class="row" style="justify-content:flex-end;gap:8px"><button type="button" data-x>Cancel</button><button class="p">${esc(submitLabel)}</button></div></form>`;
    modal.classList.remove('hide');
    const f = modal.querySelector('form'), err = f.querySelector('.err');
    f.querySelector('[data-x]').onclick = close;
    f.querySelector('input,select')?.focus();
    f.onsubmit = async e => {
      e.preventDefault(); err.textContent = ''; const b = f.querySelector('button.p'); b.disabled = true;
      try { await onSubmit(f); } catch (x) { err.textContent = x.message; } finally { b.disabled = false; }
    };
  }
  function close() { modal.classList.add('hide'); modal.innerHTML = ''; }

  // ---------- companies ----------
  async function loadCompanies() { companies = await api('/companies'); render(); }
  function render() { open && companies.some(c => c.id === open) ? renderCompany() : (open = null, renderList()); }

  function renderList() {
    $('#main').innerHTML = `<div class="row" style="justify-content:space-between;align-items:center;margin-bottom:14px">
        <div><h1 style="margin:0">Client companies</h1><p class="mut" style="margin:4px 0 0">${companies.length} compan${companies.length === 1 ? 'y' : 'ies'} using Uni Claims</p></div>
        <button class="p" id="addCo">+ Add company</button></div>
      ${companies.length ? `<div class="co-grid">${companies.map(c => `
        <button type="button" class="card co-card" data-id="${esc(c.id)}">
          <div class="co-top">${c.logo ? `<img src="${esc(c.logo)}?v=${Date.now()}" alt="" class="co-logo">` : `<span class="co-init">${esc(c.name.slice(0, 2).toUpperCase())}</span>`}
            <div><b>${esc(c.name)}</b>${c.nameAr ? `<div class="mut" dir="rtl">${esc(c.nameAr)}</div>` : ''}</div></div>
          <div class="co-meta"><span>Users <b>${c.users} / ${c.maxUsers}</b></span><span>Key <b class="mono">${esc(c.licenseKey)}</b></span>
            <span>Expires <b>${fmtD(c.licenseExpires)}</b></span><span>${statusPill(c)} <small class="mut">${daysText(c)}</small></span></div>
        </button>`).join('')}</div>` : `<div class="card"><p>No companies yet. Press <b>+ Add company</b> to add the first one.</p></div>`}`;
    $('#addCo').onclick = () => companyForm(null);
    document.querySelectorAll('.co-card').forEach(b => b.onclick = () => { open = b.dataset.id; location.hash = open; renderCompany(); });
  }

  function companyForm(c) {
    form(c ? 'Edit company' : 'Add company', `
      <label class="f">Company name<input type="text" name="name" maxlength="80" value="${esc(c?.name)}" required></label>
      <label class="f">Name in Arabic (optional)<input type="text" name="nameAr" maxlength="80" dir="rtl" value="${esc(c?.nameAr)}"></label>
      <label class="f">Contact email ID (optional)<input type="email" name="email" value="${esc(c?.contactEmail)}"></label>
      ${c ? '' : '<p class="mut">An 8-character license key valid for one year is created automatically.</p>'}`,
      c ? 'Save' : 'Add company', async f => {
        const body = { name: f.name.value, nameAr: f.nameAr.value, contactEmail: f.email.value };
        const r = c ? await api(`/companies/${c.id}`, json('PUT', body)) : await api('/companies', json('POST', body));
        close(); await loadCompanies();
        if (!c) { open = r.id; location.hash = r.id; renderCompany(); acct.popup('Company added', `${r.name} is ready. License key ${r.licenseKey}, valid until ${fmtD(r.licenseExpires)}. Now add its users.`); }
      });
  }

  // ---------- one company: license + users ----------
  async function renderCompany() {
    const c = companies.find(x => x.id === open);
    $('#main').innerHTML = `<p><a href="#" id="back">← All companies</a></p>
      <div class="row" style="justify-content:space-between;align-items:flex-start;gap:12px;flex-wrap:wrap">
        <div class="co-top">${c.logo ? `<img src="${esc(c.logo)}?v=${Date.now()}" alt="" class="co-logo big">` : `<span class="co-init big">${esc(c.name.slice(0, 2).toUpperCase())}</span>`}
          <div><h1 style="margin:0">${esc(c.name)}</h1>${c.nameAr ? `<div class="mut" dir="rtl">${esc(c.nameAr)}</div>` : ''}${c.contactEmail ? `<div class="mut">${esc(c.contactEmail)}</div>` : ''}</div></div>
        <div class="row" style="gap:8px;flex-wrap:wrap"><button class="sm" id="editCo">Edit</button><label class="btn sm" style="min-height:36px;padding:4px 12px;font-size:14px">Upload logo<input type="file" id="logoIn" accept="image/png,image/jpeg,image/webp" hidden></label>
          ${c.logo ? '<button class="sm" id="rmLogo">Remove logo</button>' : ''}<button class="sm danger" id="delCo">Delete company</button></div></div>

      <section class="card" style="margin-top:16px"><h2 style="margin-top:0">License</h2>
        <div class="kv form2"><div><span>License key</span><b class="mono big-key">${esc(c.licenseKey)}</b> <button class="sm ghost" id="copyKey">Copy</button></div>
          <div><span>Status</span><b>${statusPill(c)} ${daysText(c)}</b></div>
          <div><span>Issued</span><b>${fmtD(c.licenseIssued)}</b></div><div><span>Expires</span><b>${fmtD(c.licenseExpires)}</b></div></div>
        <div class="row" style="gap:8px;margin-top:12px;flex-wrap:wrap"><button class="sm" id="chgExp">Change expiry date</button><button class="sm" id="renew">New key (+1 year)</button></div>
        <p class="note">Users see a reminder at sign-in from 3 days before the expiry date. After it, sign-in and survey links stop until you renew.</p></section>

      <section class="card" style="margin-top:16px" id="brandSec">
        <div class="row" style="justify-content:space-between;align-items:center;gap:8px;flex-wrap:wrap"><h2 style="margin:0">Report branding</h2>
          <div class="row" style="gap:8px"><a class="btn sm" target="_blank" rel="noopener" id="pvEn">Preview PDF (English)</a><a class="btn sm" target="_blank" rel="noopener" id="pvAr">Preview (Arabic)</a></div></div>
        <p class="note" style="margin:4px 0 12px">The company logo shows at the top right of every report. The footer prints at the bottom of every page.</p>
        <div class="f" style="margin:0 0 12px">Company logo
          <div class="row" style="gap:12px;align-items:center;margin-top:6px;flex-wrap:wrap">
            <div class="logo-box">${c.logo ? `<img src="${esc(c.logo)}?v=${Date.now()}" alt="Company logo">` : '<span class="note">No logo yet</span>'}</div>
            <label class="btn sm">Upload logo<input type="file" id="logoIn2" accept="image/png,image/jpeg,image/webp" hidden></label>
            ${c.logo ? '<button type="button" class="sm" id="rmLogo2">Remove</button>' : ''}
            <span class="note">PNG, JPG or WebP, under 1 MB. A wide logo with a transparent background looks best.</span>
          </div></div>
        <form id="brandF" class="stack" style="gap:10px">
          <label class="f" style="margin:0">Footer · English (up to 3 lines; empty = company name)<textarea name="en" rows="3" maxlength="400" placeholder="${esc(c.defaultEn)}">${esc(c.footerEn)}</textarea></label>
          <label class="f" style="margin:0">Footer · Arabic (used on Arabic reports; English is used if empty)<textarea name="ar" rows="3" dir="rtl" maxlength="400" placeholder="${esc(c.defaultAr)}">${esc(c.footerAr)}</textarea></label>
          <label class="check" style="margin:0"><input type="checkbox" name="cn" ${c.footerShowClaim !== false ? 'checked' : ''}><span>Show the claim number on the right of the footer</span></label>
          <label class="f" style="margin:0">Photo distance warning (metres)<input type="number" name="dist" min="1" max="1000" step="0.5" value="${esc(c.distanceM ?? 5)}" style="max-width:160px">
            <span class="note">The customer sees a pop-up when a photo is taken further than this from their first photo (phone GPS error is allowed for). 5 m ≈ 16 ft.</span></label>
          <div class="row" style="justify-content:flex-end;gap:8px"><span class="note" id="brandMsg"></span><button class="p sm">Save branding</button></div>
        </form></section>

      <section class="card" style="margin-top:16px"><div class="row" style="justify-content:space-between;align-items:center">
        <h2 style="margin:0">Users <small class="mut" id="uCount"></small></h2><button class="p sm" id="addUser">+ Add user</button></div>
        <div id="users" style="margin-top:10px"><p class="mut">Loading…</p></div></section>`;
    $('#back').onclick = e => { e.preventDefault(); open = null; location.hash = ''; renderList(); };
    $('#editCo').onclick = () => companyForm(c);
    $('#copyKey').onclick = async () => { try { await navigator.clipboard.writeText(c.licenseKey); $('#copyKey').textContent = 'Copied'; } catch { acct.popup('License key', c.licenseKey); } };
    $('#logoIn').onchange = async e => {
      const file = e.target.files[0]; if (!file) return;
      const fd = new FormData(); fd.append('logo', file);
      try { await api(`/companies/${c.id}/logo`, { method: 'POST', body: fd }); await loadCompanies(); } catch (x) { oops(x); }
    };
    if ($('#rmLogo')) $('#rmLogo').onclick = async () => { try { await api(`/companies/${c.id}/logo`, { method: 'DELETE' }); await loadCompanies(); } catch (x) { oops(x); } };
    $('#delCo').onclick = async () => {
      if (await acct.popup('Delete company?', `Delete ${c.name}? All its users are switched off at once and can no longer sign in. Its claims and photos are kept in storage.`, 'warn', ['Cancel', 'Delete company']) !== 1) return;
      try { await api(`/companies/${c.id}`, { method: 'DELETE' }); open = null; location.hash = ''; await loadCompanies(); } catch (x) { oops(x); }
    };
    $('#chgExp').onclick = () => form('Change expiry date', `<label class="f">New expiry date<input type="date" name="d" value="${esc(c.licenseExpires)}" required></label>
        <p class="mut">The license key stays the same.</p>`, 'Save', async f => {
      if (!f.d.value) throw new Error('Choose a date.');
      await api(`/companies/${c.id}/license/expiry`, json('POST', { expires: f.d.value })); close(); await loadCompanies();
    });
    $('#renew').onclick = async () => {
      if (await acct.popup('Create a new key?', `A new 8-character key is created for ${c.name}, valid for one year from today. The old key stops working.`, 'warn', ['Cancel', 'Create new key']) !== 1) return;
      try { const r = await api(`/companies/${c.id}/license/renew`, { method: 'POST' }); await loadCompanies(); acct.popup('New license key', `${r.licenseKey} — valid until ${fmtD(r.licenseExpires)}.`); } catch (x) { oops(x); }
    };
    $('#pvEn').href = `/api/ubg/companies/${c.id}/branding/preview?lang=en&k=${encodeURIComponent(acct.token)}`;
    $('#pvAr').href = `/api/ubg/companies/${c.id}/branding/preview?lang=ar&k=${encodeURIComponent(acct.token)}`;
    $('#brandF').onsubmit = async e => {
      e.preventDefault(); const f = e.target;
      try { await api(`/companies/${c.id}/branding`, json('PUT', { footerEn: f.en.value, footerAr: f.ar.value, showClaim: f.cn.checked, distanceM: +f.dist.value })); await loadCompanies(); acct.popup('Branding saved', 'New reports for this company will use the logo and footer.'); }
      catch (x) { oops(x); }
    };
    $('#logoIn2').onchange = $('#logoIn').onchange;
    if ($('#rmLogo2')) $('#rmLogo2').onclick = async () => { try { await api(`/companies/${c.id}/logo`, { method: 'DELETE' }); await loadCompanies(); } catch (x) { oops(x); } };
    $('#addUser').onclick = () => userForm(c);
    loadUsers(c);
  }

  async function loadUsers(c) {
    let users; try { users = await api(`/companies/${c.id}/users`); } catch (x) { $('#users').innerHTML = `<p class="err">${esc(x.message)}</p>`; return; }
    $('#uCount').textContent = `${users.length} / ${c.maxUsers}`;
    $('#addUser').disabled = users.length >= c.maxUsers;
    $('#users').innerHTML = users.length ? `<table class="rs"><thead><tr><th>#</th><th>Name</th><th>Username</th><th>Email ID</th><th>Role</th><th>Status</th><th>Last sign-in</th><th></th></tr></thead><tbody>
      ${users.map((u, i) => `<tr><td data-l="#">${i + 1}</td><td data-l="Name"><b>${esc(u.fullName)}</b></td><td data-l="Username" class="mono">${esc(u.username)}</td><td data-l="Email ID">${esc(u.email)}</td>
        <td data-l="Role">${u.role === 'CompanyAdmin' ? 'Company admin' : 'Staff'}</td>
        <td data-l="Status">${!u.active ? '<span class="pill r">Disabled</span>' : u.locked ? '<span class="pill y">Locked</span>' : u.mustChange ? '<span class="pill">New</span>' : '<span class="pill g">Active</span>'}</td>
        <td data-l="Last sign-in">${fmtT(u.lastLogin)}</td>
        <td class="acts"><button class="sm" data-a="reset" data-u="${esc(u.username)}">Reset password</button>
          <button class="sm" data-a="active" data-u="${esc(u.username)}" data-on="${u.active ? 0 : 1}">${u.active ? 'Disable' : 'Enable'}</button>
          <button class="sm danger" data-a="del" data-u="${esc(u.username)}" data-n="${esc(u.fullName)}">Delete</button></td></tr>`).join('')}</tbody></table>`
      : `<p class="mut">No users yet. Press <b>+ Add user</b> to add the first person.</p>`;
    $('#users').querySelectorAll('[data-a]').forEach(b => b.onclick = () => userAction(c, b.dataset));
  }

  function shownPassword(title, r) {
    if (r.emailed) return acct.popup(title, `The sign-in details were emailed to ${r.user.email}.`);
    return acct.popup(title, `The email could not be sent (${r.problem}). Give this password to ${r.user.fullName} yourself — it is shown only once: ${r.password}`, 'warn');
  }

  function userForm(c) {
    form(`Add user · ${c.name}`, `
      <label class="f">Full name<input type="text" name="full" maxlength="80" required></label>
      <label class="f">Username<input type="text" name="user" maxlength="40" autocapitalize="none" spellcheck="false" required></label>
      <label class="f">Email ID<input type="email" name="email" required></label>
      <label class="f">Role<select name="role"><option value="Staff">Staff — claims desk and UW records</option><option value="CompanyAdmin">Company admin — also the ERP connection</option></select></label>
      <p class="mut">A password is created automatically and emailed to the user. They choose their own at first sign-in.</p>`,
      'Add user', async f => {
        const r = await api(`/companies/${c.id}/users`, json('POST', { fullName: f.full.value, username: f.user.value, email: f.email.value, role: f.role.value }));
        close(); await loadCompanies(); await shownPassword('User added', r);
      });
  }

  async function userAction(c, d) {
    try {
      if (d.a === 'del') {
        if (await acct.popup('Delete user?', `Delete ${d.n} (${d.u})? They can no longer sign in. This can't be undone.`, 'warn', ['Cancel', 'Delete user']) !== 1) return;
        await api(`/users/${encodeURIComponent(d.u)}`, { method: 'DELETE' }); await loadCompanies(); return;
      }
      if (d.a === 'reset') {
        if (await acct.popup('Reset password?', `A new password is created for ${d.u} and emailed to them. Their old password stops working.`, 'warn', ['Cancel', 'Reset password']) !== 1) return;
        const r = await api(`/users/${encodeURIComponent(d.u)}/reset`, { method: 'POST' }); await shownPassword('Password reset', r); return loadUsers(c);
      }
      if (d.a === 'active') { await api(`/users/${encodeURIComponent(d.u)}/active`, json('POST', { active: d.on === '1' })); return loadUsers(c); }
    } catch (x) { oops(x); }
  }

  // ---------- start ----------
  async function boot() {
    if (!acct.token) await acct.login();
    const me = await api('/me');
    if (me.mustChange) await acct.changePassword(true);
    $('#who').innerHTML = `<span><b>${esc(me.displayName)}</b><br><small>UBG admin</small></span><button type="button" id="chgPw">Change password</button><button type="button" id="signOut">Sign out</button>`;
    $('#chgPw').onclick = () => acct.changePassword(false);
    $('#signOut').onclick = acct.signOut;
    open = location.hash.slice(1) || null;
    await loadCompanies();
  }
  addEventListener('hashchange', () => { const h = location.hash.slice(1) || null; if (h !== open) { open = h; render(); } });
  boot().catch(oops);
})();
