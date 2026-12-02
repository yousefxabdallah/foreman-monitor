// Print Monitor dashboard. No external libraries; all data comes from this server's /api.
(function () {
  'use strict';

  const state = { range: '30', from: '', to: '', printer: '', user: '', computer: '' };
  const view = {
    printerSort: { key: 'pages', dir: -1 },
    showIdle: true,
    printerSearch: '',
    showAll: { users: false, computers: false },
    jobSearch: '',
    jobLimit: 100
  };
  let dashboard = null;
  let status = null;
  let jobs = null;
  let loading = false;
  let reloadQueued = false;
  let jobsRequest = 0;
  let jobTimer = 0;

  const $ = (id) => document.getElementById(id);
  const nf = new Intl.NumberFormat();
  const pf = new Intl.NumberFormat(undefined, { style: 'percent', maximumFractionDigits: 1 });

  // ---------- helpers ----------
  function el(tag, attrs, ...children) {
    const node = document.createElement(tag);
    if (attrs) {
      for (const [k, v] of Object.entries(attrs)) {
        if (v === null || v === undefined || v === false) continue;
        if (k === 'class') node.className = v;
        else if (k === 'text') node.textContent = v;
        else if (k === 'style') node.style.cssText = v; // CSSOM: allowed by the page's CSP
        else if (k.startsWith('on')) node.addEventListener(k.slice(2), v);
        else node.setAttribute(k, v === true ? '' : String(v));
      }
    }
    for (const c of children.flat()) {
      if (c === null || c === undefined || c === false) continue;
      node.append(c instanceof Node ? c : document.createTextNode(String(c)));
    }
    return node;
  }

  function svg(tag, attrs) {
    const node = document.createElementNS('http://www.w3.org/2000/svg', tag);
    for (const [k, v] of Object.entries(attrs || {})) node.setAttribute(k, String(v));
    return node;
  }

  const fmt = (n) => nf.format(n || 0);

  function fmtBytes(n) {
    if (!n) return '0 B';
    const units = ['B', 'KB', 'MB', 'GB', 'TB'];
    let i = 0;
    while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
    return (i === 0 ? n : n.toFixed(n >= 100 ? 0 : 1)) + ' ' + units[i];
  }

  function fmtDateTime(iso) {
    if (!iso) return '—';
    return new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
  }

  function relTime(iso) {
    if (!iso) return 'never';
    const s = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
    if (s < 60) return 'just now';
    if (s < 3600) return Math.round(s / 60) + ' min ago';
    if (s < 86400) return Math.round(s / 3600) + ' h ago';
    if (s < 86400 * 45) return Math.round(s / 86400) + ' days ago';
    return fmtDateTime(iso);
  }

  function ymd(d) {
    const p = (n) => String(n).padStart(2, '0');
    return d.getFullYear() + '-' + p(d.getMonth() + 1) + '-' + p(d.getDate());
  }

  function parseYmd(s) {
    const [y, m, d] = s.split('-').map(Number);
    return new Date(y, m - 1, d);
  }

  function shortDate(s, bucket) {
    const d = parseYmd(s);
    if (bucket === 'month') return d.toLocaleDateString(undefined, { month: 'short', year: '2-digit' });
    return d.toLocaleDateString(undefined, { month: 'short', day: 'numeric' });
  }

  function computeRange() {
    const today = new Date();
    today.setHours(0, 0, 0, 0);
    const addDays = (d, n) => { const x = new Date(d); x.setDate(x.getDate() + n); return x; };
    switch (state.range) {
      case 'today': return { from: ymd(today), to: ymd(today) };
      case 'yesterday': { const y = addDays(today, -1); return { from: ymd(y), to: ymd(y) }; }
      case 'thismonth': return { from: ymd(new Date(today.getFullYear(), today.getMonth(), 1)), to: ymd(today) };
      case 'lastmonth': return {
        from: ymd(new Date(today.getFullYear(), today.getMonth() - 1, 1)),
        to: ymd(new Date(today.getFullYear(), today.getMonth(), 0))
      };
      case 'thisyear': return { from: ymd(new Date(today.getFullYear(), 0, 1)), to: ymd(today) };
      case 'custom': return { from: state.from || ymd(addDays(today, -29)), to: state.to || ymd(today) };
      default: {
        const days = Math.max(1, parseInt(state.range, 10) || 30);
        return { from: ymd(addDays(today, -(days - 1))), to: ymd(today) };
      }
    }
  }

  function queryParams(extra) {
    const r = computeRange();
    const p = new URLSearchParams({ from: r.from, to: r.to });
    for (const k of ['printer', 'user', 'computer']) if (state[k]) p.set(k, state[k]);
    for (const [k, v] of Object.entries(extra || {})) if (v !== '' && v !== null && v !== undefined) p.set(k, v);
    return p;
  }

  async function api(path, params) {
    const url = 'api/' + path + (params ? '?' + params.toString() : '');
    const res = await fetch(url, { credentials: 'same-origin', cache: 'no-store' });
    if (!res.ok) throw new Error(path + ': HTTP ' + res.status);
    return res.json();
  }

  // ---------- URL hash keeps the view bookmarkable ----------
  function readHash() {
    const p = new URLSearchParams(location.hash.slice(1));
    for (const k of Object.keys(state)) state[k] = p.get(k) || (k === 'range' ? '30' : '');
  }

  function writeHash() {
    const p = new URLSearchParams();
    for (const [k, v] of Object.entries(state)) {
      if (!v) continue;
      if ((k === 'from' || k === 'to') && state.range !== 'custom') continue;
      if (k === 'range' && v === '30') continue;
      p.set(k, v);
    }
    const h = p.toString();
    history.replaceState(null, '', h ? '#' + h : location.pathname + location.search);
  }

  // ---------- loading ----------
  async function loadAll() {
    // A filter or range change during a load must not be lost: run once more when this one ends.
    if (loading) { reloadQueued = true; return; }
    loading = true;
    reloadQueued = false;
    $('refresh').disabled = true;
    try {
      const [s, d] = await Promise.all([api('status'), api('dashboard', queryParams())]);
      status = s;
      dashboard = d;
      renderStatus();
      renderFilters();
      renderKpis();
      renderTrend();
      renderHours();
      renderPrinters();
      renderTop('users');
      renderTop('computers');
      await loadJobs();
    } catch (e) {
      setHealth('bad', 'Cannot reach the Print Monitor service');
      showAlerts([{ kind: 'bad', text: 'Could not load data: ' + e.message }]);
    } finally {
      loading = false;
      $('refresh').disabled = false;
      if (reloadQueued) loadAll();
    }
  }

  async function loadJobs() {
    const params = queryParams({ q: view.jobSearch, limit: view.jobLimit });
    const request = ++jobsRequest;
    const result = await api('jobs', params);
    if (request !== jobsRequest) return; // a newer search has been sent; drop this stale answer
    jobs = result;
    renderJobs();
    const exportParams = queryParams({ q: view.jobSearch });
    $('export').setAttribute('href', 'api/export.csv?' + exportParams.toString());
  }

  // ---------- status / alerts ----------
  function setHealth(kind, text) {
    const h = $('health');
    h.className = 'pill ' + kind;
    h.textContent = text;
  }

  function showAlerts(items) {
    const box = $('alerts');
    box.replaceChildren(...items.map((a) => el('div', { class: 'alert ' + a.kind, role: a.kind === 'bad' ? 'alert' : null }, a.node || a.text)));
  }

  function renderStatus() {
    const s = status;
    $('server').textContent = 'Print server: ' + s.server;
    const alerts = [];
    const stale = !s.lastSuccess || (Date.now() - new Date(s.lastSuccess).getTime()) > Math.max(180, s.pollSeconds * 4) * 1000;

    if (s.collectorError) alerts.push({ kind: 'bad', text: s.collectorError });
    if (s.collectorWarning) alerts.push({ kind: 'warn', text: s.collectorWarning });
    if (s.historyError) alerts.push({ kind: 'warn', text: s.historyError });
    if (s.inventoryError) alerts.push({ kind: 'warn', text: s.inventoryError });
    if (!s.loaded) alerts.push({ kind: 'info', text: 'Loading stored print history… totals will fill in shortly.' });
    if (s.documentNamesHidden) {
      alerts.push({
        kind: 'info',
        node: el('span', null,
          'Document names show as "Print Document" because Windows hides them by default. ',
          'To record names, enable the policy ', el('code', { text: 'Computer Configuration > Administrative Templates > Printers > Allow job name in event logs' }),
          ' on the print server (or install Print Monitor with ', el('code', { text: 'LOGDOCUMENTNAMES=1' }), ').')
      });
    }
    showAlerts(alerts);

    if (s.collectorError || s.eventLogEnabled === false) setHealth('bad', 'Not collecting');
    else if (stale) setHealth('warn', 'Last read ' + relTime(s.lastSuccess));
    else if (s.collecting) setHealth('ok', 'Reading print events…');
    else setHealth('ok', 'Live · read ' + relTime(s.lastSuccess));

    $('footer').textContent =
      'Print Monitor ' + s.version + ' · ' + fmt(s.jobsStored) + ' jobs stored' +
      (s.oldestJob ? ' since ' + fmtDateTime(s.oldestJob) : '') +
      ' · keeps ' + fmt(s.retentionDays) + ' days · checks every ' + s.pollSeconds + ' s' +
      ' · pages ' + (s.pagesIncludeCopies ? 'include copies' : 'exclude copies') +
      (s.signedInAs ? ' · signed in as ' + s.signedInAs : '');
  }

  // ---------- filters ----------
  function setFilter(kind, value) {
    state[kind] = value;
    view.jobLimit = 100;
    writeHash();
    loadAll();
    window.scrollTo({ top: 0, behavior: 'smooth' });
  }

  function renderFilters() {
    const labels = { printer: 'Printer', user: 'User', computer: 'Computer' };
    const chips = [];
    for (const k of Object.keys(labels)) {
      if (!state[k]) continue;
      chips.push(el('span', { class: 'chip' },
        labels[k] + ': ', el('strong', { text: state[k] }),
        el('button', { type: 'button', 'aria-label': 'Remove ' + labels[k].toLowerCase() + ' filter', onclick: () => setFilter(k, '') }, '×')));
    }
    $('filters').replaceChildren(...chips);
  }

  // ---------- KPIs ----------
  function delta(cur, prev) {
    if (!prev) return cur ? 'no prints in the previous period' : '';
    const change = (cur - prev) / prev;
    const arrow = change > 0 ? '▲' : (change < 0 ? '▼' : '');
    return arrow + ' ' + pf.format(Math.abs(change)) + ' vs previous ' + dashboard.range.days + (dashboard.range.days === 1 ? ' day' : ' days');
  }

  function renderKpis() {
    const s = dashboard.summary;
    const known = s.colorPages + s.monoPages;
    const cards = [
      { label: 'Pages printed', value: fmt(s.pages), sub: delta(s.pages, s.previousPages) },
      { label: 'Print jobs', value: fmt(s.jobs), sub: delta(s.jobs, s.previousJobs) },
      { label: 'Active printers', value: fmt(s.activePrinters), sub: s.printersOnServer ? 'of ' + fmt(s.printersOnServer) + ' on the server' : '' },
      { label: 'Users', value: fmt(s.users), sub: fmt(s.computers) + ' computers' },
      { label: 'Pages per job', value: s.jobs ? (s.pages / s.jobs).toFixed(1) : '0', sub: fmtBytes(s.bytes) + ' sent' },
      { label: 'Color pages', value: known ? pf.format(s.colorPages / known) : '—', sub: known ? fmt(s.colorPages) + ' color pages' : 'not reported by these drivers' }
    ];
    $('kpis').replaceChildren(...cards.map((c) => el('div', { class: 'kpi' },
      el('div', { class: 'label', text: c.label }),
      el('div', { class: 'value', text: c.value }),
      el('div', { class: 'sub', text: c.sub || '\u00a0' }))));
  }

  // ---------- charts ----------
  function niceMax(v) {
    if (v <= 0) return 4;
    const exp = Math.pow(10, Math.floor(Math.log10(v)));
    for (const m of [1, 2, 2.5, 5, 10]) if (m * exp >= v) return m * exp;
    return 10 * exp;
  }

  function barChart(container, points, opts) {
    const width = Math.max(320, container.clientWidth || 600);
    const height = opts.height || 240;
    const pad = { l: 48, r: 8, t: 10, b: 26 };
    const innerW = width - pad.l - pad.r;
    const innerH = height - pad.t - pad.b;
    const max = niceMax(Math.max(0, ...points.map((p) => p.value)));
    const root = svg('svg', { viewBox: '0 0 ' + width + ' ' + height, role: 'img', 'aria-label': opts.label });

    for (let i = 0; i <= 4; i++) {
      const v = (max / 4) * i;
      const y = pad.t + innerH - (v / max) * innerH;
      root.append(svg('line', { class: 'grid', x1: pad.l, x2: width - pad.r, y1: y, y2: y }));
      const t = svg('text', { x: pad.l - 6, y: y + 4, 'text-anchor': 'end' });
      t.textContent = v >= 10000 ? nf.format(Math.round(v / 1000)) + 'k' : nf.format(Math.round(v));
      root.append(t);
    }

    const n = points.length || 1;
    const slot = innerW / n;
    const barW = Math.max(1, Math.min(48, slot * 0.72));
    const labelEvery = Math.max(1, Math.ceil(n / Math.max(1, Math.floor(innerW / 64))));
    points.forEach((p, i) => {
      const h = max ? (p.value / max) * innerH : 0;
      const x = pad.l + slot * i + (slot - barW) / 2;
      const rect = svg('rect', { class: 'bar', x: x, y: pad.t + innerH - h, width: barW, height: Math.max(h, p.value > 0 ? 1 : 0), rx: Math.min(3, barW / 3) });
      const title = svg('title', {});
      title.textContent = p.title;
      rect.append(title);
      root.append(rect);
      if (i % labelEvery === 0) {
        const t = svg('text', { x: pad.l + slot * i + slot / 2, y: height - 8, 'text-anchor': 'middle' });
        t.textContent = p.label;
        root.append(t);
      }
    });
    container.replaceChildren(root);
  }

  function renderTrend() {
    const d = dashboard;
    const bucketWord = { day: 'per day', week: 'per week (weeks start Monday)', month: 'per month' }[d.range.bucket];
    $('trendNote').textContent = bucketWord;
    if (!d.summary.jobs) {
      $('trend').replaceChildren(el('div', { class: 'empty', text: 'No print jobs in this range.' }));
      return;
    }
    const points = d.trend.map((t) => ({
      value: t.pages,
      label: shortDate(t.start, d.range.bucket),
      title: (d.range.bucket === 'day' ? parseYmd(t.start).toLocaleDateString(undefined, { weekday: 'short', month: 'short', day: 'numeric' })
        : (d.range.bucket === 'week' ? 'Week of ' + shortDate(t.start, 'day') : shortDate(t.start, 'month'))) +
        ': ' + fmt(t.pages) + ' pages, ' + fmt(t.jobs) + ' jobs'
    }));
    barChart($('trend'), points, { label: 'Pages printed ' + bucketWord, height: 240 });
  }

  function renderHours() {
    const d = dashboard;
    if (!d.summary.jobs) {
      $('hours').replaceChildren(el('div', { class: 'empty', text: 'No data.' }));
      return;
    }
    const points = d.hours.map((v, h) => ({
      value: v,
      label: h % 6 === 0 ? (h === 0 ? '12a' : (h < 12 ? h + 'a' : (h === 12 ? '12p' : (h - 12) + 'p'))) : '',
      title: String(h).padStart(2, '0') + ':00–' + String(h).padStart(2, '0') + ':59: ' + fmt(v) + ' pages'
    }));
    barChart($('hours'), points, { label: 'Pages by hour of day', height: 240 });
  }

  // ---------- printers ----------
  function renderPrinters() {
    const d = dashboard;
    const total = d.summary.pages || 0;
    const q = view.printerSearch.toLowerCase();
    let rows = d.printers.filter((p) => (view.showIdle || p.jobs > 0) &&
      (!q || [p.name, p.share, p.location, p.comment, p.port, p.driver].some((v) => v && v.toLowerCase().includes(q))));

    const { key, dir } = view.printerSort;
    rows = rows.slice().sort((a, b) => {
      let av = a[key], bv = b[key];
      if (key === 'name' || key === 'status') {
        av = (av || '').toLowerCase(); bv = (bv || '').toLowerCase();
        return av < bv ? -dir : av > bv ? dir : 0;
      }
      if (key === 'lastPrint') { av = av ? Date.parse(av) : 0; bv = bv ? Date.parse(bv) : 0; }
      return ((av || 0) - (bv || 0)) * dir || a.name.localeCompare(b.name);
    });

    document.querySelectorAll('#printers th[data-key]').forEach((th) => {
      th.setAttribute('aria-sort', th.dataset.key === key ? (dir > 0 ? 'ascending' : 'descending') : 'none');
    });

    const body = rows.map((p) => {
      const share = total ? p.pages / total : 0;
      const sub = [p.location, p.share && p.share !== p.name ? '\\\\' + status.server + '\\' + p.share : '', p.comment].filter(Boolean).join(' · ');
      let statusCell;
      if (!p.onServer) statusCell = el('span', { class: 'status', title: 'This printer is no longer on the print server (removed or renamed).', text: 'Removed' });
      else statusCell = el('span', { class: 'status ' + (p.problem ? 'bad' : (p.status === 'Unknown' ? '' : 'ok')), text: p.status || 'Unknown' });
      return el('tr', { class: p.jobs ? null : 'idle' },
        el('td', null,
          el('button', { type: 'button', class: 'link', title: 'Show only this printer', onclick: () => setFilter('printer', p.name), text: p.name }),
          sub ? el('span', { class: 'sub-line', text: sub }) : null),
        el('td', null, statusCell),
        el('td', { class: 'num', text: fmt(p.pages) }),
        el('td', null, el('div', { class: 'share' },
          el('div', { class: 'track' }, el('div', { class: 'fill', style: 'width:' + (share * 100).toFixed(1) + '%' })),
          el('span', { class: 'pct', text: share ? pf.format(share) : '' }))),
        el('td', { class: 'num', text: fmt(p.jobs) }),
        el('td', { class: 'num', text: fmt(p.users) }),
        el('td', { class: 'num', text: p.colorPages ? fmt(p.colorPages) : '—' }),
        el('td', { class: 'num', text: p.onServer ? fmt(p.queued) : '—' }),
        el('td', { title: p.lastPrint ? fmtDateTime(p.lastPrint) : null, text: p.lastPrint ? relTime(p.lastPrint) : 'No prints in range' }));
    });
    if (!body.length) body.push(el('tr', null, el('td', { colspan: 9, class: 'empty', text: 'No printers match.' })));
    $('printers').tBodies[0].replaceChildren(...body);

    const idle = d.printers.filter((p) => p.onServer && p.jobs === 0).length;
    $('printersNote').textContent = rows.length + ' of ' + d.printers.length + ' printers shown' +
      (idle ? ' · ' + idle + ' on the server printed nothing in this range' : '') +
      '. Status comes from the print spooler and may not reflect the device itself.';
  }

  // ---------- users / computers ----------
  function renderTop(kind) {
    const block = dashboard[kind];
    const limit = view.showAll[kind] ? block.items.length : 15;
    const items = block.items.slice(0, limit);
    const filterKind = kind === 'users' ? 'user' : 'computer';
    const body = items.map((u) => el('tr', null,
      el('td', null, el('button', { type: 'button', class: 'link', title: 'Show only this ' + filterKind, onclick: () => setFilter(filterKind, u.name), text: u.name || '(unknown)' })),
      el('td', { class: 'num', text: fmt(u.pages) }),
      el('td', { class: 'num', text: fmt(u.jobs) }),
      el('td', { class: 'num', text: fmt(kind === 'users' ? u.printers : u.users) }),
      el('td', { title: fmtDateTime(u.lastPrint), text: relTime(u.lastPrint) })));
    if (!body.length) body.push(el('tr', null, el('td', { colspan: 5, class: 'empty', text: 'No print jobs in this range.' })));
    $(kind).tBodies[0].replaceChildren(...body);

    $(kind + 'Note').textContent = block.total > 0 ? fmt(block.total) + ' total' + (block.total > block.items.length ? ' (top ' + block.items.length + ' listed)' : '') : '';
    const more = document.querySelector('[data-more="' + kind + '"]');
    more.hidden = block.items.length <= 15;
    more.textContent = view.showAll[kind] ? 'Show top 15' : 'Show all ' + block.items.length;
  }

  // ---------- jobs ----------
  function renderJobs() {
    const body = jobs.items.map((j) => el('tr', null,
      el('td', { title: new Date(j.time).toLocaleString(), text: fmtDateTime(j.time) }),
      el('td', null, el('button', { type: 'button', class: 'link', onclick: () => setFilter('printer', j.printer), text: j.printer })),
      el('td', null, el('button', { type: 'button', class: 'link', onclick: () => setFilter('user', j.user), text: j.user || '(unknown)' })),
      el('td', null, j.computer ? el('button', { type: 'button', class: 'link', onclick: () => setFilter('computer', j.computer), text: j.computer }) : '—'),
      el('td', { class: 'doc', text: j.document }),
      el('td', { class: 'num', title: j.copies > 1 ? j.pages + ' pages × ' + j.copies + ' copies' : null, text: fmt(j.totalPages) + (j.copies > 1 ? ' (' + j.copies + '×)' : '') }),
      el('td', { text: j.color === 1 ? 'Color' : (j.color === 0 ? 'Mono' : '—') }),
      el('td', { class: 'num', text: fmtBytes(j.bytes) })));
    if (!body.length) body.push(el('tr', null, el('td', { colspan: 8, class: 'empty', text: view.jobSearch ? 'No jobs match your search.' : 'No print jobs in this range.' })));
    $('jobs').tBodies[0].replaceChildren(...body);
    $('jobsNote').textContent = jobs.total ? 'Showing ' + fmt(jobs.items.length) + ' of ' + fmt(jobs.total) + ' jobs, newest first' : '';
    // The server returns at most 5000 jobs; past that, use Export CSV.
    $('moreJobs').hidden = jobs.items.length >= jobs.total || view.jobLimit >= 5000;
  }

  // ---------- wiring ----------
  function syncRangeControls() {
    $('range').value = state.range;
    const custom = state.range === 'custom';
    $('customRange').hidden = !custom;
    if (custom) {
      const r = computeRange();
      $('from').value = r.from;
      $('to').value = r.to;
    }
  }

  function init() {
    readHash();
    if (![...$('range').options].some((o) => o.value === state.range)) state.range = '30';
    syncRangeControls();

    $('range').addEventListener('change', () => {
      state.range = $('range').value;
      if (state.range === 'custom') {
        const r = computeRange();
        state.from = r.from;
        state.to = r.to;
      }
      syncRangeControls();
      writeHash();
      loadAll();
    });
    for (const id of ['from', 'to']) {
      $(id).addEventListener('change', () => {
        if (!$(id).value) return;
        state[id] = $(id).value;
        writeHash();
        loadAll();
      });
    }
    $('refresh').addEventListener('click', loadAll);

    document.querySelectorAll('#printers th[data-key]').forEach((th) => {
      const label = th.textContent;
      const btn = el('button', { type: 'button', text: label });
      btn.addEventListener('click', () => {
        const key = th.dataset.key;
        const textKey = key === 'name' || key === 'status';
        if (view.printerSort.key === key) view.printerSort.dir *= -1;
        else view.printerSort = { key: key, dir: textKey ? 1 : -1 };
        renderPrinters();
      });
      th.replaceChildren(btn);
    });
    $('showIdle').addEventListener('change', () => { view.showIdle = $('showIdle').checked; renderPrinters(); });
    $('printerSearch').addEventListener('input', () => { view.printerSearch = $('printerSearch').value.trim(); renderPrinters(); });

    document.querySelectorAll('[data-more]').forEach((b) => b.addEventListener('click', () => {
      const kind = b.dataset.more;
      view.showAll[kind] = !view.showAll[kind];
      renderTop(kind);
    }));

    $('jobSearch').addEventListener('input', () => {
      clearTimeout(jobTimer);
      jobTimer = setTimeout(() => {
        view.jobSearch = $('jobSearch').value.trim();
        view.jobLimit = 100;
        loadJobs().catch((e) => showAlerts([{ kind: 'bad', text: 'Could not load jobs: ' + e.message }]));
      }, 300);
    });
    $('moreJobs').addEventListener('click', () => {
      view.jobLimit = Math.min(5000, view.jobLimit + 200);
      loadJobs().catch((e) => showAlerts([{ kind: 'bad', text: 'Could not load jobs: ' + e.message }]));
    });

    window.addEventListener('hashchange', () => { readHash(); syncRangeControls(); loadAll(); });
    let resizeTimer = 0;
    window.addEventListener('resize', () => {
      clearTimeout(resizeTimer);
      resizeTimer = setTimeout(() => { if (dashboard) { renderTrend(); renderHours(); } }, 150);
    });
    setInterval(() => { if (!document.hidden) loadAll(); }, 60000);

    loadAll();
  }

  init();
})();
