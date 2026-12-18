// The dashboard page: fetch the encrypted status file, ask for the passphrase,
// decrypt it here in the browser, show it. Nothing is sent anywhere: the only
// request this page makes is the GET of the encrypted file.
import { STATUS_URL } from "./config.js";
import { decryptStatus, StatusError } from "./status-crypto.js";
import { redraw, wireKeys } from "./status-view.js";

const REMEMBER_KEY = "stonk-status-passphrase";
const REFRESH_MS = 60 * 1000;

const $ = (id) => document.getElementById(id);
const form = $("unlock");
const input = $("passphrase");
const remember = $("remember");
const message = $("message");
const output = $("status");
const controls = $("controls");
const busy = $("busy");
const refresh = $("refresh");

let passphrase = null;
let timer = null;
let shown = null; // the last snapshot on screen, to redraw the charts at a new width
let base = null; // the snapshot before it: what changed since is said and marked
let lastWidth = 0;
let lastOptions = {}; // how the snapshot on screen was drawn (to draw it again at a new width, as it was)

// Preview with a local made-up file: ?file=sample.enc.json (same folder only; docs/dashboard.md).
function statusUrl() {
  const file = new URLSearchParams(location.search).get("file");
  if (file && /^[A-Za-z0-9._-]+\.json$/.test(file)) return new URL(file, location.href).href;
  return STATUS_URL;
}

function say(text, kind = "error") {
  message.textContent = text;
  message.className = `message ${kind}`;
  message.hidden = !text;
}

function storage() {
  try {
    return window.localStorage;
  } catch {
    return null;
  }
}

async function fetchEnvelope() {
  const url = new URL(statusUrl());
  url.searchParams.set("t", String(Date.now())); // past browser caches
  let response;
  try {
    response = await fetch(url, { cache: "no-store", credentials: "omit", referrerPolicy: "no-referrer" });
  } catch {
    throw new StatusError("network", "상태 파일을 받지 못했습니다 (네트워크 오류). 잠시 후 다시 시도해 주세요.");
  }
  if (response.status === 404) {
    throw new StatusError("missing", "상태 파일이 없습니다. 서버가 아직 업로드하지 않았거나 상태 저장소 위치(config.js)가 다릅니다.");
  }
  if (!response.ok) {
    throw new StatusError("network", `상태 파일을 받지 못했습니다 (HTTP ${response.status}). 잠시 후 다시 시도해 주세요.`);
  }
  return response.text();
}

/**
 * Puts a snapshot on screen. A new one (the server wrote again) is compared with the one shown before
 * it; the same file again keeps the marks of the last change without moving them again.
 */
function show(snapshot) {
  if (shown && snapshot.generatedAt !== shown.generatedAt) {
    base = shown;
    lastOptions = { previous: base };
  } else {
    lastOptions = { previous: base, settled: Boolean(shown) };
  }
  redraw(output, snapshot, lastOptions);
  shown = snapshot;
}

function forgetView() {
  shown = null;
  base = null;
  lastOptions = {};
  output.viewState = undefined;
  document.documentElement.removeAttribute("data-mode");
  $("dateline").hidden = true;
  document.title = "stonk status";
}

async function load() {
  if (!passphrase) return;
  // While a status is on screen, "loading" is said in the header beside the buttons, so the page
  // does not move down a line at every refresh.
  if (shown) busy.textContent = "불러오는 중…";
  else say("불러오는 중…", "info");
  refresh.disabled = true;
  try {
    const text = await fetchEnvelope();
    const snapshot = await decryptStatus(text, passphrase);
    output.hidden = false;
    show(snapshot);
    lastWidth = output.clientWidth;
    form.hidden = true;
    controls.hidden = false;
    say("");
  } catch (error) {
    const known = error instanceof StatusError;
    if (known && error.code === "wrong-passphrase") {
      passphrase = null;
      forgetView();
      storage()?.removeItem(REMEMBER_KEY);
      output.hidden = true;
      output.replaceChildren();
      form.hidden = false;
      controls.hidden = true;
      input.focus();
    }
    // Still showing the last status: its age and the stale warning go on counting from the device's clock.
    if (shown && !output.hidden) redraw(output, shown, { ...lastOptions, still: true });
    say(known ? error.message : "알 수 없는 오류로 상태를 표시하지 못했습니다.");
  } finally {
    busy.textContent = "";
    refresh.disabled = false;
  }
}

form.addEventListener("submit", (event) => {
  event.preventDefault();
  const value = input.value;
  if (!value) {
    say("암호를 입력해 주세요.");
    return;
  }
  passphrase = value;
  input.value = "";
  if (remember.checked) storage()?.setItem(REMEMBER_KEY, value);
  else storage()?.removeItem(REMEMBER_KEY);
  load();
});

refresh.addEventListener("click", () => load());
wireKeys(document, { output, refresh: () => !refresh.disabled && load(), keysToggle: $("keys-toggle"), keysPanel: $("keys") });
$("forget").addEventListener("click", () => {
  storage()?.removeItem(REMEMBER_KEY);
  passphrase = null;
  forgetView();
  output.hidden = true;
  output.replaceChildren();
  controls.hidden = true;
  form.hidden = false;
  say("이 브라우저에 저장된 암호를 삭제했습니다.", "info");
});

// The charts are drawn at the status area's width: redraw them when that changes (a phone turned, a window resized).
let resizeTimer = null;
window.addEventListener("resize", () => {
  clearTimeout(resizeTimer);
  resizeTimer = setTimeout(() => {
    if (!shown || output.hidden || output.clientWidth === lastWidth) return;
    lastWidth = output.clientWidth;
    redraw(output, shown, { ...lastOptions, still: true });
  }, 200);
});

// Refresh every minute while the page is in front.
function schedule() {
  clearInterval(timer);
  timer = setInterval(() => {
    if (document.visibilityState === "visible") load();
  }, REFRESH_MS);
}
document.addEventListener("visibilitychange", () => {
  if (document.visibilityState === "visible") load();
});

const saved = storage()?.getItem(REMEMBER_KEY);
if (saved) {
  passphrase = saved;
  remember.checked = true;
  load();
}
schedule();
