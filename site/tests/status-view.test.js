import { test } from "node:test";
import assert from "node:assert/strict";
import { freshness, modeSummary, money, signedMoney, render } from "../status-view.js";
import { sampleSnapshot } from "../dev/sample-snapshot.js";
import { fakeRoot } from "./fake-dom.js";

const NOW = new Date("2026-12-18T01:10:00Z"); // 10:10 in Korea

test("freshness: a recent snapshot is fresh, an old one is stale, a stopping one says so", () => {
  assert.equal(freshness(sampleSnapshot({ now: NOW, minutesOld: 3 }), NOW).state, "fresh");
  const old = freshness(sampleSnapshot({ now: NOW, minutesOld: 21 }), NOW);
  assert.equal(old.state, "stale");
  assert.equal(old.staleAfterMinutes, 20); // 2 x 5 minutes + 10
  assert.equal(freshness(sampleSnapshot({ now: NOW, minutesOld: 1, stopping: true }), NOW).state, "stopped");
  assert.equal(freshness({ generatedAt: "nonsense" }, NOW).state, "unknown");
  assert.match(freshness(sampleSnapshot({ now: NOW, minutesOld: 125 }), NOW).text, /2시간 5분 전/);
});

test("mode: DryRun unless dryRun is exactly false", () => {
  assert.equal(modeSummary(sampleSnapshot()).kind, "dryrun");
  assert.equal(modeSummary(sampleSnapshot({ live: true })).kind, "live");
  assert.equal(modeSummary({ mode: {} }).kind, "dryrun");
  assert.equal(modeSummary({}).kind, "dryrun");
});

test("money is in won with a sign for results", () => {
  assert.equal(money(1234567), "1,234,567원");
  assert.equal(signedMoney(4321), "+4,321원");
  assert.equal(signedMoney(-1200), "-1,200원");
  assert.equal(money(null), "-");
});

test("render: the mode comes first, then freshness, recipe, holdings, orders, days", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 2 }), root, NOW);
  const first = root.childNodes[0];
  assert.match(first.className, /mode-dryrun/);
  assert.match(first.textContent, /가상 체결 \(DryRun\)/);
  assert.match(root.childNodes[1].className, /fresh-fresh/);
  const text = root.textContent;
  for (const heading of ["오늘의 장", "레시피", "보유", "오늘의 주문", "오늘의 체결", "지난 날의 결과"]) {
    assert.ok(text.includes(heading), heading);
  }
  assert.ok(text.includes("example-orb-0001"));
  assert.ok(text.includes("가상 결과입니다"));
});

test("render: real orders and a stale snapshot are marked plainly", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 95, live: true }), root, NOW);
  assert.match(root.childNodes[0].className, /mode-live/);
  assert.match(root.childNodes[0].textContent, /실제 주문/);
  assert.match(root.childNodes[1].className, /fresh-stale/);
  assert.match(root.childNodes[1].textContent, /오래된 보고/);
});

test("render: text from the file stays text (no markup is made from it)", () => {
  const snapshot = sampleSnapshot({ now: NOW });
  snapshot.recipe.reason = '<img src=x onerror="alert(1)">';
  snapshot.orders[0].symbol = "<b>bold</b>";
  const root = fakeRoot();
  render(snapshot, root, NOW);
  assert.equal(root.findAll((e) => e.tagName === "IMG" || e.tagName === "B").length, 0);
  assert.ok(root.textContent.includes('<img src=x onerror="alert(1)">'));
});
