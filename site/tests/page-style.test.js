// The owner's rules for the page's look (docs/dashboard.md), checked in the files themselves.
// The look is a financial newspaper's markets page (the owner's choice): salmon paper, ink, rules
// and hairlines instead of boxes; the rules below keep the meaning colours apart and readable.
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { dateline } from "../status-view.js";

const raw = readFileSync(new URL("../style.css", import.meta.url), "utf8");
const css = raw.replace(/\/\*[\s\S]*?\*\//g, "");
const html = readFileSync(new URL("../index.html", import.meta.url), "utf8");
const preview = readFileSync(new URL("../dev/preview.html", import.meta.url), "utf8");
const value = (name) => new RegExp(`--${name}:\\s*(#[0-9a-f]{6})`).exec(css)[1];
const luminance = (hex) => {
  const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255).map((v) => (v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4));
  return 0.2126 * r + 0.7152 * g + 0.0722 * b;
};
const contrast = (a, b) => {
  const [x, y] = [luminance(a), luminance(b)].sort((p, q) => q - p);
  return (x + 0.05) / (y + 0.05);
};

test("style: no shadows, square corners, no gradients, no fonts from elsewhere; serif headlines, Korean in Malgun Gothic", () => {
  assert.doesNotMatch(css, /box-shadow|text-shadow|filter:|blur\(/);
  for (const m of css.matchAll(/border-radius:\s*([^;]+);/g)) assert.equal(m[1].trim(), "0", m[0]);
  assert.doesNotMatch(css, /gradient\(/);
  assert.doesNotMatch(css, /@import|@font-face/);
  // The one pattern (the stale band's hatching) is SVG written in the file; nothing else is fetched.
  for (const m of css.matchAll(/url\(([^)]*)\)/g)) assert.match(m[1], /^"data:image\/svg\+xml,/, m[0]);
  assert.match(css, /font:[^;]*"Malgun Gothic", "맑은 고딕"/);
  assert.match(css, /--serif: Georgia, "Times New Roman"/);
  assert.match(css, /h1, h2, [^{]*\{ font-family: var\(--serif\)/);
  assert.match(css, /font-variant-numeric: tabular-nums/);
  // The paper is the warm salmon, the ink near black.
  assert.equal(value("paper"), "#fff1e5");
  assert.ok(contrast(value("ink"), value("paper")) >= 12);
});

test("style: the meaning colours are readable on the paper and every row tint, and far from the accent", () => {
  const meaning = ["up", "down", "live", "stale"].map(value);
  for (const ground of ["paper", "shade", "pick", "lit", "new", "hover"].map(value)) {
    for (const m of meaning) assert.ok(contrast(m, ground) >= 4.5, `${m} on ${ground}: ${contrast(m, ground).toFixed(2)}`);
  }
  for (const text of ["label", "axis", "accent"].map(value)) assert.ok(contrast(text, value("paper")) >= 4.5, text);
  // The two warning bands carry white words.
  for (const band of ["live", "stale"].map(value)) assert.ok(contrast("#ffffff", band) >= 4.5, band);
  const hue = (hex) => {
    const [r, g, b] = [1, 3, 5].map((i) => parseInt(hex.slice(i, i + 2), 16) / 255);
    const max = Math.max(r, g, b);
    const d = max - Math.min(r, g, b);
    if (!d) return null;
    const h = max === r ? ((g - b) / d) % 6 : max === g ? (b - r) / d + 2 : (r - g) / d + 4;
    return (h * 60 + 360) % 360;
  };
  for (const m of [...meaning, value("stale-field")]) {
    const a = hue(m);
    const b = hue(value("accent"));
    const gap = Math.min(Math.abs(a - b), 360 - Math.abs(a - b));
    assert.ok(gap >= 18, `${m} and the accent are ${gap.toFixed(0)}° apart`);
  }
  // The accent marks controls, never a number's colour in a chart (fill or stroke).
  assert.doesNotMatch(css, /(^|[;{\s])(fill|stroke):\s*var\(--accent\)/m);
  assert.match(css, /\.up, \.buy \{ color: var\(--up\); \}/);
  assert.match(css, /\.down, \.sell \{ color: var\(--down\); \}/);
  // Real orders and a stale server are full-width bands.
  assert.match(css, /\.mode-live \{ background: var\(--live\); color: #fff;/);
  assert.match(css, /\.fresh-stale \{[^}]*background: var\(--stale\); color: #fff;/);
  assert.match(css, /\.live \.top, \.top:has\(\.fresh-stale\) \{ grid-template-columns: minmax\(0, 1fr\); \}/);
});

test("style: every table cell has a thin border; motion respects reduced motion; keyboard focus is visible", () => {
  assert.match(css, /th, td \{[^}]*border-right: 1px solid var\(--cell\);[^}]*border-bottom: 1px solid var\(--cell\);/);
  assert.match(css, /th:first-child, td:first-child \{ border-left: 1px solid var\(--cell\); \}/);
  assert.match(css, /@media \(prefers-reduced-motion: reduce\)/);
  assert.match(css, /:focus-visible \{ outline: 2px solid var\(--ink\)/);
  assert.doesNotMatch(css, /transition:\s*all/);
  // The one animation (the marker drawn under what changed) has a still version for reduced motion.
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
    for (const id of ["refresh", "forget", "busy", "keys-toggle", "dateline"]) assert.match(header, new RegExp(`id="${id}"`));
    assert.match(page, /id="keys" class="keys" hidden/);
    assert.doesNotMatch(page, /src="https?:|href="https?:/);
    assert.match(page, /Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self' https:; img-src 'self' data:; base-uri 'none'; form-action 'none'"/);
  }
  assert.match(html, /<script type="module" src="app.js"><\/script>/);
  assert.equal([...html.matchAll(/<script/g)].length, 1);
});

test("masthead: the dateline is the day and the time the server wrote, in the market's clock", () => {
  assert.equal(dateline({ generatedAt: "2026-12-18T10:05:00+09:00", session: { date: "2026-12-18" } }), "2026년 12월 18일 금요일 · 10:05 업데이트 (한국 시간)");
  assert.equal(dateline({ generatedAt: "2026-12-19T00:10:00+09:00" }), "2026년 12월 19일 토요일 · 00:10 업데이트 (한국 시간)");
  assert.equal(dateline({}), "업데이트 시각 알 수 없음");
});
