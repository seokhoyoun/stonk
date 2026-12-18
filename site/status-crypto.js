// Decrypts the status file the worker writes (docs/dashboard.md).
//
//   PBKDF2-HMAC-SHA256 (passphrase in NFC, UTF-8; the file's salt and rounds) -> 256-bit key
//   AES-256-GCM (the file's 12-byte nonce, additional data "stonk-status/v1"), tag after the ciphertext
//
// The same code runs in the browser and, in CI, under node against a file the worker
// encrypted (tests/Stonk.Tests/Status). It uses only WebCrypto: no library.

export const FORMAT = "stonk-status-encrypted";
export const VERSION = 1;
export const ASSOCIATED_DATA = "stonk-status/v1";
export const MIN_ITERATIONS = 100000;
export const MAX_ITERATIONS = 10000000;

/** An error the page can name plainly. code: "bad-file" | "wrong-passphrase" | "no-crypto". */
export class StatusError extends Error {
  constructor(code, message) {
    super(message);
    this.name = "StatusError";
    this.code = code;
  }
}

function subtle() {
  const c = globalThis.crypto;
  if (!c || !c.subtle) {
    throw new StatusError("no-crypto", "이 브라우저에서는 복호화할 수 없습니다 (WebCrypto 미지원. https 주소로 접속해 주세요).");
  }
  return c.subtle;
}

function fromBase64(text, name) {
  if (typeof text !== "string" || !/^[A-Za-z0-9+/]*={0,2}$/.test(text)) {
    throw new StatusError("bad-file", `상태 파일의 ${name} 칸이 base64가 아닙니다.`);
  }
  const binary = atob(text);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
  return bytes;
}

/** Checks the envelope's public fields and returns them decoded. Throws StatusError("bad-file"). */
export function parseEnvelope(input) {
  let envelope = input;
  if (typeof input === "string") {
    try {
      envelope = JSON.parse(input);
    } catch {
      throw new StatusError("bad-file", "상태 파일 형식이 올바르지 않습니다 (JSON 아님).");
    }
  }
  if (!envelope || typeof envelope !== "object") {
    throw new StatusError("bad-file", "상태 파일이 비어 있습니다.");
  }
  if (envelope.format !== FORMAT || envelope.version !== VERSION) {
    throw new StatusError("bad-file", "지원하지 않는 상태 파일 형식 또는 버전입니다.");
  }
  if (envelope.kdf !== "PBKDF2-SHA256" || envelope.cipher !== "AES-256-GCM") {
    throw new StatusError("bad-file", "지원하지 않는 암호화 방식입니다.");
  }
  const iterations = envelope.iterations;
  if (!Number.isInteger(iterations) || iterations < MIN_ITERATIONS || iterations > MAX_ITERATIONS) {
    throw new StatusError("bad-file", "상태 파일의 반복 횟수가 허용 범위를 벗어났습니다.");
  }
  const salt = fromBase64(envelope.salt, "salt");
  const nonce = fromBase64(envelope.nonce, "nonce");
  const data = fromBase64(envelope.data, "data");
  if (salt.length < 16 || nonce.length !== 12 || data.length < 16) {
    throw new StatusError("bad-file", "상태 파일의 길이가 올바르지 않습니다.");
  }
  return { iterations, salt, nonce, data };
}

async function deriveKey(passphrase, salt, iterations, usages) {
  const s = subtle();
  const material = await s.importKey(
    "raw",
    new TextEncoder().encode(String(passphrase).normalize("NFC")),
    "PBKDF2",
    false,
    ["deriveKey"],
  );
  return s.deriveKey(
    { name: "PBKDF2", hash: "SHA-256", salt, iterations },
    material,
    { name: "AES-GCM", length: 256 },
    false,
    usages,
  );
}

/**
 * Decrypts the status file (its text, or the parsed object) and returns the snapshot object.
 * A wrong passphrase or a changed file: StatusError("wrong-passphrase"). Anything else
 * that is not a status file: StatusError("bad-file").
 */
export async function decryptStatus(input, passphrase) {
  const { iterations, salt, nonce, data } = parseEnvelope(input);
  if (typeof passphrase !== "string" || passphrase.length === 0) {
    throw new StatusError("wrong-passphrase", "암호를 입력해 주세요.");
  }
  const key = await deriveKey(passphrase, salt, iterations, ["decrypt"]);
  let plain;
  try {
    plain = await subtle().decrypt(
      { name: "AES-GCM", iv: nonce, additionalData: new TextEncoder().encode(ASSOCIATED_DATA), tagLength: 128 },
      key,
      data,
    );
  } catch {
    throw new StatusError("wrong-passphrase", "암호가 올바르지 않습니다 (또는 파일이 변조되었습니다).");
  }
  let snapshot;
  try {
    snapshot = JSON.parse(new TextDecoder("utf-8", { fatal: true }).decode(plain));
  } catch {
    throw new StatusError("bad-file", "복호화한 내용이 JSON이 아닙니다.");
  }
  if (!snapshot || snapshot.kind !== "stonk-status") {
    throw new StatusError("bad-file", "복호화한 내용이 상태 파일이 아닙니다.");
  }
  return snapshot;
}

/**
 * Encrypts a snapshot the way the worker does. Not used by the page; for the made-up
 * preview file (dev/make-sample.js) and the tests.
 */
export async function encryptStatus(snapshot, passphrase, iterations = 600000) {
  const salt = globalThis.crypto.getRandomValues(new Uint8Array(16));
  const nonce = globalThis.crypto.getRandomValues(new Uint8Array(12));
  const key = await deriveKey(passphrase, salt, iterations, ["encrypt"]);
  const sealed = new Uint8Array(
    await subtle().encrypt(
      { name: "AES-GCM", iv: nonce, additionalData: new TextEncoder().encode(ASSOCIATED_DATA), tagLength: 128 },
      key,
      new TextEncoder().encode(JSON.stringify(snapshot)),
    ),
  );
  const b64 = (bytes) => btoa(String.fromCharCode(...bytes));
  let data = "";
  for (let i = 0; i < sealed.length; i += 0x8000) data += String.fromCharCode(...sealed.subarray(i, i + 0x8000));
  return JSON.stringify(
    {
      format: FORMAT,
      version: VERSION,
      kdf: "PBKDF2-SHA256",
      iterations,
      salt: b64(salt),
      cipher: "AES-256-GCM",
      nonce: b64(nonce),
      data: btoa(data),
    },
    null,
    2,
  ) + "\n";
}
