/* CommsAtlas — UniFi equipment specs from Ubiquiti's spec site (techspecs.ui.com): rack height, power, PoE budget, ports, size
   and weight for the model of a UniFi device. The server reads the page (one host, read-only, kept for a week); without a server the
   panel still links straight to the model's page. */
(function () {
  'use strict';
  const RB = window.RB;
  const esc = RB.esc;
  const ic = RB.icon;
  const SITE = 'https://techspecs.ui.com';
  const UNIFI_RE = /^(usw|usl|us-|udm|udr|ucg|uxg|efg|ef-|uck|unvr|envr|u6|u7|uap|usp|ecs|uk-|ufp|ua-|uvc|g\d|ai-|unas|utr|uisp)/i;
  const cache = new Map(); // model → specs (or an error) for this page load

  const slug = (model) => String(model || '').trim().toLowerCase().replace(/[\s_/.]+/g, '-').replace(/[^a-z0-9-]/g, '').replace(/-{2,}/g, '-').replace(/^-|-$/g, '');
  const pageOf = (model) => SITE + '/unifi/switching/' + encodeURIComponent(slug(model));

  /** The UniFi model of a device, or '' when it isn't UniFi equipment. */
  function modelOf(d, t) {
    const m = String((t && t.model) || '').trim();
    if (!m) return '';
    if (t && /ubiquiti/i.test(t.maker || '')) return m;
    return UNIFI_RE.test(m) ? m : '';
  }

  RB.techSpecs = {
    modelOf,
    /** A small inspector section for a UniFi device: open its specs here, or on techspecs.ui.com. */
    inspectorHtml(d, t) {
      const model = modelOf(d, t);
      if (!model) return '';
      return '<div class="insp-sec tspec-sec"><h3>UniFi tech specs</h3>' +
        '<p class="muted small">Rack height, power, PoE budget, ports and size of the <b>' + esc(model) + '</b>, from Ubiquiti’s spec site.</p>' +
        '<div class="btn-row">' + (RB.server && RB.server.on ? '<button type="button" class="btn sm" data-tspec="' + esc(model) + '" data-tspec-dev="' + esc(d.id) + '" data-tspec-units="' + esc(String(RB.unitsOf ? RB.unitsOf(d) : '')) + '">' + ic('info', 14) + ' Show specs</button>' : '') +
        '<a class="btn sm btn--ghost" href="' + esc(pageOf(model)) + '" target="_blank" rel="noopener noreferrer">' + ic('link', 14) + ' techspecs.ui.com</a></div></div>';
    },
    open: openSpecs,
  };

  async function fetchSpecs(model) {
    if (cache.has(model)) return cache.get(model);
    let r;
    try { r = await RB.server.call('GET', '/api/v1/unifi/specs?model=' + encodeURIComponent(model)); } catch (e) { r = { ok: false, j: { error: e.message } }; }
    const got = r.ok ? { ok: true, specs: r.j } : { ok: false, error: (r.j && r.j.error) || 'The specs could not be read.' };
    if (r.ok || r.status === 404) cache.set(model, got); // a missing page stays missing; a network error may be tried again
    return got;
  }

  /** Planning figures from the spec text: the largest wattage named (a PoE switch's figure with PoE output: the worst case) and the
      first weight in kg (pounds converted when only those are given). Null when the text has none. */
  function wattsFrom(text) {
    const all = String(text || '').match(/(\d+(?:[.,]\d+)?)\s*W\b/gi) || [];
    const n = all.map((x) => parseFloat(x.replace(',', '.'))).filter(Number.isFinite);
    return n.length ? Math.round(Math.max.apply(null, n)) : null;
  }
  function kgFrom(text) {
    const s = String(text || '');
    const kg = /(\d+(?:[.,]\d+)?)\s*kg\b/i.exec(s);
    if (kg) return Math.round(parseFloat(kg[1].replace(',', '.')) * 10) / 10;
    const g = /(\d+(?:[.,]\d+)?)\s*g\b/i.exec(s);
    if (g) return Math.round(parseFloat(g[1].replace(',', '.')) / 100) / 10;
    const lb = /(\d+(?:[.,]\d+)?)\s*lb/i.exec(s);
    return lb ? Math.round(parseFloat(lb[1].replace(',', '.')) * 4.536) / 10 : null;
  }
  RB.techSpecs.wattsFrom = wattsFrom; RB.techSpecs.kgFrom = kgFrom;

  async function openSpecs(model, units, devId) {
    const m = RB.modal.open({ title: 'UniFi tech specs · ' + model, wide: true, body: '<p class="hint">Reading techspecs.ui.com…</p>', actions: [{ label: 'Done', kind: 'primary', onClick: (x) => x.close() }] });
    const got = await fetchSpecs(model);
    if (!got.ok) {
      m.body.innerHTML = '<p class="intro">' + esc(got.error) + '</p><p class="hint">Model names in CommsAtlas follow Ubiquiti’s SKU (for example USW-Pro-24-PoE). Edit the device’s template if its model differs, or search the spec site.</p>' +
        '<p><a class="btn sm" href="' + SITE + '" target="_blank" rel="noopener noreferrer">' + ic('link', 14) + ' Search techspecs.ui.com</a></p>';
      return;
    }
    const s = got.specs, f = s.facts || {};
    const fact = (label, v) => (v ? '<div class="tspec-fact"><span>' + esc(label) + '</span><b>' + esc(v).replace(/\n/g, '<br>') + '</b></div>' : '');
    const mismatch = f.rackUnits && units && +units !== +f.rackUnits
      ? '<p class="hint warn">' + ic('info', 14) + ' The spec site says ' + f.rackUnits + 'U; this device takes ' + esc(String(units)) + 'U in the rack. Edit its template if the height is wrong.</p>' : '';
    // Railyard-style: apply the spec's power and weight to every device of this type at once, so rack budgets add up.
    const dev = devId && RB.get.device(devId);
    const tpl = dev && RB.get.template(dev.templateId);
    const w = wattsFrom(f.maxPower), kg = kgFrom(f.weight);
    const canApply = tpl && (w != null || kg != null) && RB.auth && RB.auth.rank && RB.auth.rank() >= 3;
    const same = tpl && RB.num(tpl.watts) === w && RB.num(tpl.kg) === kg;
    const apply = canApply
      ? '<div class="tspec-apply"><span>' + (same ? ic('check', 14) + ' Every <b>' + esc(tpl.name) + '</b> already uses these figures' : 'Use <b>' + (w != null ? w + ' W' : '') + (w != null && kg != null ? ' and ' : '') + (kg != null ? kg + ' kg' : '') + '</b> for every <b>' + esc(tpl.name) + '</b>, so rack power and weight add up.') + '</span>' +
        (same ? '' : '<button type="button" class="btn sm btn--primary" data-tspec-apply>Use these figures</button>') + '</div>' : '';
    m.body.innerHTML = '<div class="tspec">' +
      '<p class="intro"><b>' + esc(s.title || model) + '</b>' + (s.sku ? ' <span class="tag">' + esc(s.sku) + '</span>' : '') + '</p>' + mismatch + apply +
      '<div class="tspec-facts">' + fact('Form factor', f.formFactor) + fact('Ports', f.ports) + fact('Max. power', f.maxPower) + fact('PoE budget', f.poeBudget) +
      fact('Power', f.powerMethod) + fact('Switching', f.switching) + fact('Dimensions', f.dimensions) + fact('Weight', f.weight) + fact('Rack depth', f.rackDepth) + '</div>' +
      (s.sections || []).map((sec, i) => '<details class="tspec-group"' + (i === 0 ? ' open' : '') + '><summary>' + esc(sec.label) + ' <small class="muted">' + sec.rows.length + '</small></summary>' +
        '<table class="tbl tbl--tight"><tbody>' + sec.rows.map((r) => '<tr><th scope="row">' + esc(r.label) + '</th><td>' + esc(r.value).replace(/\n/g, '<br>') + '</td></tr>').join('') + '</tbody></table></details>').join('') +
      '<p class="hint">From <a href="' + esc(s.url || pageOf(model)) + '" target="_blank" rel="noopener noreferrer">' + esc((s.url || pageOf(model)).replace(/^https:\/\//, '')) + '</a>. Kept on the server for a week.</p></div>';
    const ab = m.body.querySelector('[data-tspec-apply]');
    if (ab) ab.addEventListener('click', () => {
      RB.store.commit('Set power and weight of ' + tpl.name + ' from techspecs.ui.com', (st) => {
        const x = st.templates.find((y) => y.id === tpl.id); if (!x) return;
        if (w != null) x.watts = w; if (kg != null) x.kg = kg;
      });
      ab.closest('.tspec-apply').innerHTML = '<span>' + ic('check', 14) + ' Done: every <b>' + esc(tpl.name) + '</b> now counts ' + [w != null ? w + ' W' : '', kg != null ? kg + ' kg' : ''].filter(Boolean).join(' and ') + '. A device’s own figure still wins.</span>';
    });
  }

  document.addEventListener('click', (e) => {
    const b = e.target.closest && e.target.closest('[data-tspec]');
    if (!b) return;
    e.preventDefault();
    openSpecs(b.dataset.tspec, b.dataset.tspecUnits, b.dataset.tspecDev);
  });
})();
