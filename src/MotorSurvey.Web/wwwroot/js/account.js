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

  /** Not signed in: go to the sign-in page (it stores the token and comes back). */
  function login() {
    location.replace(portal === 'ubg' ? '/login?as=ubg' : '/login');
    return new Promise(() => { });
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

  function signOut() { setToken(''); location.replace(portal === 'ubg' ? '/login?as=ubg' : '/login'); }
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
