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
  if (item.kind === "image") {
    const img = make("img", "thumb");
    img.alt = "";
    img.onload = () => badge.replaceWith(img);
    img.src = `thumb/${item.id}`;
  }
  what.append(make("b", "", item.name), make("small", "", size(item.size)));
  li.append(what);
  if (item.kind === "image") {
    const b = make("button", "act", "Save");
    b.onclick = () => {
      $("photo").src = `file/${item.id}`;
      $("photo").alt = item.name;
      $("photosave").href = `file/${item.id}?save`;
      $("viewer").showModal();
    };
    li.append(b);
  } else {
    if (item.kind === "video") {
      const play = make("a", "", "Play");
      play.href = `file/${item.id}`; play.target = "_blank";
      li.append(play);
    }
    const a = make("a", "act", "Save");
    a.href = `file/${item.id}?save`;
    li.append(a);
  }
  return li;
}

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
$("viewer").onclose = () => $("photo").removeAttribute("src");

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
const queue = [];
let busy = false, total = 0, done = 0;
$("pick").onchange = () => {
  for (const file of $("pick").files) {
    const li = make("li");
    const state = make("span", "", "Waiting");
    li.append(make("span", "", file.name), state);
    $("uploads").prepend(li);
    queue.push({ file, li, state });
    total += file.size;
  }
  $("pick").value = "";
  next();
};
const progress = extra => { $("lane").style.width = total ? `${Math.min(100, (done + extra) / total * 100)}%` : "0"; };

function next() {
  if (busy) return;
  const job = queue.shift();
  if (!job) {
    setTimeout(() => { if (!busy && !queue.length) { total = done = 0; progress(0); } }, 1200);
    return;
  }
  busy = true;
  const x = new XMLHttpRequest();
  const finish = (text, bad) => {
    job.state.textContent = text;
    job.li.classList.toggle("bad", !!bad);
    done += job.file.size;
    progress(0);
    busy = false;
    if (!bad) setTimeout(() => job.li.remove(), 6000);
    next();
  };
  x.open("PUT", at(`upload?name=${encodeURIComponent(job.file.name)}`));
  x.setRequestHeader("Content-Type", "application/octet-stream");
  x.upload.onprogress = e => {
    job.state.textContent = e.total ? `${Math.floor(e.loaded / e.total * 100)}%` : "Sending";
    progress(e.loaded);
  };
  x.onload = () => x.status === 200 ? finish("Sent") : finish(x.responseText || "Not sent. Try again.", true);
  x.onerror = () => finish("Not sent. The connection dropped. Keep this page open and try again.", true);
  x.send(job.file);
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
