// Decrypts a status file with the page's own code (status-crypto.js) and prints the
// snapshot as JSON. The worker's test (tests/Stonk.Tests/Status) runs this under node
// on a file the worker encrypted. Passphrase from STONK_STATUS_PASSPHRASE.
//   exit 0: decrypted; 1: StatusError (its code on stderr); 2: usage
import { readFileSync } from "node:fs";
import { decryptStatus, StatusError } from "../status-crypto.js";

const file = process.argv[2];
const passphrase = process.env.STONK_STATUS_PASSPHRASE;
if (!file || passphrase === undefined) {
  console.error("usage: STONK_STATUS_PASSPHRASE=... node decrypt-cli.js <file>");
  process.exit(2);
}
try {
  const snapshot = await decryptStatus(readFileSync(file, "utf8"), passphrase);
  process.stdout.write(JSON.stringify(snapshot));
} catch (error) {
  if (error instanceof StatusError) {
    console.error(`${error.code}: ${error.message}`);
    process.exit(1);
  }
  throw error;
}
