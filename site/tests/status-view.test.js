import { test } from "node:test";
import assert from "node:assert/strict";
import { freshness, modeSummary, money, signedMoney, render, valuation, percentText, niceTicks, chartSeries, changes, changesText, scopeDays, dayEvents, holdingsTotal, holdingStyleText, minuteOf, DEFAULT_RANGE } from "../status-view.js";
import { sampleSnapshot, nextSampleSnapshot } from "../dev/sample-snapshot.js";
import { fakeRoot } from "./fake-dom.js";

const NOW = new Date("2026-12-18T01:10:00Z"); // 10:10 in Korea
const ALL = { state: { range: 0 } }; // 일별 손익 over all its days (the first view shows the newest 10)

const sectionOf = (root, title) => root.findAll((e) => e.tagName === "SECTION").find((e) => e.findAll((h) => h.tagName === "H2")[0]?.childNodes[0]?.textContent === title);
const charts = (root) => root.findAll((e) => e.tagName === "svg" && /plot-(line|bars)/.test(e.className));
const rulerOf = (root) => root.findAll((e) => e.tagName === "svg" && /\bruler\b/.test(e.className))[0];
const has = (e, c) => String(e.className).split(/\s+/).includes(c);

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

test("render: the mode comes first, then freshness, holdings, orders, fills, days, and market and recipe last", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 2 }), root, NOW);
  const [mode, fresh, figures] = root.childNodes[0].childNodes;
  assert.match(mode.className, /mode-dryrun/);
  assert.match(mode.textContent, /PAPER TRADING/);
  assert.match(fresh.className, /fresh-fresh/);
  assert.match(figures.className, /figures/);
  const text = root.textContent;
  const headings = root.findAll((e) => e.tagName === "H2").map((e) => e.childNodes[0].textContent);
  assert.deepEqual(headings, ["Summary", "Today", "Holdings", "Orders", "Fills", "Daily P&L", "Market", "Recipe"]);
  // Today's realized result is the first figure, set larger than the others.
  const key = root.findAll((e) => has(e, "figure-value") && has(e, "key"));
  assert.equal(key.length, 1);
  assert.equal(key[0].textContent, "+4,321원");
  assert.ok(figures.childNodes[1].textContent.startsWith("당일 실현손익"));
  assert.ok(text.includes("example-orb-0001"));
  assert.ok(text.includes("가상 체결 결과입니다"));
  assert.ok(text.includes("최근 업데이트: 2분 전"));
  assert.ok(text.includes("Server OK"));
});

test("render: real orders and a stale snapshot are marked plainly", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 95, live: true }), root, NOW);
  const [mode, fresh] = root.childNodes[0].childNodes;
  assert.match(mode.className, /mode-live/);
  assert.match(mode.textContent, /LIVE TRADING/);
  assert.match(fresh.className, /fresh-stale/);
  assert.equal(fresh.attributes.role, "alert");
  assert.match(fresh.textContent, /Server not responding.*95분째 업데이트 없음/);
  assert.ok(has(root, "live"), "the status area is marked live (its tables' top rules turn red)");
  // The timeline hatches the server's silence: from its last update (08:35) to now (10:10).
  const ruler = rulerOf(root);
  assert.equal(ruler.findAll((e) => e.className === "gap").length, 1);
  assert.ok(ruler.textContent.includes("업데이트 없음 08:35부터 · 지금 10:10"));
  const fine = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 2 }), fine, NOW);
  assert.equal(rulerOf(fine).findAll((e) => e.className === "gap").length, 0);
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

test("render: a stock's name stands next to its code, and the code alone when no name is known", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const text = root.textContent;
  assert.ok(text.includes("예시전자000001"), "name then code"); // two spans, no markup between them in text
  const codes = root.findAll((e) => e.className === "code").map((e) => e.textContent);
  assert.ok(codes.includes("000002"), "000002 has no name: its code alone");
  assert.ok(!text.includes("null"));
});

test("render: no cards, badges or chips; virtual and real are said in words", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  assert.equal(root.findAll((e) => /\b(card|tag|badge|chip)\b/.test(e.className)).length, 0);
  const kinds = root.findAll((e) => e.tagName === "TD" && (e.textContent === "가상" || e.textContent === "실제"));
  assert.ok(kinds.length >= 2);
  const live = fakeRoot();
  render(sampleSnapshot({ now: NOW, live: true }), live, NOW);
  assert.ok(live.findAll((e) => e.tagName === "TD" && e.textContent === "실제" && /\breal\b/.test(e.className)).length >= 1);
});

test("render: number columns are right-aligned", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const numericHeaders = root.findAll((e) => e.tagName === "TH" && /\bnum\b/.test(e.className)).map((e) => e.textContent);
  for (const h of ["보유수량", "평균단가", "현재가", "평가금액", "평가손익", "수익률(%)", "주문수량", "체결가", "체결금액", "실현손익"]) assert.ok(numericHeaders.includes(h), h);
});

test("render: the report trigger is not shown, and no coined '보고' wording is left", () => {
  for (const snapshot of [sampleSnapshot({ now: NOW }), sampleSnapshot({ now: NOW, stopping: true }), sampleSnapshot({ now: NOW, live: true, minutesOld: 95 })]) {
    const root = fakeRoot();
    render(snapshot, root, NOW);
    const text = root.textContent;
    assert.ok(!text.includes("보고"), text);
    assert.ok(!text.includes("까닭"));
    assert.ok(text.includes("프로그램 시작"));
  }
});

test("render: 시장 정보 and 레시피 are label | value tables; every table is a full grid", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  for (const title of ["Market", "Recipe"]) {
    const s = sectionOf(root, title);
    assert.ok(s, title);
    const kv = s.findAll((e) => e.tagName === "TABLE" && e.className === "kv");
    assert.equal(kv.length, 1, title);
    assert.ok(kv[0].findAll((e) => e.tagName === "TH" && e.attributes.scope === "row").length >= 3, title);
  }
  const text = root.textContent;
  for (const label of ["장 상태", "개장 여부", "개장일", "정규장 시간", "신규 매수 마감", "장 마감 전 일괄 청산", "적용 여부", "적용 중", "레시피 ID", "전략 유형", "설정값", "유효 기간", "생성 일시", "기준일", "예수금", "당일 실현손익 (수수료·세금 차감 후)", "최근 시세 수신", "가상 계좌 (DryRun, 실제 계좌 아님)"]) {
    assert.ok(text.includes(label), label);
  }
  // No dl lists are left: every label and value is a table cell.
  assert.equal(root.findAll((e) => e.tagName === "DL").length, 0);
  assert.equal(root.findAll((e) => e.tagName === "TABLE" && e.className !== "kv" && e.className !== "grid").length, 0);
  for (const td of root.findAll((e) => e.tagName === "TD")) assert.ok(!td.findAll((e) => e.tagName === "TABLE").length, "no table in a table");
});

test("render: a recipe's rule and numbers get Korean labels next to their raw names", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const text = root.textContent;
  assert.ok(text.includes("장 초반 고가 돌파opening-range-breakout"));
  assert.ok(text.includes("구간(분): 15rangeMinutes"));
  assert.ok(text.includes("익절(%): 1.5takeProfitPercent"));
  assert.ok(text.includes("손절(%): 1stopLossPercent"));
  assert.ok(text.includes("청산 시각(장 시작 후 분): 300 (14:00)exitByMinute"));
  assert.ok(text.includes("백테스트 결과 (참고용)"));
});

test("holdings: 평가금액, 평가손익 and 수익률 are worked out here, '-' without a current price", () => {
  assert.deepEqual(valuation({ quantity: 10, averagePrice: 50000, lastPrice: 50500 }), { value: 505000, profit: 5000, percent: 1 });
  assert.deepEqual(valuation({ quantity: 10, averagePrice: 50000, lastPrice: null }), { value: null, profit: null, percent: null });
  assert.equal(percentText(1), "+1.00%");
  assert.equal(percentText(-2.345), "-2.35%");
  assert.equal(percentText(null), "-");

  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const row = root.findAll((e) => e.tagName === "TR" && e.textContent.startsWith("예시전자"))[0];
  const cells = row.childNodes.map((c) => c.textContent);
  assert.deepEqual(cells.slice(1), ["10", "50,000", "50,500", "505,000원", "+5,000원", "+1.00%"]);

  const snapshot = sampleSnapshot({ now: NOW });
  snapshot.account.positions[0].lastPrice = null;
  const unknown = fakeRoot();
  render(snapshot, unknown, NOW);
  const row2 = unknown.findAll((e) => e.tagName === "TR" && e.textContent.startsWith("예시전자"))[0];
  assert.deepEqual(row2.childNodes.map((c) => c.textContent).slice(3), ["-", "-", "-", "-"]);
});

test("charts: a line of 평가금액 and red/blue bars of 실현손익, one per day, oldest on the left", () => {
  const root = fakeRoot(720);
  const snapshot = sampleSnapshot({ now: NOW });
  render(snapshot, root, NOW, ALL);
  const plots = charts(root);
  assert.equal(plots.length, 2);
  for (const p of plots) {
    assert.equal(p.namespaceURI, "http://www.w3.org/2000/svg");
    assert.equal(p.attributes.width, "720"); // drawn at the status area's width
    assert.equal(p.attributes.role, "img");
  }
  const [line, bars] = plots;
  const polyline = line.findAll((e) => e.tagName === "polyline");
  assert.equal(polyline.length, 1);
  assert.equal(polyline[0].attributes.points.split(" ").length, 30);
  // The last value is written on the chart.
  const last = snapshot.days.list[0];
  assert.ok(line.findAll((e) => e.tagName === "text" && e.className === "value" && e.textContent === money(last.endEquity)).length === 1);

  const rects = bars.findAll((e) => e.tagName === "rect" && /\bbar\b/.test(e.className));
  assert.equal(rects.length, 30);
  const ups = snapshot.days.list.filter((d) => d.realizedPnL > 0).length;
  assert.equal(rects.filter((r) => /\bup\b/.test(r.className)).length, ups);
  assert.equal(rects.filter((r) => /\bdown\b/.test(r.className)).length, 30 - ups);
  assert.equal(bars.findAll((e) => e.tagName === "line" && e.className === "zero").length, 1);
  // Oldest on the left: x grows with the date.
  const xs = rects.map((r) => Number(r.attributes.x));
  assert.ok(xs.every((v, i) => i === 0 || v > xs[i - 1]));
  // A few y ticks only, and the unit is said.
  assert.ok(line.findAll((e) => e.className === "tick").length <= 7);
  assert.ok(line.textContent.includes("(만원)"));
  assert.ok(bars.textContent.includes("(원)"));
  // No inline styles (the CSP has no 'unsafe-inline'), no gradients, no animation.
  assert.equal(root.findAll((e) => "style" in e.attributes || ["linearGradient", "radialGradient", "animate"].includes(e.tagName)).length, 0);
  assert.equal(polyline[0].attributes.fill, undefined);
});

test("charts: hover or tap on a day shows its value under the chart; leaving goes back to the last day", () => {
  const root = fakeRoot();
  const snapshot = sampleSnapshot({ now: NOW });
  render(snapshot, root, NOW, ALL);
  const readouts = root.findAll((e) => e.className === "readout");
  assert.equal(readouts.length, 2);
  const newest = snapshot.days.list[0];
  const oldest = snapshot.days.list[29];
  assert.equal(readouts[0].textContent, `${newest.date} ${money(newest.endEquity)}`);
  const [line, bars] = charts(root);
  const hits = line.findAll((e) => e.className === "hit");
  assert.equal(hits.length, 30);
  hits[0].fire("pointerenter");
  assert.equal(readouts[0].textContent, `${oldest.date} ${money(oldest.endEquity)}`);
  line.fire("pointerleave");
  assert.equal(readouts[0].textContent, `${newest.date} ${money(newest.endEquity)}`);
  bars.findAll((e) => e.className === "hit")[0].fire("click");
  assert.equal(readouts[1].textContent, `${oldest.date} ${signedMoney(oldest.realizedPnL)}`);
  // Each day also carries a title, for a plain hover tooltip.
  assert.ok(hits[0].findAll((e) => e.tagName === "title")[0].textContent.startsWith(oldest.date));
});

test("charts: with fewer than two days, a line of text instead of an empty chart", () => {
  for (const n of [0, 1]) {
    const snapshot = sampleSnapshot({ now: NOW });
    snapshot.days.list = snapshot.days.list.slice(0, n);
    const root = fakeRoot();
    render(snapshot, root, NOW);
    assert.equal(charts(root).length, 0);
    assert.equal(root.findAll((e) => e.textContent === "데이터가 쌓이면 표시됩니다").length, 2);
  }
  const live = fakeRoot();
  render(sampleSnapshot({ now: NOW, live: true }), live, NOW);
  assert.equal(live.findAll((e) => e.textContent === "데이터가 쌓이면 표시됩니다").length, 2);
});

test("charts: round ticks, and the days in date order with missing values left out", () => {
  assert.deepEqual(niceTicks(9990000, 10060000, 4).ticks, [9980000, 10000000, 10020000, 10040000, 10060000]);
  assert.deepEqual(niceTicks(-10500, 13730, 4).ticks, [-20000, -10000, 0, 10000, 20000]);
  assert.ok(niceTicks(5, 5).ticks.length >= 2);
  assert.deepEqual(
    chartSeries([{ date: "2026-12-17", endEquity: 3 }, { date: "2026-12-16", endEquity: null }, { date: "2026-12-15", endEquity: 1 }], "endEquity"),
    [{ date: "2026-12-15", value: 1 }, { date: "2026-12-17", value: 3 }],
  );
});

test("render: on a wide screen two label | value pairs share a row; on a phone one, and the holdings' results come next to the stock", () => {
  const wide = fakeRoot(900);
  render(sampleSnapshot({ now: NOW }), wide, NOW);
  const market = sectionOf(wide, "Market");
  assert.equal(market.findAll((e) => e.tagName === "TR").length, 3); // 6 pairs, 2 to a row
  const wideHeads = sectionOf(wide, "Holdings").findAll((e) => e.tagName === "TH" && e.attributes.scope === "col").map((e) => e.textContent);
  assert.deepEqual(wideHeads, ["종목", "보유수량", "평균단가", "현재가", "평가금액", "평가손익", "수익률(%)"]);

  const phone = fakeRoot(360);
  render(sampleSnapshot({ now: NOW }), phone, NOW);
  const market2 = sectionOf(phone, "Market");
  assert.equal(market2.findAll((e) => e.tagName === "TR").length, 6);
  const phoneHeads = sectionOf(phone, "Holdings").findAll((e) => e.tagName === "TH" && e.attributes.scope === "col").map((e) => e.textContent);
  assert.deepEqual(phoneHeads, ["종목", "평가손익", "수익률(%)", "평가금액", "보유수량", "평균단가", "현재가"]);
  const row = phone.findAll((e) => e.tagName === "TR" && e.textContent.startsWith("예시전자"))[0];
  assert.deepEqual(row.childNodes.map((c) => c.textContent).slice(1), ["+5,000원", "+1.00%", "505,000원", "10", "50,000", "50,500"]);
});

test("render: an odd last pair spans the rest of its row, so every row has the same cells", () => {
  const root = fakeRoot(900);
  const snapshot = sampleSnapshot({ now: NOW });
  delete snapshot.session.regularOpen; // 5 pairs
  render(snapshot, root, NOW);
  const account = sectionOf(root, "Market").findAll((e) => e.tagName === "TABLE" && e.className === "kv")[0];
  const rows = account.findAll((e) => e.tagName === "TR");
  const width = (tr) => tr.childNodes.reduce((n, c) => n + Number(c.attributes.colspan || 1), 0);
  assert.ok(rows.every((tr) => width(tr) === 4));
  assert.ok(rows.some((tr) => tr.childNodes.length === 2));
});

test("charts: the two charts follow each other to the same day, and the arrow keys move it", () => {
  const root = fakeRoot();
  const snapshot = sampleSnapshot({ now: NOW });
  render(snapshot, root, NOW, ALL);
  const list = snapshot.days.list; // newest first
  const readouts = root.findAll((e) => e.className === "readout");
  const [line, bars] = charts(root);
  assert.equal(line.attributes.tabindex, "0");
  line.findAll((e) => e.className === "hit")[0].fire("pointerenter");
  assert.equal(readouts[1].textContent, `${list[29].date} ${signedMoney(list[29].realizedPnL)}`, "the bars follow the line");
  const on = () => bars.findAll((e) => e.tagName === "rect" && /\bon\b/.test(e.className));
  assert.equal(on().length, 1, "one bar is marked");
  // Keys: End goes to the last day, ArrowLeft one day back, Home to the first.
  const key = (target, k) => { for (const f of target.listeners.keydown) f({ key: k, preventDefault() {} }); };
  key(bars, "End");
  assert.equal(readouts[0].textContent, `${list[0].date} ${money(list[0].endEquity)}`);
  key(bars, "ArrowLeft");
  assert.equal(readouts[1].textContent, `${list[1].date} ${signedMoney(list[1].realizedPnL)}`);
  assert.equal(readouts[0].textContent, `${list[1].date} ${money(list[1].endEquity)}`);
  key(bars, "Home");
  assert.equal(readouts[1].textContent, `${list[29].date} ${signedMoney(list[29].realizedPnL)}`);
  key(bars, "ArrowLeft"); // stays on the first day
  assert.equal(readouts[1].textContent, `${list[29].date} ${signedMoney(list[29].realizedPnL)}`);
  assert.equal(on().length, 1);
});

test("render: the server line says its state first; a stale or stopped one says why in a line of its own", () => {
  const ok = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 2 }), ok, NOW);
  assert.equal(ok.findAll((e) => e.className === "fresh-state")[0].textContent, "Server OK");
  assert.equal(ok.findAll((e) => e.className === "fresh-explain").length, 0);
  const stopped = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 1, stopping: true }), stopped, NOW);
  assert.equal(stopped.findAll((e) => e.className === "fresh-state")[0].textContent, "Server stopped");
  assert.match(stopped.findAll((e) => e.className === "fresh-explain")[0].textContent, /마지막 업데이트/);
});

// ---- The interactions ----------------------------------------------------------

const click = (node) => node.fire("click");
const key = (target, k) => { for (const f of target.listeners.keydown || []) f({ key: k, preventDefault() {} }); };
const rowsOf = (root, title) => sectionOf(root, title).findAll((e) => e.tagName === "TR" && e.attributes["data-symbol"]);

test("pick: a stock picked in any table is marked in holdings, orders, fills and the timeline; again or Esc clears it", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const orderRows = rowsOf(root, "Orders");
  const pick = orderRows[1].findAll((e) => e.tagName === "BUTTON" && e.className === "pick")[0]; // 예시바이오 000003
  assert.equal(pick.attributes["aria-pressed"], "false");
  click(pick);
  assert.equal(root.viewState.symbol, "000003");
  const picked = (title) => rowsOf(root, title).filter((r) => has(r, "picked")).length;
  const dimmed = (title) => rowsOf(root, title).filter((r) => has(r, "dim")).length;
  assert.equal(picked("Orders"), 2);
  assert.equal(dimmed("Orders"), 2);
  assert.equal(picked("Fills"), 2);
  assert.equal(picked("Holdings"), 0);
  assert.equal(dimmed("Holdings"), 1);
  assert.equal(pick.attributes["aria-pressed"], "true");
  const marks = rulerOf(root).findAll((e) => e.tagName === "g");
  assert.equal(marks.filter((m) => has(m, "picked")).length, 4);
  // The line above the tables says what the stock did today, with a button to clear it.
  const selection = root.findAll((e) => e.className === "selection")[0];
  assert.equal(selection.attributes.hidden, undefined);
  assert.match(selection.textContent, /예시바이오000003주문 2건 · 체결 2건 · 보유 없음/);
  // The choice survives a refresh (the page hands viewState back).
  const again = fakeRoot();
  render(sampleSnapshot({ now: NOW }), again, NOW, { state: root.viewState });
  assert.equal(rowsOf(again, "Fills").filter((r) => has(r, "picked")).length, 2);
  // Picking it again clears it; so does Esc (clearPick).
  click(pick);
  assert.equal(root.viewState.symbol, null);
  assert.equal(rowsOf(root, "Orders").filter((r) => has(r, "dim")).length, 0);
  assert.equal(again.clearPick(), true);
  assert.equal(again.clearPick(), false);
});

test("timeline: the day from the opening to the close, orders above and fills below, now marked; keys move and Enter picks", () => {
  const snapshot = sampleSnapshot({ now: NOW });
  assert.deepEqual(dayEvents(snapshot).map((e) => `${e.kind} ${e.t}`), ["order 556", "fill 557", "order 562", "fill 563", "order 571", "order 591", "fill 592"]);
  assert.equal(minuteOf("2026-12-18T09:16:00+09:00"), 556);
  const root = fakeRoot(1000);
  render(snapshot, root, NOW);
  const ruler = rulerOf(root);
  assert.equal(ruler.attributes.tabindex, "0");
  const marks = ruler.findAll((e) => e.tagName === "g");
  assert.equal(marks.length, 7);
  assert.equal(marks.filter((m) => has(m, "open")).length, 1, "the lapsed order is hollow");
  assert.equal(marks.filter((m) => has(m, "sell")).length, 2);
  assert.ok(ruler.textContent.includes("지금 10:10"));
  assert.ok(ruler.textContent.includes("09:00") && ruler.textContent.includes("15:30"));
  const readout = root.findAll((e) => /ruler-readout/.test(e.className))[0];
  assert.match(readout.textContent, /^09:52 체결 · 매도 예시바이오 000003 5주 × 20,900 = 104,500원 · 실현손익 \+4,321원$/);
  key(ruler, "Home");
  assert.match(readout.textContent, /^09:16 주문 · 매수 예시전자 000001 10주 시장가 · 체결 · 가상$/);
  // Pointing at a moment lights its row in the table.
  const lit = () => root.findAll((e) => e.tagName === "TR" && has(e, "lit")).map((r) => r.textContent);
  assert.equal(lit().length, 1);
  assert.ok(lit()[0].startsWith("09:16"));
  key(ruler, "ArrowRight");
  assert.ok(lit()[0].startsWith("09:17"));
  key(ruler, "Enter");
  assert.equal(root.viewState.symbol, "000001");
  // Hit areas share the space between close moments, so each can be pointed at.
  const hits = ruler.findAll((e) => e.className === "hit");
  assert.equal(hits.length, 7);
  for (let i = 1; i < hits.length; i++) assert.ok(Number(hits[i].attributes.x) >= Number(hits[i - 1].attributes.x) + Number(hits[i - 1].attributes.width) - 0.2);
});

test("일별 손익: the newest 10 days first; 20 and all on request, with the sums over what is shown", () => {
  const snapshot = sampleSnapshot({ now: NOW });
  const root = fakeRoot();
  render(snapshot, root, NOW);
  assert.equal(DEFAULT_RANGE, 10);
  const days = sectionOf(root, "Daily P&L");
  const dateRows = () => days.findAll((e) => e.tagName === "TR" && !has(e, "detail") && e.findAll((b) => b.className === "disclose").length);
  assert.equal(dateRows().length, 10);
  assert.equal(charts(root)[0].findAll((e) => e.tagName === "polyline")[0].attributes.points.split(" ").length, 10);
  const sums = scopeDays(snapshot.days.list, 10);
  assert.ok(days.textContent.includes(`최근 10일 실현손익 ${signedMoney(sums.realized)}`));
  const buttons = days.findAll((e) => e.tagName === "BUTTON" && "aria-pressed" in e.attributes);
  assert.deepEqual(buttons.map((b) => b.textContent), ["10일", "20일", "전체 30일"]);
  click(buttons[2]);
  assert.equal(dateRows().length, 30);
  assert.equal(buttons[2].attributes["aria-pressed"], "true");
  assert.equal(buttons[0].attributes["aria-pressed"], "false");
  assert.ok(days.textContent.includes(`전체 30일 실현손익 ${signedMoney(scopeDays(snapshot.days.list, 0).realized)}`));
  assert.equal(root.viewState.range, 0);
  // Sums reconcile with the rows.
  const all = scopeDays(snapshot.days.list, 0);
  assert.equal(all.realized, snapshot.days.list.reduce((n, d) => n + d.realizedPnL, 0));
  assert.equal(all.wins + all.losses, snapshot.days.list.filter((d) => d.realizedPnL !== 0).length);
});

test("일별 손익: a day opens to its details; a chart's click or Enter opens it too; sorting keeps it open", () => {
  const snapshot = sampleSnapshot({ now: NOW });
  const root = fakeRoot();
  render(snapshot, root, NOW);
  const days = sectionOf(root, "Daily P&L");
  const newest = snapshot.days.list[0];
  const toggle = days.findAll((e) => e.className === "disclose")[0];
  assert.equal(toggle.textContent, newest.date);
  assert.equal(toggle.attributes["aria-expanded"], "false");
  const detail = () => days.findAll((e) => e.attributes.id === `day-${newest.date}`)[0];
  assert.equal(detail().attributes.hidden, "");
  click(toggle);
  assert.equal(toggle.attributes["aria-expanded"], "true");
  assert.equal(detail().attributes.hidden, undefined);
  for (const word of ["주문", "체결", "미체결", "거부", "수수료", "세금", "시작 평가금액", "마감 평가금액", "레시피"]) assert.ok(detail().textContent.includes(word), word);
  assert.deepEqual(root.viewState.open, [newest.date]);
  // Sort by 실현손익 (largest loss last, then reversed): the open day stays open.
  const sort = days.findAll((e) => e.className === "sort").find((b) => b.textContent.startsWith("실현손익"));
  click(sort);
  const th = sort.ownerDocument && days.findAll((e) => e.tagName === "TH" && e.attributes["aria-sort"]);
  assert.equal(th.length, 1);
  assert.equal(th[0].attributes["aria-sort"], "descending");
  const values = days.findAll((e) => e.tagName === "TR" && !has(e, "detail")).slice(1).map((r) => r.childNodes[1].textContent);
  const nums = values.map((v) => Number(v.replace(/[^\d-]/g, "")));
  assert.ok(nums.every((n, i) => i === 0 || n <= nums[i - 1]), values.join(" "));
  assert.equal(detail().attributes.hidden, undefined, "still open after sorting");
  click(sort);
  assert.equal(days.findAll((e) => e.tagName === "TH" && e.attributes["aria-sort"])[0].attributes["aria-sort"], "ascending");
  // A click on a bar opens that day.
  const second = snapshot.days.list[1];
  const bars = charts(root)[1];
  const hits = bars.findAll((e) => e.className === "hit");
  click(hits[hits.length - 2]);
  assert.ok(root.viewState.open.includes(second.date));
});

test("changes: after a refresh what is new is said in words and marked; the same file again says so", () => {
  const before = sampleSnapshot({ now: NOW, minutesOld: 7 });
  const after = nextSampleSnapshot(before, 1);
  const change = changes(before, after);
  assert.equal(change.same, false);
  assert.equal(change.orders.size, 1);
  assert.equal(change.fills.size, 1);
  assert.equal(change.holdings.size, 1);
  assert.equal(change.prices.size, 1);
  assert.equal(change.realized, -45);
  assert.equal(changesText(change, "10:10"), "10:10 확인 · 지난 업데이트 이후 새 주문 1건 · 새 체결 1건 · 새 보유 종목 1 · 당일 실현손익 -45원 · 현재가 변동 1종목");
  assert.equal(changesText(changes(after, after), "10:11"), "10:11 확인 · 새 업데이트 없음");
  assert.equal(changes(null, after), null);

  const root = fakeRoot();
  render(after, root, NOW, { previous: before });
  const line = root.findAll((e) => /\bchanges\b/.test(e.className))[0];
  assert.match(line.textContent, /새 주문 1건 · 새 체결 1건/);
  assert.equal(line.attributes.role, "status");
  const fresh = root.findAll((e) => e.tagName === "TR" && has(e, "new"));
  assert.equal(fresh.length, 3, "the new order, the new fill and the new holding");
  assert.ok(root.findAll((e) => e.className === "new-tag").every((e) => e.textContent === " 새로"));
  assert.ok(root.findAll((e) => has(e, "figure") && has(e, "changed")).length >= 2);
  // An order whose state moved is marked as changed ("바뀜").
  const moved = structuredClone(before);
  moved.generatedAt = after.generatedAt;
  moved.orders[2].outcome = "filled";
  const root2 = fakeRoot();
  render(moved, root2, NOW, { previous: before });
  assert.ok(root2.textContent.includes("상태가 바뀐 주문 1건"));
  assert.equal(root2.findAll((e) => e.className === "new-tag")[0].textContent, " 바뀜");
  // First load: nothing is compared, nothing marked.
  const first = fakeRoot();
  render(after, first, NOW);
  assert.equal(first.findAll((e) => /\bchanges\b/.test(e.className)).length, 0);
  assert.equal(first.findAll((e) => has(e, "new")).length, 0);
});

test("figures: the holdings add up; the server's details fold out and stay folded out over a refresh", () => {
  assert.deepEqual(holdingsTotal([{ quantity: 10, averagePrice: 50000, lastPrice: 50500 }, { quantity: 1, averagePrice: 100, lastPrice: null }]), { value: 505000, profit: 5000, percent: 1 });
  assert.deepEqual(holdingsTotal([]), { value: null, profit: null, percent: null });
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const figures = root.findAll((e) => has(e, "figure")).map((e) => e.textContent);
  assert.deepEqual(figures, ["당일 실현손익 (수수료·세금 차감 후)+4,321원", "평가손익 +1.00%+5,000원", "평가금액 1종목505,000원", "예수금9,001,234원", "주문 · 체결4건 · 3건"]);
  const more = root.findAll((e) => e.attributes["aria-controls"] === "server-more")[0];
  const panel = root.findAll((e) => e.attributes.id === "server-more")[0];
  assert.equal(panel.attributes.hidden, "");
  assert.ok(panel.textContent.includes("버전 0.0.0-example (0000000)"));
  click(more);
  assert.equal(panel.attributes.hidden, undefined);
  assert.equal(more.attributes["aria-expanded"], "true");
  const again = fakeRoot();
  render(sampleSnapshot({ now: NOW }), again, NOW, { state: root.viewState });
  assert.equal(again.findAll((e) => e.attributes.id === "server-more")[0].attributes.hidden, undefined);
  // Real orders: no realized figure in the file, and it says so instead of 0, and notes dividends are not in realized P&L (docs/holding-period.md 5.6).
  const live = fakeRoot();
  render(sampleSnapshot({ now: NOW, live: true }), live, NOW);
  assert.ok(live.findAll((e) => has(e, "figure-value"))[0].textContent === "확인 불가");
  assert.ok(live.findAll((e) => has(e, "figure"))[0].textContent.includes("배당은 실현손익에 없음"));
});

test("holdings: the columns sort, the choice is kept", () => {
  const snapshot = nextSampleSnapshot(sampleSnapshot({ now: NOW }), 1);
  const root = fakeRoot(900);
  render(snapshot, root, NOW);
  const names = () => rowsOf(root, "Holdings").map((r) => r.childNodes[0].textContent);
  assert.deepEqual(names(), ["예시전자000001", "예시화학1000101"]);
  const sort = sectionOf(root, "Holdings").findAll((e) => e.className === "sort").find((b) => b.textContent === "평가금액");
  click(sort); // descending first
  assert.deepEqual(names(), ["예시전자000001", "예시화학1000101"]);
  click(sort);
  assert.deepEqual(names(), ["예시화학1000101", "예시전자000001"]);
  assert.deepEqual(root.viewState.holdingSort, { key: "value", dir: "asc" });
});

test("holdings: a multi-day holding adds 보유 방식, 매수일, 보유일수 and 전일종가, a halt says 매도 불가, and the overnight line shows the limits", () => {
  const root = fakeRoot(900);
  const snapshot = sampleSnapshot({ now: NOW });
  snapshot.account.positions.push({
    symbol: "000005", name: "예시중공업", quantity: 20, averagePrice: 10000, lastPrice: 9500,
    boughtOn: "2026-12-14", daysHeld: 3, holding: "days", recipeSha: "aaaaaaaaaaaa", previousClose: 9800, daysWithoutBar: 2,
  });
  snapshot.account.overnight = { positions: 1, amount: 190000, percentOfEquity: 1.9, limitPercent: 100, heldPositions: 2, heldPositionsLimit: 30, positionWeightLimitPercent: 10 };
  render(snapshot, root, NOW);
  const heads = sectionOf(root, "Holdings").findAll((e) => e.tagName === "TH" && e.attributes.scope === "col").map((e) => e.textContent);
  assert.deepEqual(heads, ["종목", "보유수량", "평균단가", "현재가", "평가금액", "평가손익", "수익률(%)", "보유 방식", "매수일", "보유일수", "전일종가"]);
  const row = root.findAll((e) => e.tagName === "TR" && e.textContent.startsWith("예시중공업"))[0];
  assert.deepEqual(row.childNodes.map((c) => c.textContent).slice(7), ["기간 보유 · 거래정지 2일째 · 매도 불가", "2026-12-14", "3일", "9,800"]);
  const same = root.findAll((e) => e.tagName === "TR" && e.textContent.startsWith("예시전자"))[0];
  assert.deepEqual(same.childNodes.map((c) => c.textContent).slice(7), ["당일", "-", "-", "-"]);
  const line = sectionOf(root, "Holdings").findAll((e) => e.tagName === "P" && e.textContent.startsWith("익일 이월 보유"))[0];
  assert.equal(line.textContent, "익일 이월 보유 1종목 · 평가금액 190,000원 (총평가금액의 1.90% · 한도 100%) · 보유 종목 수 2/30 · 종목당 비중 한도 10%");
  assert.equal(holdingStyleText({ holding: "open" }), "기한 없음");

  // Same-day holdings only: the columns and the line are as before.
  const plain = fakeRoot(900);
  render(sampleSnapshot({ now: NOW }), plain, NOW);
  assert.equal(sectionOf(plain, "Holdings").findAll((e) => e.tagName === "TH" && e.attributes.scope === "col").length, 7);
  assert.equal(sectionOf(plain, "Holdings").findAll((e) => e.tagName === "P" && e.textContent.startsWith("익일 이월 보유")).length, 0);
});
