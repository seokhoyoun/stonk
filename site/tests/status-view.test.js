import { test } from "node:test";
import assert from "node:assert/strict";
import { freshness, modeSummary, money, signedMoney, render, valuation, percentText, niceTicks, chartSeries } from "../status-view.js";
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

test("render: the mode comes first, then freshness, holdings, orders, fills, days, and market and recipe last", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 2 }), root, NOW);
  const first = root.childNodes[0];
  assert.match(first.className, /mode-dryrun/);
  assert.match(first.textContent, /가상 체결 \(DryRun\)/);
  assert.match(root.childNodes[1].className, /fresh-fresh/);
  const text = root.textContent;
  const headings = root.findAll((e) => e.tagName === "H2").map((e) => e.textContent);
  assert.deepEqual(headings, ["보유 종목", "당일 주문 내역", "당일 체결 내역", "일별 손익", "시장 정보", "레시피"]);
  // Today's realized result is the first value after the account kind, set a step larger.
  const key = root.findAll((e) => e.tagName === "TD" && /\bkey\b/.test(e.className));
  assert.equal(key.length, 1);
  assert.equal(key[0].textContent, "+4,321원");
  assert.ok(text.includes("example-orb-0001"));
  assert.ok(text.includes("가상 체결 결과입니다"));
  assert.ok(text.includes("최근 업데이트: 2분 전"));
  assert.ok(text.includes("서버 정상"));
});

test("render: real orders and a stale snapshot are marked plainly", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 95, live: true }), root, NOW);
  assert.match(root.childNodes[0].className, /mode-live/);
  assert.match(root.childNodes[0].textContent, /실제 주문/);
  assert.match(root.childNodes[1].className, /fresh-stale/);
  assert.match(root.childNodes[1].textContent, /서버 응답 없음: 95분째 업데이트 없음/);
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

test("render: 시장 정보, 레시피 and 보유 종목 are label | value tables; every table is a full grid", () => {
  const root = fakeRoot();
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const sections = root.findAll((e) => e.tagName === "SECTION");
  for (const title of ["시장 정보", "레시피", "보유 종목"]) {
    const s = sections.find((e) => e.childNodes[0].textContent === title);
    assert.ok(s, title);
    const kv = s.findAll((e) => e.tagName === "TABLE" && e.className === "kv");
    assert.equal(kv.length, 1, title);
    assert.ok(kv[0].findAll((e) => e.tagName === "TH" && e.attributes.scope === "row").length >= 3, title);
  }
  const text = root.textContent;
  for (const label of ["장 상태", "개장 여부", "개장일", "정규장 시간", "신규 매수 마감", "장 마감 전 일괄 청산", "적용 여부", "적용 중", "레시피 ID", "전략 유형", "설정값", "유효 기간", "생성 일시", "기준일", "예수금", "당일 실현손익 (수수료·세금 차감 후)", "최근 시세 수신"]) {
    assert.ok(text.includes(label), label);
  }
  // No dl lists are left: every label and value is a table cell.
  assert.equal(root.findAll((e) => e.tagName === "DL").length, 0);
  assert.equal(root.findAll((e) => e.tagName === "TABLE" && e.className !== "kv" && e.className !== "grid").length, 0);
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
  render(snapshot, root, NOW);
  const plots = root.findAll((e) => e.tagName === "svg");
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
  render(snapshot, root, NOW);
  const readouts = root.findAll((e) => e.className === "readout");
  assert.equal(readouts.length, 2);
  const newest = snapshot.days.list[0];
  const oldest = snapshot.days.list[29];
  assert.equal(readouts[0].textContent, `${newest.date} ${money(newest.endEquity)}`);
  const [line, bars] = root.findAll((e) => e.tagName === "svg");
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
    assert.equal(root.findAll((e) => e.tagName === "svg").length, 0);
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
  const market = wide.findAll((e) => e.tagName === "SECTION").find((e) => e.childNodes[0].textContent === "시장 정보");
  assert.equal(market.findAll((e) => e.tagName === "TR").length, 3); // 6 pairs, 2 to a row
  const wideHeads = wide.findAll((e) => e.tagName === "TH" && e.attributes.scope === "col").slice(0, 7).map((e) => e.textContent);
  assert.deepEqual(wideHeads, ["종목", "보유수량", "평균단가", "현재가", "평가금액", "평가손익", "수익률(%)"]);

  const phone = fakeRoot(360);
  render(sampleSnapshot({ now: NOW }), phone, NOW);
  const market2 = phone.findAll((e) => e.tagName === "SECTION").find((e) => e.childNodes[0].textContent === "시장 정보");
  assert.equal(market2.findAll((e) => e.tagName === "TR").length, 6);
  const phoneHeads = phone.findAll((e) => e.tagName === "TH" && e.attributes.scope === "col").slice(0, 7).map((e) => e.textContent);
  assert.deepEqual(phoneHeads, ["종목", "평가손익", "수익률(%)", "평가금액", "보유수량", "평균단가", "현재가"]);
  const row = phone.findAll((e) => e.tagName === "TR" && e.textContent.startsWith("예시전자"))[0];
  assert.deepEqual(row.childNodes.map((c) => c.textContent).slice(1), ["+5,000원", "+1.00%", "505,000원", "10", "50,000", "50,500"]);
});

test("render: an odd last pair spans the rest of its row, so every row has the same cells", () => {
  const root = fakeRoot(900);
  render(sampleSnapshot({ now: NOW }), root, NOW);
  const account = root.findAll((e) => e.tagName === "TABLE" && e.className === "kv")[0];
  const rows = account.findAll((e) => e.tagName === "TR");
  const width = (tr) => tr.childNodes.reduce((n, c) => n + Number(c.attributes.colspan || 1), 0);
  assert.ok(rows.every((tr) => width(tr) === 4));
  assert.ok(rows.some((tr) => tr.childNodes.length === 2));
});

test("charts: the two charts follow each other to the same day, and the arrow keys move it", () => {
  const root = fakeRoot();
  const snapshot = sampleSnapshot({ now: NOW });
  render(snapshot, root, NOW);
  const list = snapshot.days.list; // newest first
  const readouts = root.findAll((e) => e.className === "readout");
  const [line, bars] = root.findAll((e) => e.tagName === "svg");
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
  assert.equal(ok.findAll((e) => e.className === "fresh-state")[0].textContent, "서버 정상");
  assert.equal(ok.findAll((e) => e.className === "fresh-explain").length, 0);
  const stopped = fakeRoot();
  render(sampleSnapshot({ now: NOW, minutesOld: 1, stopping: true }), stopped, NOW);
  assert.equal(stopped.findAll((e) => e.className === "fresh-state")[0].textContent, "프로그램 종료");
  assert.match(stopped.findAll((e) => e.className === "fresh-explain")[0].textContent, /마지막 업데이트/);
});
