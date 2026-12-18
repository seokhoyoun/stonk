// Preview of the page with MADE-UP data and no passphrase, for screenshots and the design
// checks (docs/dashboard.md). Not deployed. ?live, ?stale, ?stopping, ?killed choose the state.
import { render } from "../status-view.js";
import { sampleSnapshot } from "./sample-snapshot.js";

const q = new URLSearchParams(location.search);
const snapshot = sampleSnapshot({ live: q.has("live"), stopping: q.has("stopping"), minutesOld: q.has("stale") ? 95 : 2 });
if (q.has("killed")) snapshot.mode.tradingEnabled = false;
const output = document.getElementById("status");
document.getElementById("unlock").hidden = true;
output.hidden = false;
document.getElementById("controls").hidden = false;
render(snapshot, output);
let lastWidth = output.clientWidth;
window.addEventListener("resize", () => {
  if (output.clientWidth === lastWidth) return;
  lastWidth = output.clientWidth;
  render(snapshot, output);
});
