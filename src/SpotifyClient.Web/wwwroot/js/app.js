// Page behaviour for the MVC views: toasts, menus, small enhancements, and
// "soft navigation". Pages are rendered on the server by Razor; this script
// fetches the next page and swaps only <main>, so the player bar (and the
// music) keeps going while you move around the app.
(() => {
  'use strict';

  const csrfToken = () => document.querySelector('meta[name="csrf-token"]')?.content ?? '';

  /** POST JSON to our own API with the antiforgery token. Returns parsed JSON or null. */
  async function post(url, body) {
    const res = await fetch(url, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'Accept': 'application/json',
        'X-Requested-With': 'fetch',
        'X-CSRF-TOKEN': csrfToken(),
      },
      body: body === undefined ? '{}' : JSON.stringify(body),
    });
    return handleJson(res);
  }

  async function get(url) {
    const res = await fetch(url, { headers: { 'Accept': 'application/json', 'X-Requested-With': 'fetch' }, cache: 'no-store' });
    return handleJson(res);
  }

  async function handleJson(res) {
    if (res.status === 401) {
      window.location.href = '/account/login?returnUrl=' + encodeURIComponent(location.pathname + location.search);
      throw new Error('Signed out');
    }
    const text = await res.text();
    const data = text ? JSON.parse(text) : null;
    if (!res.ok) throw new Error(data?.error ?? `Request failed (${res.status})`);
    return data;
  }

  // ---- Toasts ----
  function toast(message, kind = 'info') {
    const box = document.getElementById('toasts');
    if (!box || !message) return;
    const el = document.createElement('div');
    el.setAttribute('role', kind === 'error' ? 'alert' : 'status');
    el.className = 'pointer-events-auto rounded-xl border px-4 py-3 text-sm shadow-xl shadow-black/50 ' +
      (kind === 'error' ? 'border-red-900 bg-red-950 text-red-100' : 'border-green-900 bg-green-950 text-green-100');
    el.textContent = message; // textContent, never innerHTML: messages can't inject markup
    box.appendChild(el);
    setTimeout(() => el.remove(), kind === 'error' ? 6000 : 2800);
  }

  // ---- Per-page enhancements (run on load and after every soft navigation) ----
  function enhance(root) {
    // Bar widths: CSP blocks inline style="", but setting styles from script is allowed.
    root.querySelectorAll('[data-width]').forEach((el) => {
      el.style.width = Math.max(0, Math.min(100, Number(el.dataset.width))) + '%';
    });
    root.querySelectorAll('[data-flash]').forEach((el) => {
      toast(el.dataset.flash);
      el.remove();
    });
    document.title = (root.dataset.title ? root.dataset.title + ' · ' : '') + 'Spotify Client';
    document.querySelectorAll('[data-nav]').forEach((a) => {
      const path = (location.pathname === '/' ? '/search' : location.pathname).toLowerCase();
      a.classList.toggle('is-active', path.startsWith(a.dataset.nav));
    });
    window.dispatchEvent(new CustomEvent('sc:page', { detail: root }));
  }

  // ---- Soft navigation ----
  async function navigate(url, { method = 'GET', body = null, push = true } = {}) {
    let res;
    try {
      res = await fetch(url, {
        method,
        body,
        headers: { 'X-Requested-With': 'fetch', ...(method !== 'GET' ? { 'X-CSRF-TOKEN': csrfToken() } : {}) },
      });
    } catch {
      window.location.href = url; // network hiccup: fall back to a normal page load
      return;
    }
    if (res.status === 401) {
      window.location.href = '/account/login?returnUrl=' + encodeURIComponent(new URL(url, location.href).pathname);
      return;
    }

    const doc = new DOMParser().parseFromString(await res.text(), 'text/html');
    const newMain = doc.getElementById('main');
    // Pages outside the app shell (login, errors) get a real page load.
    if (!newMain || !doc.getElementById('shell')) {
      window.location.href = res.url;
      return;
    }

    const newToken = doc.querySelector('meta[name="csrf-token"]')?.content;
    if (newToken) document.querySelector('meta[name="csrf-token"]').content = newToken;

    document.getElementById('main').replaceWith(newMain);
    if (push) history.pushState({}, '', res.url);
    else history.replaceState({}, '', res.url);
    enhance(newMain);
  }

  function isSoftNavLink(a, event) {
    if (!a || a.target || a.hasAttribute('download') || a.closest('[data-no-nav]')) return false;
    if (event.metaKey || event.ctrlKey || event.shiftKey || event.altKey || event.button !== 0) return false;
    const url = new URL(a.href, location.href);
    return url.origin === location.origin && !url.pathname.toLowerCase().startsWith('/account') && !url.hash;
  }

  document.addEventListener('click', (event) => {
    const a = event.target.closest('a[href]');
    if (!isSoftNavLink(a, event)) return;
    event.preventDefault();
    navigate(a.href);
  });

  document.addEventListener('submit', async (event) => {
    const form = event.target;
    if (!(form instanceof HTMLFormElement) || form.closest('[data-no-nav]')) return;
    event.preventDefault();
    const method = (form.getAttribute('method') || 'GET').toUpperCase();
    const data = new FormData(form);
    form.closest('details[data-menu]')?.removeAttribute('open');

    // "Add to queue", "Add to playlist": stay on the page, show a toast.
    if (form.hasAttribute('data-ajax')) {
      try {
        const res = await fetch(form.action, {
          method: 'POST',
          body: data,
          headers: { 'Accept': 'application/json', 'X-Requested-With': 'fetch', 'X-CSRF-TOKEN': csrfToken() },
        });
        const json = await handleJson(res);
        toast(json?.message ?? 'Done');
      } catch (e) {
        if (e.message !== 'Signed out') toast(e.message, 'error');
      }
      return;
    }

    if (method === 'GET') {
      const url = new URL(form.action || location.href);
      url.search = new URLSearchParams(data).toString();
      navigate(url.toString());
    } else {
      navigate(form.action, { method, body: data });
    }
  });

  window.addEventListener('popstate', () => navigate(location.href, { push: false }));

  // ---- Menus: close an open "⋯" menu when clicking elsewhere or pressing Escape ----
  document.addEventListener('click', (event) => {
    document.querySelectorAll('details[data-menu][open]').forEach((d) => {
      if (!d.contains(event.target)) d.removeAttribute('open');
    });
  });
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape') document.querySelectorAll('details[data-menu][open]').forEach((d) => d.removeAttribute('open'));
  });

  // The Stats page shows hours and days in the viewer's time zone.
  document.cookie = `tz_offset=${-new Date().getTimezoneOffset()}; path=/; SameSite=Lax`;

  window.sc = { post, get, toast, navigate, csrfToken };

  document.addEventListener('DOMContentLoaded', () => {
    const main = document.getElementById('main');
    if (main) enhance(main);
  });
})();
