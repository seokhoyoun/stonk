// The dashboard page: fetch the encrypted status file, ask for the passphrase,
// decrypt it here in the browser, show it. Nothing is sent anywhere: the only
// request this page makes is the GET of the encrypted file.
import { STATUS_URL } from "./config.js";
import { decryptStatus, StatusError } from "./status-crypto.js";
import { render } from "./status-view.js";

const REMEMBER_KEY = "stonk-status-passphrase";
const REFRESH_MS = 60 * 1000;

const $ = (id) => document.getElementById(id);
const form = $("unlock");
const input = $("passphrase");
const remember = $("remember");
const message = $("message");
const output = $("status");
const controls = $("controls");

let passphrase = null;
let timer = null;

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
    throw new StatusError("network", "상태 파일을 받지 못했습니다 (네트워크). 잠시 뒤 다시 해 보십시오.");
  }
  if (response.status === 404) {
    throw new StatusError("missing", "상태 파일이 아직 없습니다. 서버가 아직 올리지 않았거나, 상태 저장소의 위치(config.js)가 다릅니다.");
  }
  if (!response.ok) {
    throw new StatusError("network", `상태 파일을 받지 못했습니다 (HTTP ${response.status}).`);
  }
  return response.text();
}

async function load() {
  if (!passphrase) return;
  say("불러오는 중…", "info");
  try {
    const text = await fetchEnvelope();
    const snapshot = await decryptStatus(text, passphrase);
    render(snapshot, output);
    output.hidden = false;
    form.hidden = true;
    controls.hidden = false;
    say("");
  } catch (error) {
    const known = error instanceof StatusError;
    if (known && error.code === "wrong-passphrase") {
      passphrase = null;
      storage()?.removeItem(REMEMBER_KEY);
      output.hidden = true;
      output.replaceChildren();
      form.hidden = false;
      controls.hidden = true;
      input.focus();
    }
    say(known ? error.message : "알 수 없는 오류로 상태를 보이지 못했습니다.");
  }
}

form.addEventListener("submit", (event) => {
  event.preventDefault();
  const value = input.value;
  if (!value) {
    say("암호를 넣으십시오.");
    return;
  }
  passphrase = value;
  input.value = "";
  if (remember.checked) storage()?.setItem(REMEMBER_KEY, value);
  else storage()?.removeItem(REMEMBER_KEY);
  load();
});

$("refresh").addEventListener("click", () => load());
$("forget").addEventListener("click", () => {
  storage()?.removeItem(REMEMBER_KEY);
  passphrase = null;
  output.hidden = true;
  output.replaceChildren();
  controls.hidden = true;
  form.hidden = false;
  say("이 브라우저에서 암호를 지웠습니다.", "info");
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
