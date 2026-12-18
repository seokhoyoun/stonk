// The owner's rules for the page's look (docs/dashboard.md), checked in the files themselves.
// The look is Memphis (the owner's choice): flat colour, thick outlines, solid offsets, shapes;
// the rules below keep it a calm instrument where the numbers are.
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const raw = readFileSync(new URL("../style.css", import.meta.url), "utf8");
const css = raw.replace(/\/\*[\s\S]*?\*\//g, "");
const html = readFileSync(new URL("../index.html", import.meta.url), "utf8");
const preview = readFileSync(new URL("../dev/preview.html", import.meta.url), "utf8");

test("style: offsets are solid blocks (no blur), corners square except drawn circles, no gradients, no fonts from elsewhere", () => {
  for (const m of css.matchAll(/box-shadow:\s*([^;]+);/g)) {
    for (const shadow of m[1].split(/,(?![^(]*\))/)) {
      if (shadow.trim() === "none") continue;
      const lengths = shadow.trim().split(/\s+/).filter((p) => /^-?[\d.]+(px)?$|^0$|^var\(--offset\)$|^calc/.test(p));
      // x, y, and a blur of 0 (or no blur): a solid block, never a soft shadow.
      assert.ok(lengths.length <= 3 || lengths[2] === "0", m[0]);
      if (lengths.length >= 3) assert.ok(["0", "0px"].includes(lengths[2]) || lengths.length === 2, m[0]);
    }
  }
  assert.doesNotMatch(css, /text-shadow|filter:\s*drop-shadow|blur\(/);
  for (const m of css.matchAll(/border-radius:\s*([^;]+);/g)) assert.ok(["0", "50%"].includes(m[1].trim()), m[0]);
  assert.doesNotMatch(css, /gradient\(/);
  assert.doesNotMatch(css, /@import|@font-face/);
  // Patterns are SVG written in the file (data: URLs); nothing else is fetched.
  for (const m of css.matchAll(/url\(([^)]*)\)/g)) assert.match(m[1], /^"data:image\/svg\+xml,/, m[0]);
  assert.match(css, /font:[^;]*"Malgun Gothic", "맑은 고딕"/);
});

test("style: the meaning colours (red, blue, the stale orange) are not the decoration colours", () => {
  const value = (name) => new RegExp(`--${name}:\\s*(#[0-9a-f]{6})`).exec(css)[1];
  const meaning = ["up", "down", "live", "stale", "stale-field"].map(value);
  const decoration = ["yellow", "mint", "lilac"].map(value);
  const hue = (hex) => {
    const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255);
    const max = Math.max(r, g, b);
    const d = max - Math.min(r, g, b);
    if (!d) return null;
    const h = max === r ? ((g - b) / d) % 6 : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
    return (h * 60 + 360) % 360;
  };
  for (const m of meaning) for (const d of decoration) {
    const a = hue(m);
    const b = hue(d);
    const gap = Math.min(Math.abs(a - b), 360 - Math.abs(a - b));
    assert.ok(gap >= 18, `${m} and ${d} are ${gap.toFixed(0)}° apart`);
  }
  // Decoration colours never colour text, chart marks or table cells.
  for (const d of ["yellow", "mint", "lilac"]) {
    assert.doesNotMatch(css, new RegExp(`(^|[;{\\s])(color|fill|stroke):\\s*var\\(--${d}\\)`, "m"), d);
  }
  assert.match(css, /\.up, \.buy \{ color: var\(--up\); \}/);
  assert.match(css, /\.down, \.sell \{ color: var\(--down\); \}/);
});

test("style: every table cell has a thin border; motion respects reduced motion; keyboard focus is visible", () => {
  assert.match(css, /th, td \{[^}]*border-right: 1px solid var\(--cell\);[^}]*border-bottom: 1px solid var\(--cell\);/);
  assert.match(css, /th:first-child, td:first-child \{ border-left: 1px solid var\(--cell\); \}/);
  assert.match(css, /@media \(prefers-reduced-motion: reduce\)/);
  assert.match(css, /:focus-visible \{ outline: 3px solid/);
  assert.doesNotMatch(css, /transition:\s*all/);
  // The one animation (the highlighter under what changed) has a still version for reduced motion.
  const keyframes = [...css.matchAll(/@keyframes\s+([\w-]+)/g)].map((m) => m[1]);
  assert.deepEqual(keyframes, ["highlight"]);
  const reduced = css.slice(css.indexOf("@media (prefers-reduced-motion: reduce)"));
  assert.match(reduced, /animation: none/);
  // Hover only where there is a mouse.
  const outside = css.replace(/@media \(hover: hover\) and \(pointer: fine\) \{[\s\S]*?\n\}/g, "");
  assert.doesNotMatch(outside, /:hover/);
});

test("page: the buttons sit in the header, the shortcuts are listed, nothing is loaded from elsewhere, the CSP is the same", () => {
  for (const page of [html, preview]) {
    const header = page.slice(page.indexOf("<header>"), page.indexOf("</header>"));
    for (const id of ["refresh", "forget", "busy", "keys-toggle"]) assert.match(header, new RegExp(`id="${id}"`));
    assert.match(page, /id="keys" class="keys" hidden/);
    assert.doesNotMatch(page, /src="https?:|href="https?:/);
    assert.match(page, /Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self' https:; img-src 'self' data:; base-uri 'none'; form-action 'none'"/);
  }
  assert.match(html, /<script type="module" src="app.js"><\/script>/);
  assert.equal([...html.matchAll(/<script/g)].length, 1);
});
