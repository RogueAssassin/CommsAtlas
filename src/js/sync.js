/* CommsAtlas — saving to the server.
   With the CommsAtlas server, every change is saved there so everyone sees the same records, and other people's
   changes are picked up. Without the server, everything stays in this browser. */
(function () {
  'use strict';
  const RB = window.RB;
  const esc = RB.esc;
  const S = () => RB.store.state;

  const TOKEN_KEY = 'commsatlas.srv.token';
  const srv = (RB.server = { on: false, status: 'local', who: '', note: '' });
  let pushTimer = null, pollTimer = null, pending = false, inFlight = false;

  function headers() {
    const h = { Accept: 'application/json' };
    let t = null;
    try { t = JSON.parse(localStorage.getItem(TOKEN_KEY) || 'null'); } catch (e) { t = null; }
    if (t && t.token && new Date(t.expires) > new Date()) h.Authorization = 'Bearer ' + t.token;
    return h;
  }
  const hasCredential = () => { const h = headers(); return !!h.Authorization; };
  const base = () => '/api/v1/tenants/' + encodeURIComponent(RB.store.tenantId || 'default');
  function setStatus(st, note) { srv.status = st; srv.note = note || ''; const sb = RB.$('#srvState'); if (sb) sb.outerHTML = RB.server.badge(); }

  srv.headers = headers; // used by plans.js to fetch and store floor plan pictures
  srv.badge = function () {
    const map = { local: ['ok', 'Saved in this browser'], ok: ['ok', 'Saved to the server'], saving: ['', 'Saving to the server…'], offline: ['warn', 'Server unreachable · kept in this browser'], signin: ['warn', 'Sign in again to save to the server'], readonly: ['', 'Server · view only'], conflict: ['warn', 'Updated from the server'] };
    const m = map[srv.status] || map.local;
    return '<span id="srvState" class="' + m[0] + '"' + (srv.note ? ' title="' + esc(srv.note) + '"' : '') + '>' + esc(m[1]) + (srv.status === 'signin' && RB.auth.ssoReady() ? ' <button type="button" class="link-btn" data-act="srv-signin">Sign in</button>' : '') + '</span>';
  };

  async function call(method, path, body) {
    const opt = { method, headers: headers() };
    if (body) { opt.headers['Content-Type'] = 'application/json'; opt.body = JSON.stringify(body); }
    const res = await fetch(path, opt);
    const j = await res.json().catch(() => ({}));
    return { status: res.status, ok: res.ok, j };
  }

  /* ---------- several people at once: a three-way merge ----------
     srvBase is the workspace as the server last had it (as we last read or saved it). Someone else's save and our unsaved changes are
     both compared with it, item by item (each site, rack, device, cable… by its id, then field by field), so both sets of changes are
     kept. Only where two people changed the same field of the same item does ours win. */
  let srvBase = null;
  const J = (x) => JSON.stringify(x === undefined ? null : x);
  const isObj = (x) => x && typeof x === 'object' && !Array.isArray(x);
  const byId = (a) => Array.isArray(a) && a.length > 0 && a.every((x) => isObj(x) && x.id != null);
  function merge3(b, m, t) {
    const jb = J(b), jm = J(m), jt = J(t);
    if (jm === jt) return m;
    if (jm === jb) return t;   // only they changed it
    if (jt === jb) return m;   // only we changed it
    if (isObj(m) && isObj(t)) {
      const bo = isObj(b) ? b : {}, out = {};
      new Set(Object.keys(t).concat(Object.keys(m))).forEach((k) => {
        const v = merge3(bo[k], m[k], t[k]);
        if (v !== undefined) out[k] = v;
      });
      return out;
    }
    if (Array.isArray(m) && Array.isArray(t) && (byId(m) || byId(t)) && (!b || Array.isArray(b))) {
      const bm = new Map((b || []).filter(isObj).map((x) => [String(x.id), x]));
      const mm = new Map(m.map((x) => [String(x.id), x])), tm = new Map(t.map((x) => [String(x.id), x]));
      const out = [];
      const take = (id) => {
        const bx = bm.get(id), mx = mm.get(id), tx = tm.get(id);
        if (mx === undefined && tx === undefined) return;
        if (mx === undefined) { if (bx === undefined || J(bx) !== J(tx)) out.push(tx); return; } // we removed it: gone, unless they changed it since
        if (tx === undefined) { if (bx === undefined || J(bx) !== J(mx)) out.push(mx); return; } // they removed it: gone, unless we changed it
        out.push(merge3(bx, mx, tx));
      };
      const seen = new Set();
      t.forEach((x) => { const id = String(x.id); seen.add(id); take(id); });
      m.forEach((x) => { const id = String(x.id); if (!seen.has(id)) take(id); });
      return out;
    }
    return m; // both changed the same value: ours
  }
  RB.merge3 = function (b, m, t) {
    const out = merge3(b, m, t);
    // The change list is a union of both, newest first.
    if (out && Array.isArray(m && m.history) && Array.isArray(t && t.history)) {
      const seen = new Set(), all = [];
      m.history.concat(t.history).forEach((h) => { const k = h.ts + '|' + h.text + '|' + (h.by || ''); if (!seen.has(k)) { seen.add(k); all.push(h); } });
      out.history = all.sort((x, y) => y.ts - x.ts).slice(0, 400);
    }
    return out;
  };
  const unsaved = () => srvBase != null && J(S()) !== srvBase;

  async function pull(quiet) {
    const r = await call('GET', base() + '/workspace');
    if (r.status === 401) { setStatus('signin', r.j.error); return false; }
    if (!r.ok) { setStatus('offline', r.j.error || 'HTTP ' + r.status); return false; }
    if (r.j.workspace && r.j.rev !== RB.store.serverRev) {
      const theirs = r.j.workspace, theirText = JSON.stringify(theirs);
      if (unsaved()) {
        // We have changes not yet saved: keep them on top of theirs, then save the result.
        const mine = JSON.parse(JSON.stringify(S()));
        RB.store.adopt(RB.merge3(JSON.parse(srvBase), mine, theirs), r.j.rev);
        srvBase = theirText;
        schedule();
      } else { RB.store.adopt(theirs, r.j.rev); srvBase = J(S()); }
      if (!quiet) RB.toast('Updated with the latest changes' + (r.j.savedBy ? ' from ' + r.j.savedBy : ''));
    } else { RB.store.serverRev = r.j.rev || 0; if (r.j.workspace && srvBase == null) srvBase = J(r.j.workspace); }
    return r.j;
  }

  async function push() {
    if (inFlight) { pending = true; return; }
    if (!hasCredential()) { setStatus(RB.auth.ssoReady() ? 'signin' : 'local'); return; }
    inFlight = true; pending = false;
    setStatus('saving');
    try {
      const sent = J(S());
      const r = await call('PUT', base() + '/workspace', { rev: RB.store.serverRev, workspace: JSON.parse(sent) });
      if (r.ok) {
        RB.store.serverRev = r.j.rev; srvBase = sent; setStatus('ok');
        // The server leaves out anything above this person's level, so show what is really saved.
        if (r.j.dropped > 0) { RB.store.serverRev = -1; await pull(true); RB.toast('Some changes need a higher level, so they were not saved.', 'error'); }
      }
      else if (r.status === 409) {
        // Someone else saved first: bring in their changes and keep ours on top (pull merges and saves again).
        await pull(true);
        setStatus('conflict', 'Merged with a save made at the same time');
        RB.toast('Merged with changes made at the same time. Both are kept.');
      } else if (r.status === 401) setStatus('signin', r.j.error);
      else if (r.status === 403) setStatus('readonly', r.j.error);
      else setStatus('offline', r.j.error || 'HTTP ' + r.status);
    } catch (e) { setStatus('offline', e.message); pending = true; }
    finally { inFlight = false; if (pending) schedule(); }
  }
  let dirty = false;
  function schedule() { dirty = true; clearTimeout(pushTimer); pushTimer = setTimeout(() => { dirty = false; push(); }, 1200); }
  /** Saves anything waiting right now (used before switching to another tenant, so nothing lands in the wrong one). */
  srv.flush = async function () {
    clearTimeout(pushTimer);
    if (dirty || pending) { dirty = false; pending = false; for (let i = 0; i < 40 && inFlight; i++) await new Promise((r) => setTimeout(r, 100)); await push(); }
    for (let i = 0; i < 40 && inFlight; i++) await new Promise((r) => setTimeout(r, 100));
  };
  /** Opens the current tenant's records from the server; a brand-new tenant is saved as an empty workspace so it exists there. */
  srv.openTenant = async function (isNew) {
    if (!srv.on || !hasCredential()) return;
    RB.store.serverRev = 0; srvBase = null; // a different tenant: nothing to merge with
    const got = await pull(true);
    if (got && !got.workspace && (isNew || (RB.auth.rank() >= 4 && (S().sites.length || S().racks.length)))) await push();
  };

  /** Called once at start-up, after sign-in. */
  srv.start = async function () {
    if (RB.CONFIG.server === 'off' || location.protocol === 'file:') return;
    try { localStorage.removeItem('commsatlas.srv.apikey'); } catch (e) { /* an old key from the retired data API */ }
    let h = null;
    try { const r = await fetch('/api/v1/health', { headers: { Accept: 'application/json' } }); h = r.ok ? await r.json() : null; } catch (e) { h = null; }
    if (!h || !h.api) return; // a plain web server: everything stays in the browser
    srv.on = true; srv.health = h;
    if (!hasCredential()) { setStatus(RB.auth.ssoReady() ? 'signin' : 'local', 'This browser has no server sign-in yet.'); }
    else {
      try {
        const got = await pull(true);
        // An empty server takes this browser's records, if an Admin is the one opening it.
        if (got && !got.workspace && RB.auth.rank() >= 4 && (S().sites.length || S().racks.length)) await push();
        else if (got) setStatus('ok');
      } catch (e) { setStatus('offline', e.message); }
    }
    RB.store.on(() => { if (!RB.store.adopting && srv.on) schedule(); });
    // Pick up other people's changes.
    clearInterval(pollTimer);
    pollTimer = setInterval(async () => {
      // Not while a change of this person's is waiting to be saved: adopting the server's records now would throw that change away.
      if (document.hidden || inFlight || pending || dirty || !hasCredential()) return;
      try {
        const r = await call('GET', base() + '/rev');
        if (r.ok && r.j.rev && r.j.rev !== RB.store.serverRev) await pull(false);
        else if (r.status === 401) setStatus('signin');
      } catch (e) { setStatus('offline', e.message); }
    }, 5000);
  };

  srv.call = call;
  srv.hasCredential = hasCredential;
})();
