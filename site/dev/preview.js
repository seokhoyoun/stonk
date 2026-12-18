// Preview of the page with MADE-UP data and no passphrase, for screenshots and the design
// checks (docs/dashboard.md). Not deployed. ?live, ?stale, ?stopping, ?killed choose the state;
// ?pick=000001 picks a stock, ?open=1 opens the newest day, ?changed shows the page after a
// refresh that brought a new order and fill. 새로고침 (or R) makes the next made-up update.
import { redraw, wireKeys } from "../status-view.js";
import { sampleSnapshot, nextSampleSnapshot } from "./sample-snapshot.js";

const q = new URLSearchParams(location.search);
// ?now=2026-12-18T01:10:00Z draws the page as at that moment (for screenshots during the session).
const fixed = q.get("now") && !Number.isNaN(new Date(q.get("now")).getTime()) ? new Date(q.get("now")) : null;
const clock = () => (fixed ? new Date(fixed.getTime() + step * 5 * 60000) : new Date());
const make = () => {
  const s = sampleSnapshot({ now: clock(), live: q.has("live"), stopping: q.has("stopping"), minutesOld: q.has("stale") ? 95 : 2 });
  if (q.has("killed")) s.mode.tradingEnabled = false;
  return s;
};
let step = 0;
const output = document.getElementById("status");
document.getElementById("unlock").hidden = true;
output.hidden = false;
document.getElementById("controls").hidden = false;

let shown = make();
let base = null;
if (q.has("changed")) {
  base = shown;
  shown = nextSampleSnapshot(base, ++step);
}
if (q.get("pick")) output.viewState = { symbol: q.get("pick") };
if (q.has("open")) output.viewState = { ...(output.viewState || {}), open: [shown.days.list[0]?.date] };
redraw(output, shown, { previous: base, now: clock() });

const refresh = () => {
  base = shown;
  shown = nextSampleSnapshot(base, ++step);
  redraw(output, shown, { previous: base, now: clock() });
};
document.getElementById("refresh").addEventListener("click", refresh);
document.getElementById("forget").addEventListener("click", () => location.reload());
wireKeys(document, { output, refresh, keysToggle: document.getElementById("keys-toggle"), keysPanel: document.getElementById("keys") });

let lastWidth = output.clientWidth;
window.addEventListener("resize", () => {
  if (output.clientWidth === lastWidth) return;
  lastWidth = output.clientWidth;
  redraw(output, shown, { previous: base, still: true, now: clock() });
});
