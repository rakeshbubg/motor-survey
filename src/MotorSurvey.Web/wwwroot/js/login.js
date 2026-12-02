// Sign-in page for both company users ("staff") and UBG admins ("ubg").
(() => {
  'use strict';
  const $ = s => document.querySelector(s);
  const q = new URLSearchParams(location.search);
  let portal = q.get('as') === 'ubg' ? 'ubg' : 'staff';
  const store = () => portal === 'ubg' ? 'uc-ubg' : 'uc-staff';
  const home = () => portal === 'ubg' ? '/admin' : '/';

  function popup(head, text, kind = 'error') {
    return new Promise(res => {
      $('#dlgH').textContent = head; $('#dlgT').textContent = text;
      $('#dlgI').className = 'ico ' + (kind === 'ok' ? 'ok' : kind === 'warn' ? 'warn' : '');
      $('#dlgI').textContent = kind === 'ok' ? '✓' : '!';
      $('#dlg').hidden = false; $('#dlgOk').focus();
      $('#dlgOk').onclick = () => { $('#dlg').hidden = true; res(); };
    });
  }
  addEventListener('keydown', e => { if (e.key === 'Escape' && !$('#dlg').hidden) $('#dlgOk').click(); });

  function setPortal(p) {
    portal = p;
    document.body.classList.toggle('ubg', p === 'ubg');
    $('#tStaff').setAttribute('aria-selected', p === 'staff'); $('#tUbg').setAttribute('aria-selected', p === 'ubg');
    $('#title').textContent = p === 'ubg' ? 'UBG admin sign in' : 'Sign in';
    $('#sub').textContent = p === 'ubg' ? 'For UBG administrators: companies, users and licenses.' : 'Use your username or email ID.';
    history.replaceState(null, '', p === 'ubg' ? '/login?as=ubg' : '/login');
  }
  $('#tStaff').onclick = () => setPortal('staff');
  $('#tUbg').onclick = () => setPortal('ubg');
  const show = which => { $('#signIn').hidden = which !== 'signIn'; $('#forgot').hidden = which !== 'forgot'; (which === 'forgot' ? $('#fForgot').login : $('#fLogin').login).focus(); };
  $('#toForgot').onclick = e => { e.preventDefault(); $('#fForgot').login.value = $('#fLogin').login.value; show('forgot'); };
  $('#toSignIn').onclick = e => { e.preventDefault(); show('signIn'); };
  $('.eye').onclick = () => { const i = $('#fLogin').pw; const v = i.type === 'password'; i.type = v ? 'text' : 'password'; $('.eye').textContent = v ? 'Hide' : 'Show'; };

  const post = async (url, body) => {
    const r = await fetch(url, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) });
    return { ok: r.ok, status: r.status, j: await r.json().catch(() => ({})) };
  };

  $('#fLogin').onsubmit = async e => {
    e.preventDefault();
    const f = e.target, login = f.login.value.trim(), pw = f.pw.value;
    if (!login || !pw) return popup('Enter your details', 'Enter your username or email ID and your password.', 'warn');
    const b = f.querySelector('.primary'); b.disabled = true; b.textContent = 'Signing in…';
    try {
      const { ok, j } = await post(`/api/auth/login?portal=${portal}`, { login, password: pw });
      if (!ok) {
        const head = { user: 'Username or email ID is wrong', password: 'Password is wrong', locked: 'Account locked', expired: 'License expired', company: 'Company not active', disabled: 'Account disabled', portal: 'Wrong sign-in type' }[j.code] || "Can't sign in";
        const other = portal === 'ubg' ? 'Company user' : 'UBG admin';
        const text = j.code === 'user' ? 'No account was found with this username or email ID. Check it and try again.' : j.code === 'portal' ? `This account signs in as "${other}". We've switched it for you — press Sign in again.` : (j.error || 'Please try again.');
        await popup(head, text);
        if (j.code === 'portal') setPortal(portal === 'ubg' ? 'staff' : 'ubg');
        (j.code === 'user' ? f.login : f.pw).select();
        return;
      }
      try { sessionStorage.setItem(store(), j.token); } catch { }
      location.href = home();
    } catch { await popup("Can't connect", 'Check your internet connection and try again.'); }
    finally { b.disabled = false; b.textContent = 'Sign in'; }
  };

  $('#fForgot').onsubmit = async e => {
    e.preventDefault();
    const f = e.target, login = f.login.value.trim();
    if (!login) return popup('Enter your details', 'Enter your username or email ID.', 'warn');
    const b = f.querySelector('.primary'); b.disabled = true;
    try {
      const { ok, status, j } = await post(`/api/auth/forgot?portal=${portal}`, { login });
      if (ok) {
        await popup('Password sent', `We emailed a new password to ${j.sentTo}. It arrives within 15 minutes — check your spam folder too. If it doesn't arrive, please ask your admin. Your current password keeps working until you use the new one.`, 'ok');
        $('#fLogin').login.value = login; show('signIn'); return;
      }
      if (j.code === 'portal') setPortal(portal === 'ubg' ? 'staff' : 'ubg');
      await popup(status === 429 ? 'Already sent' : j.code === 'user' ? 'Username or email ID is wrong' : "Can't send a password", j.code === 'user' ? 'No account was found with this username or email ID. Check it and try again.' : (j.error || 'Please ask your admin.'), status === 429 ? 'warn' : 'error');
    } catch { await popup("Can't connect", 'Check your internet connection and try again.'); }
    finally { b.disabled = false; }
  };

  setPortal(portal);
  $('#fLogin').login.focus();
})();
