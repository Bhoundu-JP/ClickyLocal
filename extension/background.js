"use strict";
// Clicky Local Bridge: connects to Clicky on this PC (127.0.0.1 only) and carries out its browser requests.

let config = null;
let ws = null;
let connected = false;
let reconnectTimer = null;
let pingTimer = null;

async function loadConfig() {
  if (config) return config;
  try {
    const res = await fetch(chrome.runtime.getURL("config.json"));
    config = await res.json();
  } catch (e) {
    config = null;
  }
  return config;
}

const enc = new TextEncoder();

async function hmac(token, text) {
  const key = await crypto.subtle.importKey("raw", enc.encode(token), { name: "HMAC", hash: "SHA-256" }, false, ["sign"]);
  const sig = await crypto.subtle.sign("HMAC", key, enc.encode(text));
  return [...new Uint8Array(sig)].map((b) => b.toString(16).padStart(2, "0")).join("");
}

function sameText(a, b) {
  if (a.length !== b.length) return false;
  let diff = 0;
  for (let i = 0; i < a.length; i++) diff |= a.charCodeAt(i) ^ b.charCodeAt(i);
  return diff === 0;
}

// While Clicky is closed every try shows up as an error in Chrome, so the wait between tries grows to a minute.
let retryDelay = 3000;

function scheduleReconnect() {
  if (reconnectTimer) return;
  reconnectTimer = setTimeout(() => { reconnectTimer = null; connect(); }, retryDelay);
  retryDelay = Math.min(retryDelay * 2, 60000);
}

function startPing() {
  stopPing();
  pingTimer = setInterval(() => { try { ws && ws.send(JSON.stringify({ type: "ping" })); } catch (e) {} }, 15000);
}

function stopPing() {
  if (pingTimer) { clearInterval(pingTimer); pingTimer = null; }
}

async function connect() {
  if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
  const cfg = await loadConfig();
  if (!cfg) return;
  let socket;
  try { socket = new WebSocket("ws://127.0.0.1:" + cfg.port + "/"); } catch (e) { scheduleReconnect(); return; }
  ws = socket;
  let trusted = false;

  socket.onmessage = async (ev) => {
    let msg;
    try { msg = JSON.parse(ev.data); } catch (e) { return; }
    if (!trusted) {
      // The first thing Clicky must do is prove it knows the shared secret. Anyone else listening on this port is refused.
      if (msg.type !== "challenge" || !msg.nonce) { socket.close(); return; }
      const expected = await hmac(cfg.token, "clicky:" + msg.nonce);
      if (!sameText(expected, String(msg.proof || ""))) { socket.close(); return; }
      trusted = true;
      socket.send(JSON.stringify({
        type: "hello",
        version: chrome.runtime.getManifest().version,
        mac: await hmac(cfg.token, "ext:" + msg.nonce)
      }));
      connected = true;
      retryDelay = 3000;
      startPing();
      return;
    }
    if (msg.cmd) handleCommand(socket, msg);
  };
  socket.onclose = () => {
    if (ws === socket) { connected = false; ws = null; stopPing(); scheduleReconnect(); }
  };
  socket.onerror = () => {};
}

async function handleCommand(socket, msg) {
  let reply;
  try {
    const fn = commands[msg.cmd];
    if (!fn) throw new Error("Unknown command: " + msg.cmd);
    reply = { id: msg.id, ok: true, result: await fn(msg.args || {}) };
  } catch (e) {
    reply = { id: msg.id, ok: false, error: String((e && e.message) || e) };
  }
  try { socket.send(JSON.stringify(reply)); } catch (e) {}
}

// ---------- helpers ----------

function waitForComplete(tabId, ms) {
  return new Promise((resolve) => {
    let done = false;
    const finish = () => {
      if (done) return;
      done = true;
      chrome.tabs.onUpdated.removeListener(listener);
      clearTimeout(timeout);
      resolve();
    };
    const listener = (id, info) => { if (id === tabId && info.status === "complete") setTimeout(finish, 700); };
    chrome.tabs.onUpdated.addListener(listener);
    const timeout = setTimeout(finish, ms || 20000);
    chrome.tabs.get(tabId).then((tab) => { if (tab.status === "complete") setTimeout(finish, 700); }).catch(finish);
  });
}

// Opens a tab. If Chrome is running with no window open, a minimized window is made to hold it.
async function createTab(url, active) {
  try {
    return await chrome.tabs.create({ url, active });
  } catch (e) {
    const win = await chrome.windows.create({ url, focused: false, state: "minimized" });
    return win.tabs[0];
  }
}

async function activeTab() {
  const tabs = await chrome.tabs.query({ active: true, lastFocusedWindow: true });
  if (!tabs.length) throw new Error("There is no active tab.");
  return tabs[0];
}

async function run(tabId, func, args) {
  const res = await chrome.scripting.executeScript({ target: { tabId }, func, args: args || [] });
  return res && res[0] ? res[0].result : undefined;
}

function webUrl(u) {
  if (!/^https?:\/\//i.test(u || "")) throw new Error("Only web addresses (http or https) can be opened.");
  return u;
}

async function targetTab(args) {
  const tab = args.tabId ? await chrome.tabs.get(args.tabId) : await activeTab();
  if (!/^https?:/i.test(tab.url || "")) throw new Error("Chrome doesn't let extensions use that kind of page.");
  return tab;
}

// ---------- page functions (they run inside the web page, so each one is self-contained) ----------

function extractSearch() {
  const clean = (s) => (s || "").replace(/\s+/g, " ").trim();
  const bodyText = document.body ? document.body.innerText : "";
  const blocked = /unusual traffic|not a robot|captcha|before you continue to google/i.test(bodyText.slice(0, 1500)) || /consent\.google|\/sorry\//.test(location.href);
  const results = [];
  const seen = new Set();
  document.querySelectorAll("a h3").forEach((h) => {
    const a = h.closest("a");
    if (!a || !a.href || seen.has(a.href)) return;
    try { if (/(^|\.)google\.[a-z.]+$/.test(new URL(a.href).hostname)) return; } catch (e) { return; }
    seen.add(a.href);
    const title = clean(h.innerText);
    let snippet = "";
    let node = a.parentElement;
    for (let i = 0; i < 6 && node && !snippet; i++, node = node.parentElement) {
      const t = clean(node.innerText);
      if (t.length > title.length + 40) snippet = t.replace(title, "").slice(0, 300).trim();
    }
    results.push({ title, url: a.href, snippet });
  });
  let answer = "";
  for (const sel of ['[data-attrid="wa:/description"]', "#wob_wc", '[data-attrid^="kc:"]', ".kno-rdesc", '[data-attrid="Answer"]', ".IZ6rdc", ".hgKElc"]) {
    const el = document.querySelector(sel);
    if (el) { const t = clean(el.innerText); if (t.length > 15) { answer = t.slice(0, 500); break; } }
  }
  return {
    url: location.href, title: document.title, blocked, answer,
    results: results.slice(0, 8),
    fallback: results.length ? "" : clean(bodyText).slice(0, 3000)
  };
}

function extractText(max) {
  const main = document.querySelector("article, main");
  const text = (main && main.innerText.length > 400 ? main.innerText : (document.body ? document.body.innerText : "")).replace(/\n{3,}/g, "\n\n");
  return { url: location.href, title: document.title, text: text.slice(0, max), truncated: text.length > max };
}

function clickFn(text, selector, dryRun) {
  const visible = (el) => {
    const r = el.getBoundingClientRect();
    const s = getComputedStyle(el);
    return r.width > 0 && r.height > 0 && s.visibility !== "hidden" && s.display !== "none";
  };
  const label = (el) => (el.getAttribute("aria-label") || el.innerText || el.value || el.title || el.alt || "").replace(/\s+/g, " ").trim();
  let el = null;
  if (selector) el = document.querySelector(selector);
  else if (text) {
    const want = text.toLowerCase();
    const cands = [...document.querySelectorAll('a, button, [role="button"], [role="link"], [role="menuitem"], [role="tab"], input[type="submit"], input[type="button"], summary, label')].filter(visible);
    el = cands.find((e) => label(e).toLowerCase() === want) || cands.find((e) => label(e).toLowerCase().includes(want));
  }
  if (!el) return { found: false };
  const desc = { found: true, tag: el.tagName.toLowerCase(), label: label(el).slice(0, 80), href: el.href || "" };
  if (dryRun) return desc;
  el.scrollIntoView({ block: "center" });
  el.click();
  return Object.assign({}, desc, { clicked: true });
}

function typeFn(field, selector, text, submit, dryRun) {
  const visible = (el) => {
    const r = el.getBoundingClientRect();
    const s = getComputedStyle(el);
    return r.width > 0 && r.height > 0 && s.visibility !== "hidden" && s.display !== "none";
  };
  const nameOf = (e) => [e.getAttribute("aria-label"), e.placeholder, e.name, e.id, e.title, e.labels && e.labels[0] && e.labels[0].innerText]
    .filter(Boolean).join(" ").toLowerCase();
  let el = null;
  if (selector) el = document.querySelector(selector);
  else {
    const want = (field || "").toLowerCase();
    const inputs = [...document.querySelectorAll('input, textarea, [contenteditable="true"], [role="textbox"], [role="searchbox"]')]
      .filter((e) => visible(e) && !["hidden", "checkbox", "radio", "submit", "button", "file"].includes((e.type || "").toLowerCase()));
    el = want ? inputs.find((e) => nameOf(e).includes(want)) : null;
    if (!el && (!want || /search|query|find/.test(want))) {
      el = inputs.find((e) => /search|query|(^|\s)q(\s|$)/.test(nameOf(e))) || inputs.find((e) => (e.type || "") === "search") || inputs[0];
    }
  }
  if (!el) return { found: false };
  const type = (el.type || "").toLowerCase();
  const meta = [el.name, el.id, el.autocomplete, el.getAttribute("aria-label"), el.placeholder].join(" ").toLowerCase();
  if (type === "password" || /passw|cc-|card.?num|cvv|cvc|security.?code|\bssn\b|social.?security/.test(meta)) {
    return { found: true, blocked: true, reason: "This looks like a password or payment field. Clicky never fills those in." };
  }
  const desc = { found: true, tag: el.tagName.toLowerCase(), type, label: nameOf(el).slice(0, 80), search: /search|query|(^|\s)q(\s|$)/.test(nameOf(el)) || type === "search" };
  if (dryRun) return desc;
  el.focus();
  if (el.isContentEditable) {
    el.textContent = text;
    el.dispatchEvent(new InputEvent("input", { bubbles: true, data: text, inputType: "insertText" }));
  } else {
    const proto = el.tagName === "TEXTAREA" ? HTMLTextAreaElement.prototype : HTMLInputElement.prototype;
    Object.getOwnPropertyDescriptor(proto, "value").set.call(el, text);
    el.dispatchEvent(new Event("input", { bubbles: true }));
    el.dispatchEvent(new Event("change", { bubbles: true }));
  }
  if (submit) {
    if (el.form && el.form.requestSubmit) el.form.requestSubmit();
    else el.dispatchEvent(new KeyboardEvent("keydown", { key: "Enter", code: "Enter", keyCode: 13, bubbles: true }));
  }
  return Object.assign({}, desc, { typed: true, submitted: !!submit });
}

// ---------- commands Clicky can send ----------

const commands = {
  async tabs() {
    const tabs = await chrome.tabs.query({});
    return tabs.map((t) => ({ id: t.id, title: t.title, url: t.url, active: t.active, windowId: t.windowId }));
  },

  async open(args) {
    const tab = await createTab(webUrl(args.url), args.active !== false);
    await waitForComplete(tab.id, 15000);
    const now = await chrome.tabs.get(tab.id);
    return { tabId: tab.id, title: now.title, url: now.url };
  },

  async close(args) {
    await chrome.tabs.remove(args.tabId);
    return { closed: true };
  },

  // Searches Google in a background tab, reads the results, and closes the tab again.
  async search(args) {
    const q = String(args.query || "").trim();
    if (!q) throw new Error("Nothing to search for.");
    const tab = await createTab("https://www.google.com/search?hl=en&q=" + encodeURIComponent(q), false);
    try {
      await waitForComplete(tab.id, 20000);
      return await run(tab.id, extractSearch);
    } finally {
      if (!args.keep) { try { await chrome.tabs.remove(tab.id); } catch (e) {} }
    }
  },

  // Reads a page: a web address in a background tab, or the page the user is looking at.
  async read(args) {
    const max = Math.min(args.maxChars || 6000, 20000);
    if (args.url) {
      const tab = await createTab(webUrl(args.url), false);
      try {
        await waitForComplete(tab.id, 20000);
        return await run(tab.id, extractText, [max]);
      } finally {
        try { await chrome.tabs.remove(tab.id); } catch (e) {}
      }
    }
    const tab = await targetTab(args);
    return await run(tab.id, extractText, [max]);
  },

  async click(args) {
    const tab = await targetTab(args);
    return await run(tab.id, clickFn, [args.text || "", args.selector || "", !!args.dryRun]);
  },

  async type(args) {
    const tab = await targetTab(args);
    return await run(tab.id, typeFn, [args.field || "", args.selector || "", String(args.text || ""), !!args.submit, !!args.dryRun]);
  }
};

// ---------- start-up ----------

chrome.runtime.onMessage.addListener((msg, sender, sendResponse) => {
  if (msg && msg.type === "status") {
    connect().then(() => setTimeout(() => sendResponse({ connected }), 600));
    return true;
  }
  return false;
});

chrome.alarms.create("clicky-keepalive", { periodInMinutes: 0.5 });
chrome.alarms.onAlarm.addListener(() => connect());
chrome.runtime.onStartup.addListener(connect);
chrome.runtime.onInstalled.addListener(connect);
connect();
