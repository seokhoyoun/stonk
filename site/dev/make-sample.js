// Writes a MADE-UP encrypted status file for previewing the page locally:
//
//   STONK_STATUS_PASSPHRASE='<any made-up passphrase>' node site/dev/make-sample.js site/sample.enc.json [--live] [--stale] [--stopping]
//   python3 -m http.server 8000 --directory site      # then open http://localhost:8000/?file=sample.enc.json
//
// Nothing here is real; see docs/dashboard.md.
import { writeFileSync } from "node:fs";
import { encryptStatus } from "../status-crypto.js";
import { sampleSnapshot } from "./sample-snapshot.js";

const [out, ...flags] = process.argv.slice(2);
const passphrase = process.env.STONK_STATUS_PASSPHRASE;
if (!out || !passphrase) {
  console.error("usage: STONK_STATUS_PASSPHRASE=<made-up passphrase> node site/dev/make-sample.js <out.json> [--live] [--stale] [--stopping]");
  process.exit(2);
}
const snapshot = sampleSnapshot({
  live: flags.includes("--live"),
  stopping: flags.includes("--stopping"),
  minutesOld: flags.includes("--stale") ? 95 : 2,
});
writeFileSync(out, await encryptStatus(snapshot, passphrase));
console.log(`wrote ${out} (made-up example data)`);
