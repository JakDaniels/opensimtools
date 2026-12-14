// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// osctl's web interface. No framework and no build step: the DOM is made with h(), never from HTML strings, so text
// from logs and configuration cannot become markup. Changes run osctl's own commands as jobs (forms made from the
// CLI's definition, each showing the command it runs).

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
    else if (k in el && !svg && k !== "list") el[k] = v;   // 'list' (a datalist's id) is read-only as a property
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
  [/^\/run$/, runPage],
  [/^\/jobs$/, jobsPage],
  [/^\/jobs\/([^/]+)$/, jobPage],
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
  const [status, list, buildList, checks, gridList, jobList] = await Promise.all([
    api("/status"), api("/instances"), api("/builds"), api("/doctor"), api("/grids"), api("/jobs")]);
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
    h("h2", {}, "Recent jobs"),
    jobTable(jobList.slice(0, 5)),
    jobList.length > 5 ? h("p", {}, link("#/jobs", "All jobs")) : null,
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
  show(h("h1", {}, "Instances"),
    actions(act("Add an instance", "instance add", {}, "primary"), act("Start all", "start"), act("Stop all", "stop"), act("Restart all", "restart")),
    instanceTable(list, Object.fromEntries(status.map(s => [s.name, s]))));
}

async function instance(name, tab = "overview") {
  const base = `#/instances/${enc(name)}`;
  const one = { names: [name] };
  const header = [
    h("h1", {}, name),
    actions(act("Start", "start", one, "primary"), act("Stop", "stop", one), act("Restart", "restart", one),
      act("Console command", "cmd", { instance: name }), act("Back up now", "backup create", one),
      act("Add a region", "region add", { "--instance": name }), act("Create an avatar", "user create", { instance: name }),
      act("Change build", "instance set-build", { name }), act("Delete", "instance delete", { name }, "danger")),
    tabs([[base, "Overview"], [`${base}/config`, "Configuration"], [`${base}/logs`, "Logs"], [`${base}/backups`, "Backups"]],
      tab === "overview" ? base : `${base}/${tab}`),
  ];
  if (tab === "config") return configExplorer(name, header);
  if (tab === "logs") return logs(name, header);
  if (tab === "backups") {
    const list = await api(`/backups?instance=${enc(name)}`);
    return show(header, actions(act("Back up now", "backup create", one, "primary"), act("Prune old backups", "backup prune", one)), backupTable(list));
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
  const which = { region: name, "--instance": instanceName };
  show(h("h1", {}, name), h("p", {}, "In ", link(`#/instances/${enc(instanceName)}`, instanceName)),
    actions(act("Change settings", "region set", { region: name, "--instance": instanceName }, "primary"),
      act("Move or resize", "region move", which), act("Rename", "region rename", which), act("Remove", "region remove", which, "danger")),
    table([["Setting", r => r.key ?? r.name], ["Value", r => String(r.value ?? "")], ["From", r => r.origin ? h("span", { class: "from" }, r.origin) : null]], rows));
}

// The grid map: every region on its grid, one cell per 256 m, coloured by instance; overlapping regions outlined.
// In "Add" mode a click on an empty cell adds a region there; in "Move" a click picks a region, the next one where
// its south-west corner goes (both open the command's form, filled in).
async function gridMap() {
  const list = await api("/regions");
  const addFirst = act("Add a region", "region add", {}, "primary");
  if (!list.length) return show(h("h1", {}, "Map"), h("p", { class: "muted" }, "No regions yet."), actions(addFirst));
  const byGrid = {};
  for (const r of list) (byGrid[r.grid] ||= []).push(r);
  const select = h("select", { onchange: () => { picked = null; draw(); } }, Object.keys(byGrid).sort().map(g => h("option", { value: g }, g)));
  const mode = h("select", { onchange: () => { picked = null; draw(); } },
    [["view", "Look"], ["add", "Add a region"], ["move", "Move a region"]].map(([v, t]) => h("option", { value: v }, t)));
  const hint = h("span", { class: "muted" });
  const holder = h("div");
  const palette = ["#4c78a8", "#f58518", "#54a24b", "#e45756", "#72b7b2", "#b279a2", "#ff9da6", "#9d755d", "#eeca3b", "#bab0ac"];
  let picked = null;
  function draw() {
    const grid = byGrid[select.value];
    const editing = mode.value !== "view";
    const margin = editing ? 3 : 1;
    const cells = r => Math.max(1, Math.round(r.size / 256));
    const minX = Math.min(...grid.map(r => r.x)) - margin, minY = Math.min(...grid.map(r => r.y)) - margin;
    const maxX = Math.max(...grid.map(r => r.x + cells(r))) + margin, maxY = Math.max(...grid.map(r => r.y + cells(r))) + margin;
    const w = maxX - minX, ht = maxY - minY;
    const px = Math.max(24, Math.min(96, Math.floor(900 / Math.max(w, ht))));
    const instancesSeen = [...new Set(grid.map(r => r.instance))];
    const colour = i => palette[instancesSeen.indexOf(i) % palette.length];
    const overlaps = new Set();
    for (const a of grid) for (const b of grid) {
      if (a === b) continue;
      if (a.x < b.x + cells(b) && b.x < a.x + cells(a) && a.y < b.y + cells(b) && b.y < a.y + cells(a)) overlaps.add(a);
    }
    hint.textContent = {
      view: "One square is 256 m. Click a region for its settings.",
      add: "Click an empty square: the new region's south-west corner goes there.",
      move: picked ? `Moving ${picked.name}: click where its south-west corner should go.` : "Click the region to move.",
    }[mode.value];
    const svg = h("svg", { class: `map mode-${mode.value}`, width: w * px, height: ht * px, viewBox: `0 0 ${w * px} ${ht * px}` });
    // Grid y grows northwards; the screen's downwards.
    const gx = i => minX + i, gy = j => maxY - 1 - j;
    if (editing) {
      for (let i = 0; i < w; i++) for (let j = 0; j < ht; j++) {
        const x = gx(i), y = gy(j);
        const slot = h("rect", { class: "slot", x: i * px, y: j * px, width: px, height: px }, h("title", {}, `${x}, ${y}`));
        slot.addEventListener("click", () => pick(x, y));
        svg.append(slot);
      }
    }
    for (let i = 0; i <= w; i++) svg.append(h("line", { class: "cell", x1: i * px, y1: 0, x2: i * px, y2: ht * px }));
    for (let j = 0; j <= ht; j++) svg.append(h("line", { class: "cell", x1: 0, y1: j * px, x2: w * px, y2: j * px }));
    for (const r of grid) {
      const x = (r.x - minX) * px, y = (maxY - r.y - cells(r)) * px, size = cells(r) * px;
      const cls = ["region", overlaps.has(r) ? "overlap" : null, picked === r ? "picked" : null].filter(c => c).join(" ");
      const rect = h("rect", { class: cls, x, y, width: size, height: size, fill: colour(r.instance), "fill-opacity": .75 },
        h("title", {}, `${r.name} (${r.instance})\n${r.x}, ${r.y}  ${r.size} m${overlaps.has(r) ? "\nOVERLAPS another region" : ""}`));
      rect.addEventListener("click", () => {
        if (mode.value === "move") { picked = picked === r ? null : r; draw(); }
        else if (mode.value === "view") location.hash = `#/regions/${enc(r.instance)}/${enc(r.name)}`;
      });
      svg.append(rect, h("text", { x: x + 4, y: y + 14 }, r.name), h("text", { x: x + 4, y: y + 28 }, `${r.x},${r.y}`));
    }
    fill(holder,
      h("div", { class: "legend" }, instancesSeen.map(i => h("span", { style: { "--c": colour(i) } }, i))),
      overlaps.size ? h("p", { class: "error" }, `Overlapping regions: ${[...overlaps].map(r => r.name).join(", ")}`) : null,
      picked ? actions(act(`Change ${picked.name}'s size`, "region move", { region: picked.name, "--instance": picked.instance })) : null,
      h("div", { class: "map-wrap" }, svg));
    function pick(x, y) {
      if (mode.value === "add") {
        const only = instancesSeen.length === 1 ? { "--instance": instancesSeen[0] } : {};
        runDialog("region add", { "--location": `${x},${y}`, ...only });
      } else if (mode.value === "move" && picked) {
        runDialog("region move", { region: picked.name, "--instance": picked.instance, "--location": `${x},${y}` });
      }
    }
  }
  show(h("h1", {}, "Map"), h("div", { class: "toolbar" }, h("label", {}, "Grid ", select), h("label", {}, "Click to ", mode), hint), holder);
  draw();
}

async function grids() {
  const list = await api("/grids");
  show(h("h1", {}, "Grids"), actions(act("Add a grid", "grid add", {}, "primary")), table([
    ["Grid", g => link(`#/instances/${enc(g.name)}`, g.name)],
    ["Name", g => g.gridName], ["Nick", g => g.nick], ["Login URI", g => h("code", {}, g.loginUri)],
    ["Ports", g => `${g.publicPort} / ${g.privatePort}`], ["Default region", g => g.defaultRegion],
    ["Simulators", g => g.simulators.map((s, i) => [i ? ", " : "", link(`#/instances/${enc(s)}`, s)])],
    ["", g => rowActions(act("Start", "grid start", { grid: g.name }), act("Stop", "grid stop", { grid: g.name }),
      act("Restart", "grid restart", { grid: g.name }), act("Change", "grid set", { grid: g.name }))],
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
  show(h("h1", {}, "Builds"), actions(act("Add a build", "build add", {}, "primary"), act("Update all", "build update")),
    buildTable(await api("/builds")));
}

async function build(name) {
  const b = await api(`/builds/${enc(name)}`);
  show(h("h1", {}, b.name),
    actions(act("Update", "build update", { names: [name] }, "primary"), act("Change", "build set", { name }),
      act("Add an add-on", "build addon add", { name }), act("Roll back", "build rollback", { name }), act("Remove", "build remove", { name }, "danger")),
    h("div", { class: "card" }, kv([
      ["Repository", h("code", {}, b.repository)], ["Ref", b.ref],
      [".NET", b.dotnet ?? (b.prebuild !== "sh runprebuild.sh" ? "whatever its Prebuild builds for" : "OpenSim's default")],
      b.prebuild !== "sh runprebuild.sh" ? ["Prebuild", h("code", {}, b.prebuild)] : null,
      ["Patches", b.patches], ["Keeps", `${b.keepReleases} releases`],
    ])),
    h("h2", {}, "Add-ons"),
    table([["Add-on", a => link(`#/addons/${enc(a.name)}`, a.name)], ["Repository", a => h("code", {}, a.repository)], ["Ref", a => a.ref], ["Patches", a => a.patches],
      ["", a => rowActions(act("Remove", "build addon remove", { name, addon: a.name }, "danger"))]], b.addons, "None."),
    h("h2", {}, "Releases"),
    table([
      ["", r => r.current ? badge("current") : null], ["Release", r => r.name], [".NET", r => r.tfm],
      ["Commit", r => r.commit ? h("span", { class: "mono" }, r.commit.slice(0, 10)) : null], ["Subject", r => r.subject], ["Built", r => when(r.created)],
    ], b.releases, "None yet: 'osctl build update' builds one."));
}

async function addons() {
  const list = await api("/addons");
  show(h("h1", {}, "Add-on catalog"), actions(act("Add to the catalog", "addon add", {}, "primary")), table([
    ["Add-on", a => link(`#/addons/${enc(a.name)}`, a.name)], ["Source", a => a.source], ["Description", a => a.description],
    ["Scope", a => a.scope], ["Repository", a => h("code", {}, a.repository)],
  ], list));
}

async function addon(name) {
  const a = await api(`/addons/${enc(name)}`);
  show(h("h1", {}, a.name),
    actions(act("Add to a build", "build addon add", { addon: a.name }, "primary"),
      a.source !== "shipped" ? act("Remove from the catalog", "addon remove", { name: a.name }, "danger") : null),
    h("div", { class: "card" }, kv([
    ["Description", a.description], ["Repository", h("code", {}, a.repository)], ["Ref", a.ref], ["Patches", a.patches],
    ["Homepage", a.homepage ? h("a", { href: a.homepage, rel: "noopener noreferrer", target: "_blank" }, a.homepage) : null],
    ["Settings go", a.scope], ["Needs", (a.required || []).join(", ")], ["Per-region keys", (a.regionKeys || []).join(", ")],
    ["Example file", a.example ? h("code", {}, a.example) : null], ["In the catalog", a.source],
    a.addedBy ? ["Added by", `${a.addedBy}, ${when(a.added)}`] : null,
  ])));
}

async function configsets() {
  const list = await api("/configsets");
  show(h("h1", {}, "Config sets"), actions(act("Fetch downloads", "configset fetch", {}, "primary")), table([
    ["Config set", c => link(`#/configsets/${enc(c.name)}`, c.name)], ["Mode", c => c.mode], ["Grid", c => c.grid ?? "(own)"],
    ["Fetched", c => c.fetched ? "yes" : "no"], ["Description", c => c.description],
  ], list));
}

async function configset(name) {
  const c = await api(`/configsets/${enc(name)}`);
  show(h("h1", {}, c.name), h("p", {}, c.description), actions(act("Fetch its downloads", "configset fetch", { names: [name] })),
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
    ["", b => rowActions(act("Restore…", "backup restore", { instance: b.instance, backup: b.name }, "danger"))],
  ], list, "No backups yet.");
}

async function backups() {
  show(h("h1", {}, "Backups"), actions(act("Back up now", "backup create", {}, "primary"), act("Prune old backups", "backup prune")),
    backupTable(await api("/backups")));
}

async function schedules() {
  const list = await api("/schedules");
  show(h("h1", {}, "Schedules"),
    actions(act("Schedule restarts", "schedule restart", {}, "primary"), act("Schedule backups", "schedule backup")),
    table([
    ["Instance", s => link(`#/instances/${enc(s.instance)}`, s.instance)], ["Job", s => s.job], ["When", s => s.when],
    ["Detail", s => s.detail], ["Next", s => s.next ? when(s.next) : null], ["Timer", s => h("code", {}, s.timer)],
    ["", s => rowActions(act("Remove", "schedule remove", { instance: s.instance, job: s.job }, "danger"))],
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
    actions(act("Override a setting", "config set", { "--instance": name }, "primary"), act("Write the files now", "config generate", { instances: [name] })),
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

// ---------------------------------------------------------------- commands and jobs

// The commands the web can run, from the CLI's own definition (GET /api/commands): loaded once per session.
let commandInfo = null;
async function commandList() {
  if (!commandInfo) commandInfo = await api("/commands");
  return commandInfo;
}

// A button that opens a command's form, with some of it filled in.
const act = (label, path, values = {}, kind = "secondary") =>
  h("button", { type: "button", class: kind, onclick: () => runDialog(path, values) }, label);
const actions = (...buttons) => h("div", { class: "actions" }, buttons);
const rowActions = (...buttons) => h("span", { class: "row-actions" }, buttons);

// The command as typed at a shell, as the server shows it.
const quote = a => a.length && /^[\w\-.,:/=@+%]+$/.test(a) ? a : `'${a.replace(/'/g, "'\\''")}'`;
const isSecret = name => name.startsWith("--") && name.endsWith("password");
function commandLine(args, sudo) {
  const shown = [];
  for (let i = 0; i < args.length; i++) {
    shown.push(args[i]);
    if (isSecret(args[i]) && i + 1 < args.length) { shown.push("********"); i++; }
  }
  return (sudo ? "sudo osctl " : "osctl ") + shown.map(quote).join(" ");
}

// What a parameter's value is likely to be: names of things that exist, as suggestions (typing anything still works).
function suggestionKind(path, p) {
  const first = path.split(" ")[0], n = p.name;
  if (["instance", "instances", "--instance", "--to"].includes(n)) return "instances";
  if (n === "build" || n === "--build") return "builds";
  if (n === "region") return "regions";
  if (n === "grid") return path === "grid add" ? null : "grids";
  if (n === "addon") return "addons";
  if (n === "--configset") return "configsets";
  if (n === "--default-region") return "regions";
  if (n === "name" || n === "names") {
    if (path.endsWith(" add") && path !== "build addon add") return null;   // a new name
    return { build: "builds", addon: "addons", configset: "configsets", grid: "grids" }[first] || "instances";
  }
  return null;
}

const suggestionSources = {
  instances: () => api("/instances").then(l => l.map(i => i.name)),
  builds: () => api("/builds").then(l => l.map(b => b.name)),
  regions: () => api("/regions").then(l => [...new Set(l.map(r => r.name))]),
  grids: () => api("/grids").then(l => l.map(g => g.name)),
  addons: () => api("/addons").then(l => l.map(a => a.name)),
  configsets: () => api("/configsets").then(l => l.map(c => c.name)),
};

let dialogCount = 0;

// A command's form, in a dialog: every argument and option from the CLI's definition, the command line it makes,
// and Run (or, for what needs root, the command to type on the server).
async function runDialog(path, values = {}) {
  const info = await commandList();
  const cmd = info.commands.find(c => c.path === path);
  if (!cmd) return alert(`osctl ${path} is not available here.`);
  const id = `d${++dialogCount}`;
  const lists = {};
  const fields = [];       // { p, option, get(): string[] | boolean }
  const datalist = kind => {
    if (!kind) return null;
    const listId = `${id}-${kind}`;
    if (!lists[kind]) {
      lists[kind] = h("datalist", { id: listId });
      suggestionSources[kind]().then(names => add(lists[kind], names.map(n => h("option", { value: n })))).catch(() => {});
    }
    return listId;
  };

  function input(p, value) {
    if (p.choices.length) {
      const sel = h("select", {}, p.required ? null : h("option", { value: "" }, p.default ? `(default: ${p.default})` : "–"),
        p.choices.map(c => h("option", { value: c, selected: String(value ?? "") === c }, c)));
      return sel;
    }
    return h("input", {
      type: p.secret ? "password" : p.kind === "number" ? "number" : "text",
      value: value ?? "", list: p.secret ? null : datalist(suggestionKind(path, p)),
      placeholder: p.default ? `default: ${p.default}` : "", autocomplete: p.secret ? "new-password" : "off",
      oninput: update, onchange: update,
    });
  }

  function field(p, option) {
    const initial = values[p.name];
    const label = option ? p.name : `<${p.name}>`;
    let el, get;
    if (p.kind === "bool") {
      const box = h("input", { type: "checkbox", checked: !!initial, onchange: update });
      el = h("label", { class: "check" }, box, h("span", { class: "mono" }, p.name));
      get = () => box.checked;
      fields.push({ p, option, get });
      return h("div", { class: "field" }, el, p.description ? h("div", { class: "help" }, p.description) : null);
    }
    if (p.many) {
      const box = h("div", { class: "many" });
      const addRow = v => {
        const row = h("div", { class: "many-row" }, input(p, v),
          h("button", { type: "button", class: "secondary small", title: "Remove", onclick: () => { row.remove(); update(); } }, "×"));
        box.append(row);
      };
      for (const v of [].concat(initial ?? [])) addRow(v);
      if (!box.children.length) addRow("");
      el = h("div", {}, box, h("button", { type: "button", class: "secondary small", onclick: () => { addRow(""); update(); } }, "+ another"));
      get = () => [...box.querySelectorAll("input, select")].map(i => i.value.trim()).filter(v => v);
    } else {
      const i = input(p, initial);
      el = i;
      get = () => i.value.trim() ? [i.value.trim()] : [];
    }
    fields.push({ p, option, get });
    return h("div", { class: "field" },
      h("div", { class: "label" }, h("span", { class: "mono" }, label), p.required ? h("span", { class: "req" }, " required") : null),
      el, p.description ? h("div", { class: "help" }, p.description) : null);
  }

  const yes = cmd.options.find(o => o.name === "--yes");
  const argFields = cmd.arguments.map(p => field(p, false));
  const optionFields = cmd.options.filter(o => o !== yes).map(p => field(p, true));
  const dryRun = h("input", { type: "checkbox", onchange: update });
  const stdin = cmd.input ? h("input", { type: "password", autocomplete: "new-password", oninput: update }) : null;
  const confirm = cmd.destructive ? h("input", { type: "checkbox", onchange: update }) : null;
  const preview = h("code", { class: "cmdline" });
  const status = h("div");
  const run = h("button", { type: "submit", class: cmd.destructive ? "danger" : "primary" }, cmd.needsRoot ? "Copy" : "Run");

  function args() {
    const out = path.split(" ");
    const missing = [];
    for (const f of fields.filter(f => !f.option)) {
      const v = f.get();
      if (!v.length && f.p.required) missing.push(`<${f.p.name}>`);
      out.push(...v);
    }
    for (const f of fields.filter(f => f.option)) {
      const v = f.get();
      if (f.p.kind === "bool") { if (v) out.push(f.p.name); continue; }
      if (!v.length && f.p.required) missing.push(f.p.name);
      for (const x of v) out.push(f.p.name, x);
    }
    if (yes && confirm?.checked) out.push("--yes");
    if (dryRun.checked) out.push("--dry-run");
    return { out, missing };
  }

  function update() {
    const { out, missing } = args();
    preview.textContent = commandLine(out, cmd.needsRoot);
    run.disabled = !cmd.needsRoot && (missing.length > 0 || (confirm && !confirm.checked && !dryRun.checked) || (stdin && !stdin.value && !dryRun.checked));
    run.title = missing.length ? `Still needed: ${missing.join(", ")}` : "";
  }

  const dialog = h("dialog", { class: "run" },
    h("form", {
      method: "dialog",
      onsubmit: async e => {
        e.preventDefault();
        const { out } = args();
        if (cmd.needsRoot) {
          await navigator.clipboard?.writeText(commandLine(out, true)).catch(() => {});
          fill(status, h("p", { class: "muted" }, "Copied. Run it in a terminal on the server."));
          return;
        }
        run.disabled = true;
        status.replaceChildren();
        try {
          const job = await api("/jobs", { method: "POST", body: JSON.stringify({ args: out.slice(), input: stdin?.value || null, confirmed: !!confirm?.checked || dryRun.checked }) });
          dialog.close();
          location.hash = `#/jobs/${enc(job.id)}`;
        } catch (err) {
          fill(status, errorBox(err));
          update();
        }
      },
    },
      h("h2", {}, "osctl ", path),
      h("p", { class: "muted" }, cmd.description),
      cmd.needsRoot ? h("p", { class: "notice" }, "This needs root, which the web service does not have: run it on the server.") : null,
      argFields.length ? h("div", { class: "fields" }, argFields) : null,
      optionFields.length ? h("details", { open: optionFields.length <= 4 || cmd.options.some(o => o.required || values[o.name] !== undefined) },
        h("summary", {}, `Options (${optionFields.length})`), h("div", { class: "fields" }, optionFields)) : null,
      stdin ? h("div", { class: "field" }, h("div", { class: "label" }, cmd.input), stdin) : null,
      cmd.changes && !cmd.needsRoot ? h("label", { class: "check" }, dryRun, "Dry run: show what it would do, change nothing") : null,
      confirm ? h("label", { class: "check danger-text" }, confirm, "Yes: this cannot be undone") : null,
      h("div", { class: "preview" }, h("span", { class: "muted" }, "Runs: "), preview),
      status,
      h("div", { class: "buttons" }, h("button", { type: "button", class: "secondary", onclick: () => dialog.close() }, "Cancel"), run)),
    Object.values(lists));
  dialog.addEventListener("close", () => dialog.remove());
  document.body.append(dialog);
  update();
  dialog.showModal();
  (dialog.querySelector(".fields input:not([type=checkbox]), .fields select") || run).focus();
}

// Every command, to run any of them (the same list as 'osctl help --tree').
async function runPage() {
  const info = await commandList();
  const filter = h("input", { type: "search", placeholder: "Find a command", size: 30, oninput: () => render() });
  const holder = h("div");
  function render() {
    const q = filter.value.toLowerCase();
    const groups = {};
    for (const c of info.commands)
      if (!q || c.path.includes(q) || (c.description || "").toLowerCase().includes(q)) (groups[c.path.split(" ")[0]] ||= []).push(c);
    fill(holder, Object.keys(groups).length ? Object.entries(groups).map(([g, list]) => h("div", { class: "card cmd-group" },
      h("h2", {}, g),
      list.map(c => h("div", { class: "cmd" },
        h("button", { type: "button", class: "link mono", onclick: () => runDialog(c.path) }, c.path),
        c.needsRoot ? h("span", { class: "badge s-warning" }, "root") : null,
        c.destructive ? h("span", { class: "badge s-failed" }, "destructive") : null,
        !c.changes ? h("span", { class: "badge s-stopped" }, "read") : null,
        h("div", { class: "help" }, c.description))))) : h("p", { class: "muted" }, "Nothing matches."));
  }
  show(h("h1", {}, "Run a command"),
    h("p", { class: "muted" }, "Every osctl command, as a form that shows the command line it runs. Changes run as jobs: ", link("#/jobs", "see them here"), "."),
    h("div", { class: "toolbar" }, filter), holder);
  render();
  filter.focus();
}

const took = j => {
  if (!j.ended) return null;
  const s = Math.round((new Date(j.ended) - new Date(j.started)) / 1000);
  return s < 60 ? `${s} s` : s < 3600 ? `${Math.floor(s / 60)} min ${s % 60} s` : `${Math.floor(s / 3600)} h ${Math.floor(s % 3600 / 60)} min`;
};

function jobTable(list) {
  return table([
    ["Started", j => link(`#/jobs/${enc(j.id)}`, when(j.started))],
    ["Command", j => h("code", {}, j.commandLine)],
    ["By", j => j.user],
    ["State", j => badge(j.state)],
    ["Took", j => took(j), "num"],
  ], list, "No jobs yet.");
}

async function jobsPage() {
  const list = await api("/jobs");
  show(h("h1", {}, "Jobs"), actions(h("a", { class: "button", href: "#/run" }, "Run a command")),
    h("p", { class: "muted" }, "Every change made here, newest first, with its output (kept 30 days)."), jobTable(list));
  // Running jobs: look again until they end.
  if (list.some(j => j.state === "running")) {
    const timer = setTimeout(route, 3000);
    cleanup.push(() => clearTimeout(timer));
  }
}

async function jobPage(id) {
  const { job, output, next } = await api(`/jobs/${enc(id)}`);
  const state = h("span");
  const ended = h("span");
  const cancel = h("button", { type: "button", class: "danger", onclick: async () => {
    cancel.disabled = true;
    await api(`/jobs/${enc(id)}/cancel`, { method: "POST" }).catch(e => alert(e.message));
  } }, "Cancel");
  const pre = h("pre", { class: "log job" });
  const setJob = j => {
    fill(state, badge(j.state), j.exit !== null && j.exit !== undefined ? h("span", { class: "muted" }, ` exit ${j.exit}`) : null);
    ended.textContent = j.ended ? `${when(j.ended)} (${took(j)})` : "–";
    cancel.hidden = j.state !== "running";
  };
  const append = text => {
    const atEnd = pre.scrollHeight - pre.scrollTop - pre.clientHeight < 40;
    pre.append(text);
    if (atEnd) pre.scrollTop = pre.scrollHeight;
  };
  setJob(job);
  pre.append(output);
  show(h("div", { class: "toolbar" }, h("button", { type: "button", class: "link", onclick: () => history.back() }, "← Back"), link("#/jobs", "All jobs")),
    h("h1", {}, h("code", {}, job.commandLine)),
    h("div", { class: "card" }, kv([["State", state], ["Started", `${when(job.started)} by ${job.user}`], ["Ended", ended],
      ["Touches", job.targets.length ? job.targets.join(", ") : "nothing (it only reads)"]]), cancel),
    h("h2", {}, "Output"), pre);
  pre.scrollTop = pre.scrollHeight;
  if (job.state === "running") {
    const source = new EventSource(`api/jobs/${enc(id)}/events?from=${next}`);
    cleanup.push(() => source.close());
    source.onmessage = e => {
      const d = JSON.parse(e.data);
      if (d.text) append(d.text);
      setJob(d.job);
      if (d.job.state !== "running") source.close();
    };
  }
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
