// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// osctl's web interface (read-only for now). No framework and no build step: the DOM is made with h(), never from
// HTML strings, so text from logs and configuration cannot become markup.

const main = document.getElementById("main");
let session = null;
let cleanup = [];          // things to stop when the page changes (live log follow)

// ---------------------------------------------------------------- helpers

function h(tag, props, ...children) {
  const svg = ["svg", "rect", "text", "line", "g", "title"].includes(tag);
  const el = svg ? document.createElementNS("http://www.w3.org/2000/svg", tag) : document.createElement(tag);
  for (const [k, v] of Object.entries(props || {})) {
    if (v === null || v === undefined || v === false) continue;
    if (k.startsWith("on")) el.addEventListener(k.slice(2), v);
    else if (k === "class") el.setAttribute("class", v);
    else if (k === "style") for (const [p, val] of Object.entries(v)) el.style.setProperty(p, val);
    else if (k in el && !svg) el[k] = v;
    else el.setAttribute(k, v === true ? "" : v);
  }
  add(el, children);
  return el;
}

function add(el, children) {
  for (const c of children.flat(Infinity)) {
    if (c === null || c === undefined || c === false) continue;
    el.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
}

function fill(el, ...children) {
  el.replaceChildren();
  add(el, children);
}

const show = (...children) => fill(main, ...children);

class ApiError extends Error {
  constructor(status, message) { super(message); this.status = status; }
}

async function api(path, options = {}) {
  const res = await fetch("api" + path, {
    credentials: "same-origin",
    ...options,
    headers: { "X-Osctl": "1", ...(options.body ? { "Content-Type": "application/json" } : {}), ...(options.headers || {}) },
  });
  if (res.status === 401 && path !== "/login") {
    session = null;
    renderLogin();
    throw new ApiError(401, "Not logged in");
  }
  if (res.status === 204) return null;
  const text = await res.text();
  let body = null;
  try { body = text ? JSON.parse(text) : null; } catch { body = { error: text }; }
  if (!res.ok) throw new ApiError(res.status, body?.error || res.statusText);
  return body;
}

const errorBox = e => h("div", { class: "error" }, e.message || String(e));

function table(columns, rows, empty = "None.") {
  if (!rows.length) return h("p", { class: "muted" }, empty);
  return h("div", { class: "table-wrap" }, h("table", {},
    h("thead", {}, h("tr", {}, columns.map(c => h("th", {}, c[0])))),
    h("tbody", {}, rows.map(r => h("tr", {}, columns.map(c => {
      const v = c[1](r);
      return h("td", { class: c[2] || null }, v === null || v === undefined || v === "" ? "–" : v);
    }))))));
}

function kv(pairs) {
  return h("dl", { class: "kv" }, pairs.filter(p => p).map(([k, v]) =>
    [h("dt", {}, k), h("dd", {}, v === null || v === undefined || v === "" ? "–" : v)]));
}

const link = (href, text) => h("a", { href }, text);
const badge = state => h("span", { class: `badge s-${String(state).toLowerCase()}` }, state);
const enc = encodeURIComponent;
const bytes = n => n < 1024 ? `${n} B` : n < 1048576 ? `${(n / 1024).toFixed(1)} KB` : n < 1073741824 ? `${(n / 1048576).toFixed(1)} MB` : `${(n / 1073741824).toFixed(2)} GB`;
const when = t => t ? new Date(t).toLocaleString() : "–";
// Paths as people know them: a build's bin/…, and /etc/osctl/… even under a test root.
function shortPath(p) {
  if (!p) return p;
  const bin = p.match(/\/builds\/[^/]+\/(?:current|releases\/[^/]+)\/bin\/(.*)$/);
  if (bin) return "bin/" + bin[1];
  const etc = p.indexOf("/etc/osctl/");
  if (etc > 0) return p.slice(etc);
  return p.length > 70 ? "…" + p.slice(-68) : p;
}

function tabs(items, active) {
  return h("div", { class: "tabs" }, items.map(([href, text]) =>
    h("a", { href, class: href === active ? "active" : null }, text)));
}

// ---------------------------------------------------------------- login

function renderLogin(message) {
  document.getElementById("top").hidden = true;
  const user = h("input", { name: "user", placeholder: "User", value: "admin", autocomplete: "username" });
  const password = h("input", { name: "password", type: "password", placeholder: "Password", autocomplete: "current-password", required: true });
  const status = h("div");
  const form = h("form", {
    onsubmit: async e => {
      e.preventDefault();
      status.replaceChildren();
      try {
        await api("/login", { method: "POST", body: JSON.stringify({ user: user.value, password: password.value }) });
        await start();
      } catch (err) {
        fill(status, errorBox(err));
        password.select();
      }
    },
  }, h("h1", {}, "osctl"), user, password, h("button", { type: "submit" }, "Log in"), status);
  show(h("div", { class: "login card" }, form,
    message ? h("p", { class: "muted" }, message) : null,
    session && !session.usersExist ? h("p", { class: "notice" }, "Nobody can log in yet: run ", h("code", {}, "sudo osctl web set-password"), " on the server.") : null));
  password.focus();
}

// ---------------------------------------------------------------- pages

const pages = [
  [/^\/?$/, dashboard],
  [/^\/instances$/, instances],
  [/^\/instances\/([^/]+)(?:\/(\w+))?$/, instance],
  [/^\/regions$/, regions],
  [/^\/regions\/([^/]+)\/([^/]+)$/, region],
  [/^\/map$/, gridMap],
  [/^\/grids$/, grids],
  [/^\/builds$/, builds],
  [/^\/builds\/([^/]+)$/, build],
  [/^\/addons$/, addons],
  [/^\/addons\/([^/]+)$/, addon],
  [/^\/configsets$/, configsets],
  [/^\/configsets\/([^/]+)$/, configset],
  [/^\/backups$/, backups],
  [/^\/schedules$/, schedules],
  [/^\/visitors$/, visitors],
  [/^\/doctor$/, doctor],
];

async function route() {
  for (const stop of cleanup) stop();
  cleanup = [];
  if (!session) return;
  const path = decodeURI(location.hash.slice(1) || "/").split("?")[0];
  for (const a of document.querySelectorAll("#nav a")) {
    const target = a.getAttribute("href").slice(1);
    a.classList.toggle("active", target === "/" ? path === "/" : path.startsWith(target));
  }
  document.getElementById("nav").classList.remove("open");
  const found = pages.find(([re]) => re.test(path));
  if (!found) return show(h("h1", {}, "Not found"), h("p", {}, link("#/", "Back to the dashboard")));
  const args = path.match(found[0]).slice(1).map(a => a && decodeURIComponent(a));
  try {
    await found[1](...args);
  } catch (e) {
    if (e.status !== 401) show(errorBox(e));
  }
}

async function dashboard() {
  const [status, list, buildList, checks, gridList] = await Promise.all([
    api("/status"), api("/instances"), api("/builds"), api("/doctor"), api("/grids")]);
  const states = Object.fromEntries(status.map(s => [s.name, s]));
  const running = status.filter(s => s.state === "running").length;
  const problems = checks.filter(c => c.status !== "ok");
  const regionCount = list.reduce((n, i) => n + (i.regions?.length || 0), 0);
  show(
    h("h1", {}, "Dashboard"),
    h("div", { class: "grid" },
      h("div", { class: "card" }, h("div", { class: "stat" }, `${running} / ${list.length}`), h("div", { class: "muted" }, "instances running")),
      h("div", { class: "card" }, h("div", { class: "stat" }, regionCount), h("div", { class: "muted" }, link("#/regions", "regions"), " in ", link("#/map", "the map"))),
      h("div", { class: "card" }, h("div", { class: "stat" }, buildList.length), h("div", { class: "muted" }, link("#/builds", "builds"))),
      h("div", { class: "card" }, h("div", { class: "stat" }, gridList.length), h("div", { class: "muted" }, link("#/grids", "grids of your own")))),
    h("h2", {}, "Instances"),
    instanceTable(list, states),
    h("h2", {}, "Builds"),
    buildTable(buildList),
    h("h2", {}, "Doctor"),
    problems.length
      ? table([["Check", c => c.name], ["Status", c => badge(c.status)], ["Detail", c => c.detail], ["What to do", c => c.hint ? h("code", {}, c.hint) : null]], problems)
      : h("p", {}, badge("ok"), " Every check passed. ", link("#/doctor", "Details")));
}

function instanceTable(list, states) {
  return table([
    ["Instance", i => link(`#/instances/${enc(i.name)}`, i.name)],
    ["State", i => states[i.name] ? badge(states[i.name].state) : "–"],
    ["Kind", i => i.kind],
    ["Build", i => link(`#/builds/${enc(i.build)}`, i.build)],
    ["Config set", i => i.configSet],
    ["Regions", i => (i.regions || []).map(r => r.name).join(", ")],
    ["Port", i => i.port, "num"],
    ["Since", i => states[i.name]?.since ? when(states[i.name].since) : null],
  ], list, "No instances yet: 'osctl instance add' makes one.");
}

async function instances() {
  const [status, list] = await Promise.all([api("/status"), api("/instances")]);
  show(h("h1", {}, "Instances"), instanceTable(list, Object.fromEntries(status.map(s => [s.name, s]))));
}

async function instance(name, tab = "overview") {
  const base = `#/instances/${enc(name)}`;
  const header = [
    h("h1", {}, name),
    tabs([[base, "Overview"], [`${base}/config`, "Configuration"], [`${base}/logs`, "Logs"], [`${base}/backups`, "Backups"]],
      tab === "overview" ? base : `${base}/${tab}`),
  ];
  if (tab === "config") return configExplorer(name, header);
  if (tab === "logs") return logs(name, header);
  if (tab === "backups") {
    const list = await api(`/backups?instance=${enc(name)}`);
    return show(header, backupTable(list));
  }
  const [info, status] = await Promise.all([api(`/instances/${enc(name)}`), api("/status")]);
  const s = status.find(x => x.name === name) || {};
  show(header,
    h("div", { class: "grid" },
      h("div", { class: "card" }, h("h2", {}, "Instance"), kv([
        ["State", s.state ? badge(s.state) : null],
        ["Detail", s.detail],
        ["Since", s.since ? when(s.since) : null],
        ["Starts at boot", s.startsAtBoot ? "yes" : "no"],
        ["Restarts", s.restarts],
        ["Release", s.release],
        ["Kind", info.kind],
        ["Build", link(`#/builds/${enc(info.build)}`, info.build)],
        ["Config set", link(`#/configsets/${enc(info.configSet)}`, info.configSet)],
        ["Database", info.database],
        ["Estate", info.estate],
        ["Estate owner", info.estateOwner],
        ["Port", info.port],
      ])),
      info.grid ? h("div", { class: "card" }, h("h2", {}, "Grid"), kv(Object.entries(info.grid))) : null),
    info.regions ? [h("h2", {}, "Regions"), regionTable(info.regions.map(r => ({ ...r, instance: name })))] : null);
}

function regionTable(list) {
  return table([
    ["Region", r => link(`#/regions/${enc(r.instance)}/${enc(r.name)}`, r.name)],
    ["Instance", r => link(`#/instances/${enc(r.instance)}`, r.instance)],
    ["Location", r => `${r.x}, ${r.y}`],
    ["Size", r => `${r.size} m`],
    ["Port", r => r.port, "num"],
    ["Grid", r => r.grid],
    ["UUID", r => h("span", { class: "mono" }, r.uuid)],
  ], list, "No regions yet.");
}

async function regions() {
  show(h("h1", {}, "Regions"), h("p", {}, link("#/map", "Show them on the map")), regionTable(await api("/regions")));
}

async function region(instanceName, name) {
  const settings = await api(`/regions/${enc(name)}?instance=${enc(instanceName)}`);
  const rows = Array.isArray(settings) ? settings
    : Object.entries(settings.settings || settings).map(([key, value]) => (typeof value === "object" && value !== null ? { key, ...value } : { key, value }));
  show(h("h1", {}, name), h("p", {}, "In ", link(`#/instances/${enc(instanceName)}`, instanceName)),
    table([["Setting", r => r.key ?? r.name], ["Value", r => String(r.value ?? "")], ["From", r => r.origin ? h("span", { class: "from" }, r.origin) : null]], rows));
}

// The grid map: every region on its grid, one cell per 256 m, coloured by instance; overlapping regions outlined.
async function gridMap() {
  const list = await api("/regions");
  if (!list.length) return show(h("h1", {}, "Map"), h("p", { class: "muted" }, "No regions yet."));
  const byGrid = {};
  for (const r of list) (byGrid[r.grid] ||= []).push(r);
  const select = h("select", { onchange: () => draw() }, Object.keys(byGrid).sort().map(g => h("option", { value: g }, g)));
  const holder = h("div");
  const palette = ["#4c78a8", "#f58518", "#54a24b", "#e45756", "#72b7b2", "#b279a2", "#ff9da6", "#9d755d", "#eeca3b", "#bab0ac"];
  function draw() {
    const grid = byGrid[select.value];
    const cells = r => Math.max(1, Math.round(r.size / 256));
    const minX = Math.min(...grid.map(r => r.x)) - 1, minY = Math.min(...grid.map(r => r.y)) - 1;
    const maxX = Math.max(...grid.map(r => r.x + cells(r))) + 1, maxY = Math.max(...grid.map(r => r.y + cells(r))) + 1;
    const w = maxX - minX, ht = maxY - minY;
    const px = Math.max(24, Math.min(96, Math.floor(900 / Math.max(w, ht))));
    const instancesSeen = [...new Set(grid.map(r => r.instance))];
    const colour = i => palette[instancesSeen.indexOf(i) % palette.length];
    const overlaps = new Set();
    for (const a of grid) for (const b of grid) {
      if (a === b) continue;
      if (a.x < b.x + cells(b) && b.x < a.x + cells(a) && a.y < b.y + cells(b) && b.y < a.y + cells(a)) overlaps.add(a);
    }
    const svg = h("svg", { class: "map", width: w * px, height: ht * px, viewBox: `0 0 ${w * px} ${ht * px}` });
    for (let i = 0; i <= w; i++) svg.append(h("line", { class: "cell", x1: i * px, y1: 0, x2: i * px, y2: ht * px }));
    for (let j = 0; j <= ht; j++) svg.append(h("line", { class: "cell", x1: 0, y1: j * px, x2: w * px, y2: j * px }));
    for (const r of grid) {
      // Grid y grows northwards; the screen's downwards.
      const x = (r.x - minX) * px, y = (maxY - r.y - cells(r)) * px, size = cells(r) * px;
      const rect = h("rect", {
        class: overlaps.has(r) ? "region overlap" : "region", x, y, width: size, height: size, fill: colour(r.instance), "fill-opacity": .75,
      }, h("title", {}, `${r.name} (${r.instance})\n${r.x}, ${r.y}  ${r.size} m${overlaps.has(r) ? "\nOVERLAPS another region" : ""}`));
      rect.addEventListener("click", () => { location.hash = `#/regions/${enc(r.instance)}/${enc(r.name)}`; });
      svg.append(rect, h("text", { x: x + 4, y: y + 14 }, r.name), h("text", { x: x + 4, y: y + 28 }, `${r.x},${r.y}`));
    }
    fill(holder,
      h("div", { class: "legend" }, instancesSeen.map(i => h("span", { style: { "--c": colour(i) } }, i))),
      overlaps.size ? h("p", { class: "error" }, `Overlapping regions: ${[...overlaps].map(r => r.name).join(", ")}`) : null,
      h("div", { class: "map-wrap" }, svg));
  }
  show(h("h1", {}, "Map"), h("div", { class: "toolbar" }, h("label", {}, "Grid ", select),
    h("span", { class: "muted" }, "One square is 256 m. Click a region for its settings.")), holder);
  draw();
}

async function grids() {
  const list = await api("/grids");
  show(h("h1", {}, "Grids"), table([
    ["Grid", g => link(`#/instances/${enc(g.name)}`, g.name)],
    ["Name", g => g.gridName], ["Nick", g => g.nick], ["Login URI", g => h("code", {}, g.loginUri)],
    ["Ports", g => `${g.publicPort} / ${g.privatePort}`], ["Default region", g => g.defaultRegion],
    ["Simulators", g => g.simulators.map((s, i) => [i ? ", " : "", link(`#/instances/${enc(s)}`, s)])],
  ], list, "No grids of your own: 'osctl grid add' makes one."));
}

function buildTable(list) {
  return table([
    ["Build", b => link(`#/builds/${enc(b.name)}`, b.name)],
    ["Ref", b => b.ref],
    [".NET", b => b.currentTfm || (b.dotnet ? `(${b.dotnet})` : null)],
    ["Current release", b => b.current],
    ["Commit", b => b.commit ? h("span", { class: "mono" }, b.commit) : null],
    ["Add-ons", b => b.addons.map(a => a.name).join(", ")],
    ["Releases", b => b.releases.length, "num"],
  ], list, "No builds yet: 'osctl build add' defines one.");
}

async function builds() {
  show(h("h1", {}, "Builds"), buildTable(await api("/builds")));
}

async function build(name) {
  const b = await api(`/builds/${enc(name)}`);
  show(h("h1", {}, b.name),
    h("div", { class: "card" }, kv([
      ["Repository", h("code", {}, b.repository)], ["Ref", b.ref],
      [".NET", b.dotnet ?? (b.prebuild !== "sh runprebuild.sh" ? "whatever its Prebuild builds for" : "OpenSim's default")],
      b.prebuild !== "sh runprebuild.sh" ? ["Prebuild", h("code", {}, b.prebuild)] : null,
      ["Patches", b.patches], ["Keeps", `${b.keepReleases} releases`],
    ])),
    h("h2", {}, "Add-ons"),
    table([["Add-on", a => link(`#/addons/${enc(a.name)}`, a.name)], ["Repository", a => h("code", {}, a.repository)], ["Ref", a => a.ref], ["Patches", a => a.patches]], b.addons),
    h("h2", {}, "Releases"),
    table([
      ["", r => r.current ? badge("current") : null], ["Release", r => r.name], [".NET", r => r.tfm],
      ["Commit", r => r.commit ? h("span", { class: "mono" }, r.commit.slice(0, 10)) : null], ["Subject", r => r.subject], ["Built", r => when(r.created)],
    ], b.releases, "None yet: 'osctl build update' builds one."));
}

async function addons() {
  const list = await api("/addons");
  show(h("h1", {}, "Add-on catalog"), table([
    ["Add-on", a => link(`#/addons/${enc(a.name)}`, a.name)], ["Source", a => a.source], ["Description", a => a.description],
    ["Scope", a => a.scope], ["Repository", a => h("code", {}, a.repository)],
  ], list));
}

async function addon(name) {
  const a = await api(`/addons/${enc(name)}`);
  show(h("h1", {}, a.name), h("div", { class: "card" }, kv([
    ["Description", a.description], ["Repository", h("code", {}, a.repository)], ["Ref", a.ref], ["Patches", a.patches],
    ["Homepage", a.homepage ? h("a", { href: a.homepage, rel: "noopener noreferrer", target: "_blank" }, a.homepage) : null],
    ["Settings go", a.scope], ["Needs", (a.required || []).join(", ")], ["Per-region keys", (a.regionKeys || []).join(", ")],
    ["Example file", a.example ? h("code", {}, a.example) : null], ["In the catalog", a.source],
    a.addedBy ? ["Added by", `${a.addedBy}, ${when(a.added)}`] : null,
  ])));
}

async function configsets() {
  const list = await api("/configsets");
  show(h("h1", {}, "Config sets"), table([
    ["Config set", c => link(`#/configsets/${enc(c.name)}`, c.name)], ["Mode", c => c.mode], ["Grid", c => c.grid ?? "(own)"],
    ["Fetched", c => c.fetched ? "yes" : "no"], ["Description", c => c.description],
  ], list));
}

async function configset(name) {
  const c = await api(`/configsets/${enc(name)}`);
  show(h("h1", {}, c.name), h("p", {}, c.description),
    h("div", { class: "card" }, kv([["Mode", c.mode], ["Grid", c.grid ?? "each instance is its own"], ["Loads", c.load.join(", ")], ["Definition", h("code", {}, c.file)]])),
    h("h2", {}, "Files"),
    table([["File", f => f.path], ["From", f => f.kind], ["Source", f => h("code", {}, f.source)], ["Downloaded", f => f.kind === "url" ? (f.fetched ? "yes" : "not yet") : null]], c.files),
    h("h2", {}, "Settings it changes"),
    table([["File", e => e.file], ["Section", e => e.section], ["Key", e => e.key], ["Value", e => e.value]], c.edits));
}

function backupTable(list) {
  return table([
    ["Instance", b => link(`#/instances/${enc(b.instance)}`, b.instance)], ["Backup", b => b.name],
    ["Complete", b => b.complete ? "yes" : badge("failed")], ["Size", b => bytes(b.bytes), "num"],
    ["Contents", b => b.items.map(i => i.error ? h("div", { class: "warn" }, `${i.what}: ${i.error}`) : h("div", {}, i.what))],
    ["Directory", b => h("span", { class: "from" }, b.dir)],
  ], list, "No backups yet.");
}

async function backups() {
  show(h("h1", {}, "Backups"), backupTable(await api("/backups")));
}

async function schedules() {
  const list = await api("/schedules");
  show(h("h1", {}, "Schedules"), table([
    ["Instance", s => link(`#/instances/${enc(s.instance)}`, s.instance)], ["Job", s => s.job], ["When", s => s.when],
    ["Detail", s => s.detail], ["Next", s => s.next ? when(s.next) : null], ["Timer", s => h("code", {}, s.timer)],
  ], list, "Nothing is scheduled."));
}

async function visitors() {
  const since = h("select", { onchange: () => load() },
    [["1d", "Last day"], ["7d", "Last week"], ["30d", "Last 30 days"], ["", "All"]].map(([v, t]) => h("option", { value: v, selected: v === "7d" }, t)));
  const holder = h("div");
  async function load() {
    fill(holder, h("p", { class: "muted" }, "Reading the logs…"));
    try {
      const list = await api(`/visitors${since.value ? `?since=${enc(since.value)}` : ""}`);
      fill(holder, h("p", { class: "muted" }, `${list.length} arrivals, ${new Set(list.map(v => v.name)).size} people.`),
        table([["Time", v => when(v.time)], ["Who", v => v.name], ["How", v => v.how], ["Region", v => v.region],
          ["Instance", v => link(`#/instances/${enc(v.instance)}`, v.instance)], ["IP", v => v.ip]], list.slice().reverse(), "Nobody came."));
    } catch (e) { fill(holder, errorBox(e)); }
  }
  show(h("h1", {}, "Visitors"), h("div", { class: "toolbar" }, since), holder);
  load();
}

async function doctor() {
  const checks = await api("/doctor");
  show(h("h1", {}, "Doctor"), h("p", { class: "muted" }, "What 'osctl doctor' finds on this machine, as the web service's user."),
    table([["Check", c => c.name], ["Status", c => badge(c.status)], ["Detail", c => c.detail], ["What to do", c => c.hint ? h("code", {}, c.hint) : null]], checks));
}

// The configuration explorer: what the instance would start with, where each value comes from, and what changed
// since the last start.
async function configExplorer(name, header) {
  const regionsToo = location.hash.endsWith("?regions");
  const [config, diff] = await Promise.all([
    api(`/config/${enc(name)}${regionsToo ? "?regions=1" : ""}`),
    regionsToo ? Promise.resolve(null) : api(`/config/${enc(name)}/diff`).catch(e => ({ error: e.message })),
  ]);
  const filter = h("input", { type: "search", placeholder: "Filter: section, key or value", oninput: () => render(), size: 32 });
  const onlyChanged = h("input", { type: "checkbox", onchange: () => render() });
  const holder = h("div");
  const from = f => !f ? null : f.file === "osctl"
    ? h("span", { class: "from layer-osctl" }, "set by osctl")
    : h("span", { class: "from", title: f.file }, `${shortPath(f.file)}${f.line ? `:${f.line}` : ""}`);
  function render() {
    const q = filter.value.toLowerCase();
    const sections = config.sections.map(s => ({
      ...s,
      entries: s.entries.filter(e => (!q || s.name.toLowerCase().includes(q) || e.key.toLowerCase().includes(q) || e.value.toLowerCase().includes(q))
        && (!onlyChanged.checked || e.overridden.length)),
    })).filter(s => s.entries.length);
    fill(holder, sections.length ? sections.map(s => [
      h("h2", {}, `[${s.name}]`),
      table([
        ["Key", e => h("span", { class: "mono" }, e.key)],
        ["Value", e => h("span", { class: "mono" }, e.value)],
        ["From", e => [from(e.from), e.overridden.length ? h("details", {}, h("summary", {}, `also set in ${e.overridden.length} earlier file${e.overridden.length > 1 ? "s" : ""}`),
          e.overridden.map(o => h("div", {}, from(o), " = ", h("span", { class: "mono" }, o.value)))) : null]],
      ], s.entries),
    ]) : h("p", { class: "muted" }, "Nothing matches."));
  }
  show(header,
    config.warnings.map(w => h("div", { class: "notice" }, w)),
    diff ? h("div", { class: "card" }, h("h2", {}, "Since the last start"),
      diff.error ? h("p", { class: "muted" }, diff.error)
        : !diff.written ? h("p", { class: "muted" }, "Not started yet: nothing has been written.")
          : !diff.changes.length ? h("p", {}, "No differences: the configuration is what it started with.")
            : table([["Section", c => c.section], ["Key", c => c.key], ["At the last start", c => c.before], ["Now", c => c.after]], diff.changes)) : null,
    h("div", { class: "toolbar" }, filter,
      regionsToo ? null : h("label", {}, onlyChanged, "Only values set in more than one file"),
      h("a", { href: regionsToo ? `#/instances/${enc(name)}/config` : `#/instances/${enc(name)}/config?regions` }, regionsToo ? "Show OpenSim.ini" : "Show Regions.ini")),
    h("p", { class: "muted" }, `${config.file}, made from: ${config.layers.join(" → ")}`),
    holder);
  render();
}

async function logs(name, header) {
  const file = h("select", { onchange: () => load() },
    [["opensim", "OpenSim.log"], ["console", "Console transcript"], ["runner", "Runner log (direct mode)"]].map(([v, t]) => h("option", { value: v }, t)));
  const lines = h("select", { onchange: () => load() }, [100, 200, 500, 1000, 5000].map(n => h("option", { value: n, selected: n === 500 }, `${n} lines`)));
  const search = h("input", { type: "search", placeholder: "Search the whole log", size: 28, onkeydown: e => { if (e.key === "Enter") load(); } });
  const follow = h("input", { type: "checkbox", onchange: () => load() });
  const info = h("span", { class: "muted" });
  const pre = h("pre", { class: "log" });
  let source = null;
  const stop = () => { if (source) { source.close(); source = null; } };
  cleanup.push(stop);
  const line = (text, number) => {
    const cls = /\bERROR\b|\bFATAL\b|Exception/.test(text) ? "lvl-error" : /\bWARN\b/.test(text) ? "lvl-warn" : null;
    return h("span", { class: cls }, number ? h("span", { class: "n" }, `${number}  `) : null, text, "\n");
  };
  async function load() {
    stop();
    pre.replaceChildren();
    info.textContent = "Loading…";
    const q = search.value.trim();
    follow.disabled = !!q;
    try {
      const view = await api(`/logs/${enc(name)}?file=${file.value}&lines=${lines.value}${q ? `&q=${enc(q)}` : ""}`);
      if (!view.exists) { info.textContent = `${view.file} does not exist yet.`; return; }
      pre.append(...view.lines.map(l => line(l.text, l.number)));
      info.textContent = `${view.file}, ${bytes(view.size)}${q ? `: ${view.lines.length} matching lines${view.truncated ? " (the last ones)" : ""}` : view.truncated ? ", the end" : ""}`;
      pre.scrollTop = pre.scrollHeight;
      if (follow.checked && !q) {
        source = new EventSource(`api/logs/${enc(name)}/follow?file=${file.value}&from=${view.position}`);
        source.onmessage = e => {
          const { text } = JSON.parse(e.data);
          if (!text) return;
          const atEnd = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 40;
          for (const t of text.replace(/\n$/, "").split("\n")) pre.append(line(t));
          while (pre.childNodes.length > 20000) pre.firstChild.remove();
          if (atEnd) pre.scrollTop = pre.scrollHeight;
        };
      }
    } catch (e) {
      fill(info, errorBox(e));
    }
  }
  show(header, h("div", { class: "toolbar" }, file, lines, search, h("button", { class: "secondary", onclick: () => load() }, "Search / reload"),
    h("label", {}, follow, "Follow"), info), pre);
  load();
}

// ---------------------------------------------------------------- start

async function start() {
  session = await (await fetch("api/session", { credentials: "same-origin" })).json();
  document.getElementById("footer").textContent = `osctl ${session.version}`;
  if (!session.loggedIn) {
    const s = session;
    session = null;
    renderLoginWith(s);
    return;
  }
  document.getElementById("top").hidden = false;
  document.getElementById("user").textContent = session.user;
  route();
}

function renderLoginWith(s) {
  session = null;
  const saved = s;
  renderLogin();
  if (!saved.usersExist)
    main.querySelector(".login").append(h("p", { class: "notice" }, "Nobody can log in yet: run ", h("code", {}, "sudo osctl web set-password"), " on the server."));
}

document.getElementById("logout").addEventListener("click", async () => {
  await api("/logout", { method: "POST" }).catch(() => {});
  session = null;
  renderLogin("Logged out.");
});
document.getElementById("menu").addEventListener("click", e => {
  const nav = document.getElementById("nav");
  nav.classList.toggle("open");
  e.currentTarget.setAttribute("aria-expanded", nav.classList.contains("open"));
});
window.addEventListener("hashchange", route);
start();
