// The owner's rules for the page's look (docs/dashboard.md), checked in the files themselves.
import { test } from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

const css = readFileSync(new URL("../style.css", import.meta.url), "utf8").replace(/\/\*[\s\S]*?\*\//g, "");
const html = readFileSync(new URL("../index.html", import.meta.url), "utf8");

test("style: no cards: no shadows, rounded corners, gradients; light only; no fonts from elsewhere", () => {
  assert.doesNotMatch(css, /box-shadow|text-shadow|gradient\(|filter:\s*drop-shadow/);
  for (const m of css.matchAll(/border-radius:\s*([^;]+);/g)) assert.equal(m[1].trim(), "0");
  assert.doesNotMatch(css, /@import|@font-face|url\(/);
  assert.doesNotMatch(css, /prefers-color-scheme/);
  assert.match(css, /font:[^;]*"Malgun Gothic", "맑은 고딕"/);
  assert.match(css, /html \{ background: #fff; \}/);
});

test("style: every table cell has a thin border; motion respects reduced motion; keyboard focus is visible", () => {
  assert.match(css, /th, td \{[^}]*border-right: 1px solid var\(--cell\);[^}]*border-bottom: 1px solid var\(--cell\);/);
  assert.match(css, /th:first-child, td:first-child \{ border-left: 1px solid var\(--cell\); \}/);
  assert.match(css, /@media \(prefers-reduced-motion: reduce\)/);
  assert.match(css, /:focus-visible \{ outline: 2px solid/);
  assert.doesNotMatch(css, /transition:\s*all/);
  assert.doesNotMatch(css, /@keyframes|animation:/);
});

test("page: the buttons sit in the header, in reach, not after the page's end; nothing is loaded from elsewhere", () => {
  const header = html.slice(html.indexOf("<header>"), html.indexOf("</header>"));
  assert.match(header, /id="refresh"/);
  assert.match(header, /id="forget"/);
  assert.match(header, /id="busy"/);
  assert.doesNotMatch(html, /src="https?:|href="https?:/);
  assert.match(html, /Content-Security-Policy" content="default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self' https:; img-src 'self' data:; base-uri 'none'; form-action 'none'"/);
});
