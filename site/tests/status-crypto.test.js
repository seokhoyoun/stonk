import { test } from "node:test";
import assert from "node:assert/strict";
import { decryptStatus, encryptStatus, parseEnvelope, StatusError } from "../status-crypto.js";
import { sampleSnapshot } from "../dev/sample-snapshot.js";

// Made-up passphrases for the tests only.
const PASS = "made-up test passphrase 0123456789";
const FAST = 100000; // the smallest count the page accepts, to keep the tests quick

test("a file encrypted the worker's way decrypts to the same snapshot", async () => {
  const snapshot = sampleSnapshot();
  const file = await encryptStatus(snapshot, PASS, FAST);
  assert.deepEqual(await decryptStatus(file, PASS), snapshot);
});

test("salt and nonce are fresh every time", async () => {
  const a = JSON.parse(await encryptStatus(sampleSnapshot(), PASS, FAST));
  const b = JSON.parse(await encryptStatus(sampleSnapshot(), PASS, FAST));
  assert.notEqual(a.salt, b.salt);
  assert.notEqual(a.nonce, b.nonce);
});

test("a wrong passphrase fails cleanly as wrong-passphrase", async () => {
  const file = await encryptStatus(sampleSnapshot(), PASS, FAST);
  await assert.rejects(decryptStatus(file, PASS + "x"), (e) => e instanceof StatusError && e.code === "wrong-passphrase");
  await assert.rejects(decryptStatus(file, ""), (e) => e instanceof StatusError && e.code === "wrong-passphrase");
});

test("a Korean passphrase matches in either Unicode normalization", async () => {
  const composed = "가상체결은실제매매가아닙니다-예시용암호";
  const file = await encryptStatus(sampleSnapshot(), composed.normalize("NFD"), FAST);
  assert.equal((await decryptStatus(file, composed.normalize("NFC"))).kind, "stonk-status");
});

test("a changed byte fails as wrong-passphrase (the file was tampered with)", async () => {
  const envelope = JSON.parse(await encryptStatus(sampleSnapshot(), PASS, FAST));
  const data = Buffer.from(envelope.data, "base64");
  data[5] ^= 1;
  envelope.data = data.toString("base64");
  await assert.rejects(decryptStatus(envelope, PASS), (e) => e.code === "wrong-passphrase");
});

test("not an envelope, an unknown version, or out-of-range rounds: bad-file", async () => {
  const envelope = JSON.parse(await encryptStatus(sampleSnapshot(), PASS, FAST));
  for (const broken of [
    "not json",
    "{}",
    { ...envelope, version: 2 },
    { ...envelope, format: "something-else" },
    { ...envelope, iterations: 1000 },
    { ...envelope, iterations: 50000000 },
    { ...envelope, nonce: "AAAA" },
    { ...envelope, salt: "not base64!" },
  ]) {
    await assert.rejects(decryptStatus(broken, PASS), (e) => e instanceof StatusError && e.code === "bad-file", JSON.stringify(broken).slice(0, 60));
  }
});

test("a plain (unencrypted) snapshot is never shown", () => {
  assert.throws(() => parseEnvelope(JSON.stringify(sampleSnapshot())), (e) => e.code === "bad-file");
});
