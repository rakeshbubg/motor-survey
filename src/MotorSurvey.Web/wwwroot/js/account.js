// Shared sign-in for the staff screens (portal "staff") and the UBG admin portal (portal "ubg"):
// sign-in box, error pop-ups, first-time password change, change password, sign out.
window.UniAccount = ({ portal, storage, title, hint }) => {
  const esc = v => String(v ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  let token = ''; try { token = sessionStorage.getItem(storage) || ''; } catch { }
  const setToken = t => { token = t || ''; try { t ? sessionStorage.setItem(storage, t) : sessionStorage.removeItem(storage); } catch { } };

  const host = document.createElement('div'); host.className = 'modal hide'; host.setAttribute('role', 'dialog'); host.setAttribute('aria-modal', 'true');
  document.body.appendChild(host);
  const show = html => { host.innerHTML = `<div class="card acct">${html}</div>`; host.classList.remove('hide'); return host.firstElementChild; };
  const hide = () => { host.classList.add('hide'); host.innerHTML = ''; };

  /** A message pop-up. kind: info | warn | error. Resolves with the index of the button pressed. */
  function popup(heading, text, kind = 'info', buttons = ['OK']) {
    return new Promise(res => {
      const box = show(`<div class="acct-head ${kind}"><span class="acct-ico" aria-hidden="true">${kind === 'error' ? '!' : kind === 'warn' ? '!' : 'i'}</span><h3>${esc(heading)}</h3></div>
        <p>${esc(text)}</p><div class="row" style="justify-content:flex-end;margin-top:14px">${buttons.map((b, i) => `<button type="button" class="${i === buttons.length - 1 ? 'p' : ''}" data-i="${i}">${esc(b)}</button>`).join('')}</div>`);
      box.querySelectorAll('[data-i]').forEach(b => b.onclick = () => { hide(); res(+b.dataset.i); });
      box.querySelector('[data-i]:last-child').focus();
    });
  }

  /** Shows the sign-in box until sign-in succeeds; resolves with the server's answer (token, user, company, license). */
  function login() {
    return new Promise(res => {
      const draw = (login = '') => {
        const box = show(`<div class="acct-logo">${title}</div><h3>Sign in</h3><p class="mut">${esc(hint)}</p>
          <form class="stack" style="gap:10px" novalidate>
            <label class="f">Username or email ID<input type="text" name="login" autocomplete="username" value="${esc(login)}" required></label>
            <label class="f">Password<input type="password" name="pw" autocomplete="current-password" required></label>
            <button class="p w100" style="margin-top:4px">Sign in</button></form>`);
        const f = box.querySelector('form');
        (login ? f.pw : f.login).focus();
        f.onsubmit = async e => {
          e.preventDefault();
          const l = f.login.value.trim(), p = f.pw.value;
          if (!l || !p) { await popup('Enter your details', 'Enter your username or email ID and your password.', 'warn'); return draw(l); }
          f.querySelector('button').disabled = true;
          let r, j;
          try { r = await fetch(`/api/auth/login?portal=${portal}`, { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ login: l, password: p }) }); j = await r.json(); }
          catch { await popup("Can't connect", 'Check your internet connection and try again.', 'error'); return draw(l); }
          if (!r.ok) {
            const head = { user: 'Username or email ID is wrong', password: 'Password is wrong', locked: 'Account locked', expired: 'License expired', company: 'Company not active', disabled: 'Account disabled', portal: "Can't sign in here" }[j.code] || "Can't sign in";
            const text = j.code === 'user' ? 'No account was found with this username or email ID. Check it and try again.' : (j.error || 'Please try again.');
            await popup(head, text, 'error');
            return draw(j.code === 'user' ? '' : l);
          }
          setToken(j.token); hide(); res(j);
        };
      };
      draw();
    });
  }

  /** Change password; forced = first sign-in (can't be skipped). */
  function changePassword(forced) {
    return new Promise(res => {
      const box = show(`<h3>${forced ? 'Choose your password' : 'Change password'}</h3>
        <p class="mut">${forced ? 'For your security, replace the password you received by email before you continue.' : 'Use at least 8 characters, with letters and numbers.'}</p>
        <form class="stack" style="gap:10px">
          <label class="f">${forced ? 'Password from the email' : 'Current password'}<input type="password" name="cur" autocomplete="current-password" required></label>
          <label class="f">New password<input type="password" name="n1" autocomplete="new-password" minlength="8" required></label>
          <label class="f">Repeat new password<input type="password" name="n2" autocomplete="new-password" minlength="8" required></label>
          <p class="err" role="alert"></p>
          <div class="row" style="justify-content:flex-end">${forced ? '' : '<button type="button" data-cancel>Cancel</button>'}<button class="p">Save password</button></div></form>`);
      const f = box.querySelector('form'), err = box.querySelector('.err'); f.cur.focus();
      box.querySelector('[data-cancel]')?.addEventListener('click', () => { hide(); res(false); });
      f.onsubmit = async e => {
        e.preventDefault(); err.textContent = '';
        if (f.n1.value !== f.n2.value) { err.textContent = 'The new passwords do not match.'; return; }
        const r = await fetch('/api/auth/password', { method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Staff-Key': token }, body: JSON.stringify({ current: f.cur.value, new: f.n1.value }) });
        const j = await r.json().catch(() => ({}));
        if (!r.ok) { err.textContent = j.error || 'Could not change the password.'; return; }
        hide(); await popup('Password changed', 'Your new password is saved.', 'info'); res(true);
      };
    });
  }

  function signOut() { setToken(''); location.hash = ''; location.reload(); }
  const fmtDate = d => new Date(d + 'T00:00:00').toLocaleDateString('en-GB', { day: '2-digit', month: 'short', year: 'numeric' });

  /** At sign-in: from 3 days before the license ends, remind the user (once per sign-in). */
  async function licenseWarning(lic) {
    if (!lic || !lic.warn || lic.daysLeft < 0) return;
    try { if (sessionStorage.getItem(storage + '-warned') === token) return; sessionStorage.setItem(storage + '-warned', token); } catch { }
    const when = lic.daysLeft === 0 ? 'today' : `in ${lic.daysLeft} day${lic.daysLeft === 1 ? '' : 's'}`;
    await popup('License expiring soon', `Your company's Uni Claims license ends ${when} (${fmtDate(lic.expires)}). Please contact UBG to renew it.`, 'warn');
  }

  return { get token() { return token; }, setToken, login, popup, changePassword, signOut, licenseWarning, fmtDate };
};
