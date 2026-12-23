"use strict";
const $ = id => document.getElementById(id);
const device = /iPhone/.test(navigator.userAgent) ? "iPhone"
  : /iPad/.test(navigator.userAgent) || (/Macintosh/.test(navigator.userAgent) && navigator.maxTouchPoints > 1) ? "iPad"
  : /Macintosh/.test(navigator.userAgent) ? "Mac" : "device";
const at = path => `${path}${path.includes("?") ? "&" : "?"}device=${device}`;

const make = (tag, cls, text) => {
  const e = document.createElement(tag);
  if (cls) e.className = cls;
  if (text != null) e.textContent = text; // names come from files, so never as HTML
  return e;
};
const size = n => {
  const units = ["bytes", "KB", "MB", "GB"];
  let i = 0;
  while (n >= 1000 && i < 3) { n /= 1000; i++; }
  return `${i && n < 10 ? n.toFixed(1) : Math.round(n)} ${units[i]}`;
};

// The modern clipboard needs https, so fall back to a selected text box.
function copy(text, button) {
  const box = make("textarea");
  box.value = text;
  box.readOnly = true;
  box.className = "hidden";
  document.body.append(box);
  box.select();
  box.setSelectionRange(0, text.length);
  const ok = document.execCommand("copy");
  box.remove();
  const before = button.dataset.label ??= button.textContent;
  button.textContent = ok ? "Copied" : "Copy failed";
  setTimeout(() => { button.textContent = before; }, 1500);
}

/* From the PC */
const seen = new Map(); // keeps rows, and their pictures, across refreshes
function row(item) {
  const li = make("li");
  const what = make("div", "what");
  if (item.kind === "text") {
    what.append(make("b", "", item.text.trim()));
    li.append(what);
    let url = null;
    try { url = new URL(item.text.trim()); } catch { }
    if (url && /^https?:$/.test(url.protocol)) {
      const open = make("a", "act", "Open");
      open.href = url.href; open.target = "_blank"; open.rel = "noopener noreferrer";
      li.append(open);
    }
    const b = make("button", "act", "Copy");
    b.onclick = () => copy(item.text, b);
    li.append(b);
    return li;
  }
  const dot = item.name.lastIndexOf(".");
  const badge = make("div", "thumb", dot > 0 ? item.name.slice(dot + 1, dot + 5).toUpperCase() : "File");
  li.append(badge);
  if (item.kind !== "file") {
    const img = make("img", "thumb");
    img.alt = "";
    img.onload = () => badge.replaceWith(img);
    img.src = `thumb/${item.id}`;
  }
  what.append(make("b", "", item.name), make("small", "", size(item.size)));
  li.append(what);
  if (item.kind !== "file") {
    const b = make("button", "act", item.kind === "video" ? "Play" : "Save");
    b.onclick = () => view(item);
    li.append(b);
  }
  if (item.kind !== "image") {
    const a = make("a", "act", "Save");
    a.href = `file/${item.id}?save`;
    li.append(a);
  }
  return li;
}

function view(item) {
  const video = item.kind === "video";
  $("photo").hidden = video;
  $("clip").hidden = !video;
  $("hint").textContent = video
    ? "To add it to Photos: save it, open it in the Files app, tap Share, then Save Video."
    : "Touch and hold the photo, then choose Save to Photos.";
  $(video ? "clip" : "photo").src = `file/${item.id}`;
  $("photo").alt = item.name;
  $("photosave").href = `file/${item.id}?save`;
  $("viewer").showModal();
}
$("clip").onerror = () => {
  if ($("clip").hasAttribute("src")) $("hint").textContent = "This device can't play this kind of video. You can still save it.";
};

async function refresh() {
  const r = await fetch("items");
  if (r.status === 404) { status("This link was turned off. Scan the code on your PC again.", true); return; }
  if (!r.ok) return;
  const data = await r.json();
  $("pc").textContent = data.pc;
  document.title = `${data.pc} on DropLane`;
  const ids = new Set(data.items.map(i => i.id));
  for (const id of seen.keys()) if (!ids.has(id)) seen.delete(id);
  $("items").replaceChildren(...data.items.map(i => seen.get(i.id) ?? (seen.set(i.id, row(i)), seen.get(i.id))));
  $("empty").hidden = data.items.length > 0;
  $("all").hidden = !data.canZip;
}
$("close").onclick = () => $("viewer").close();
$("viewer").onclose = () => {
  $("photo").removeAttribute("src");
  $("clip").pause();
  $("clip").removeAttribute("src");
  $("clip").load(); // stops the download
};

function status(text, off) { $("status").textContent = text; $("status").classList.toggle("off", !!off); }

let events;
function connect() {
  events?.close();
  events = new EventSource(at("events"));
  events.onopen = () => status("Connected");
  events.onmessage = () => refresh().catch(() => { });
  events.onerror = () => {
    status("Can't reach your PC. Check that DropLane is open and both are on the same Wi-Fi.", true);
    refresh().catch(() => { });
    if (events.readyState === EventSource.CLOSED) setTimeout(connect, 3000);
  };
}
// Safari pauses pages in the background and does not always reconnect by itself.
document.addEventListener("visibilitychange", () => { if (!document.hidden) connect(); });
window.addEventListener("pageshow", e => { if (e.persisted) connect(); });
connect();

/* To the PC */
const AT_ONCE = 3;        // small files spend more time waiting than sending
const STALLED = 20_000;   // a sleeping phone can leave a connection that never answers
const GIVE_UP = 180_000;  // without any progress
let jobs = [], active = 0;

// crypto.randomUUID needs https.
const newId = () => [...crypto.getRandomValues(new Uint8Array(16))].map(b => b.toString(16).padStart(2, "0")).join("");
const wait = ms => new Promise(r => setTimeout(r, ms));
const left = s => s < 60 ? `${Math.ceil(s)} s left` : s < 3600 ? `${Math.ceil(s / 60)} min left` : `${(s / 3600).toFixed(1)} h left`;

$("pick").onchange = () => {
  for (const file of $("pick").files) {
    const li = make("li");
    const state = make("span", "", "Waiting");
    li.append(make("span", "", file.name), state);
    $("uploads").append(li);
    jobs.push({ file, li, state, id: newId(), sent: 0, waiting: true });
  }
  $("pick").value = "";
  next();
};

function progress() {
  const total = jobs.reduce((n, j) => n + j.file.size, 0);
  $("lane").style.width = total ? `${Math.min(100, jobs.reduce((n, j) => n + j.sent, 0) / total * 100)}%` : "0";
}

function next() {
  while (active < AT_ONCE) {
    const job = jobs.find(j => j.waiting);
    if (!job) break;
    job.waiting = false;
    active++;
    upload(job).then(() => {
      job.state.textContent = "Sent";
      setTimeout(() => job.li.remove(), 6000);
    }, e => {
      job.state.textContent = e.message;
      job.li.classList.add("bad");
    }).finally(() => {
      job.sent = job.file.size;
      progress();
      active--;
      next();
    });
  }
  if (!active) setTimeout(() => { if (!active) { jobs = []; progress(); } }, 1200);
}

/** Sends a file and, after a break, continues from what the PC already has. */
async function upload(job) {
  let offset = 0, alive = Date.now(), best = 0;
  for (let pause = 500; ; pause = Math.min(pause * 2, 5000)) {
    const r = await sendFrom(job, offset);
    if (r.status === 200 && r.text && JSON.parse(r.text).done) return;
    if (job.sent > offset) alive = Date.now();
    if (r.status && r.status !== 409 && r.status !== 200 && r.status !== 400) throw new Error(r.text || "Not sent. Try again.");
    job.state.textContent = "Reconnecting";
    await wait(pause);
    try {
      const p = await fetch(`upload/${job.id}`, { signal: AbortSignal.timeout(8000) });
      if (p.status === 404) throw new Error("This link was turned off.");
      const known = await p.json();
      if (known.done) return;
      offset = known.received;
      if (offset > best) { best = offset; alive = Date.now(); pause = 500; }
    } catch (e) { if (e.message === "This link was turned off.") throw e; }
    if (Date.now() - alive > GIVE_UP) throw new Error("Not sent. The connection dropped. Choose the file again.");
  }
}

function sendFrom(job, offset) {
  return new Promise(resolve => {
    const x = new XMLHttpRequest(), started = Date.now();
    let moved = started, watch = setInterval(() => { if (Date.now() - moved > STALLED) x.abort(); }, 2000);
    const end = () => { clearInterval(watch); resolve({ status: x.status, text: x.responseText }); };
    x.open("PUT", at(`upload?name=${encodeURIComponent(job.file.name)}&id=${job.id}&size=${job.file.size}&offset=${offset}`));
    x.setRequestHeader("Content-Type", "application/octet-stream");
    x.upload.onprogress = e => {
      moved = Date.now();
      job.sent = offset + e.loaded;
      const seconds = (moved - started) / 1000, speed = e.loaded / seconds;
      const rest = (job.file.size - job.sent) / speed;
      job.state.textContent = `${Math.floor(job.sent / (job.file.size || 1) * 100)}%` +
        (seconds > 2 ? `, ${size(speed)}/s${rest > 5 ? `, ${left(rest)}` : ""}` : "");
      progress();
    };
    x.onload = x.onerror = x.onabort = end;
    x.send(offset ? job.file.slice(offset) : job.file);
  });
}

const send = async e => {
  e.preventDefault();
  const text = $("text").value;
  if (!text.trim()) return;
  const li = make("li"), state = make("span", "", "Sending");
  li.append(make("span", "", text), state);
  $("uploads").prepend(li);
  try {
    const r = await fetch(at("text"), { method: "POST", body: text });
    if (!r.ok) throw 0;
    $("text").value = "";
    state.textContent = "Sent";
    setTimeout(() => li.remove(), 6000);
  } catch { li.className = "bad"; state.textContent = "Not sent. Try again."; }
};
$("textform").onsubmit = send;

$("address").value = new URL("upload?device=iPhone", location.href).href;
$("copyaddress").onclick = e => copy($("address").value, e.currentTarget);
