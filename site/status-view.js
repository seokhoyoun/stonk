// Turns a decrypted status snapshot into the page (docs/dashboard.md).
// Every value from the file goes into the page as text (textContent), never as HTML.
// The two charts are inline SVG drawn here (no library); the page's CSP stays as it is.

export const PHASES = {
  "before-open": "장 시작 전",
  open: "장중",
  "after-close": "장 마감",
  "closed-day": "휴장",
  unknown: "확인 불가 (장 운영 정보 미수신)",
};

export const CALENDAR = { open: "개장일", closed: "휴장일", unknown: "확인 불가" };

export const SIDES = { Buy: "매수", Sell: "매도" };
export const PURPOSES = { Signal: "전략 신호", Flatten: "장 마감 전 청산" };
export const OUTCOMES = {
  // virtual
  waiting: "대기",
  filled: "체결",
  lapsed: "미체결 (취소)",
  refused: "거부",
  // real order records
  Intended: "전송 중",
  NotSent: "미전송",
  Refused: "증권사 거부",
  Open: "미체결",
  Filled: "체결",
  Canceled: "취소",
  Rejected: "거부",
  Unknown: "확인 불가",
  NotCreated: "주문 생성 안 됨",
};

/** Korean names for a recipe's rule type (docs/recipes.md); the raw name stays next to it. */
export const RULE_TYPES = {
  "opening-range-breakout": "장 초반 고가 돌파",
  "oversold-rebound": "과매도 반등",
  "no-trade": "매매 안 함",
};

/** Korean names for a recipe's numbers (docs/recipes.md); the raw name stays next to it. */
export const NUMBER_LABELS = {
  rangeMinutes: "구간(분)",
  takeProfitPercent: "익절(%)",
  stopLossPercent: "손절(%)",
  exitByMinute: "청산 시각(장 시작 후 분)",
  dropPercent: "하락폭(%)",
  reboundPercent: "반등폭(%)",
};

const label = (table, value) => (value in table ? table[value] : String(value ?? "-"));

/** A number from the file, or null when it is missing or not a number. */
function num(value) {
  if (value === null || value === undefined || value === "") return null;
  const n = Number(value);
  return Number.isFinite(n) ? n : null;
}

/**
 * How old the snapshot is, and whether that is too old. The worker writes one at least
 * every intervalSeconds; the publisher runs every 5 minutes and the file's host caches
 * for up to about 5 minutes, so a snapshot is called stale after 2 intervals + 10 minutes.
 */
export function freshness(snapshot, now = new Date()) {
  const generated = new Date(snapshot.generatedAt);
  if (Number.isNaN(generated.getTime())) {
    return { state: "unknown", ageMinutes: null, staleAfterMinutes: null, text: "확인 불가" };
  }
  const interval = Number.isFinite(snapshot.intervalSeconds) && snapshot.intervalSeconds > 0 ? snapshot.intervalSeconds : 300;
  const staleAfterMinutes = Math.round((2 * interval) / 60 + 10);
  const ageMinutes = Math.floor((now.getTime() - generated.getTime()) / 60000);
  let state = ageMinutes > staleAfterMinutes ? "stale" : "fresh";
  if (snapshot.trigger === "stopping") state = "stopped";
  let text;
  if (ageMinutes < -2) text = "이 기기의 시계보다 앞선 시각 (기기 시계를 확인해 주세요)";
  else if (ageMinutes < 1) text = "방금 전";
  else if (ageMinutes < 60) text = `${ageMinutes}분 전`;
  else if (ageMinutes < 48 * 60) text = `${Math.floor(ageMinutes / 60)}시간 ${ageMinutes % 60}분 전`;
  else text = `${Math.floor(ageMinutes / 1440)}일 전`;
  return { state, ageMinutes, staleAfterMinutes, text };
}

const won = new Intl.NumberFormat("ko-KR", { maximumFractionDigits: 0 });
const price = new Intl.NumberFormat("ko-KR", { maximumFractionDigits: 2 });

export function money(value) {
  const n = num(value);
  return n === null ? "-" : `${won.format(Math.round(n))}원`;
}

export function signedMoney(value) {
  const n = num(value);
  if (n === null) return "-";
  const r = Math.round(n);
  return `${r > 0 ? "+" : ""}${won.format(r)}원`;
}

export function priceText(value) {
  const n = num(value);
  return n === null ? "-" : price.format(n);
}

export function tone(value) {
  const n = num(value);
  if (n === null || n === 0) return "";
  return n > 0 ? "up" : "down";
}

/** "2026-12-18T10:05:00+09:00" -> "12-18 10:05" in the market's own clock (the text as written). */
export function marketClock(value) {
  if (typeof value !== "string") return "-";
  const m = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(value);
  return m ? `${m[2]}-${m[3]} ${m[4]}:${m[5]}` : value;
}

/**
 * A holding's valuation, worked out here from quantity, average price and current price
 * (before costs). All null when the current price is unknown.
 */
export function valuation(position) {
  const quantity = num(position.quantity);
  const average = num(position.averagePrice);
  const last = num(position.lastPrice);
  if (quantity === null || last === null || last <= 0) return { value: null, profit: null, percent: null };
  const value = quantity * last;
  if (average === null || average <= 0) return { value, profit: null, percent: null };
  return { value, profit: value - quantity * average, percent: ((last - average) / average) * 100 };
}

export function percentText(value) {
  const n = num(value);
  if (n === null) return "-";
  const r = Math.round(n * 100) / 100;
  return `${r > 0 ? "+" : ""}${r.toFixed(2)}%`;
}

/** The mode line: the first, largest thing on the page. */
export function modeSummary(snapshot) {
  const mode = snapshot.mode || {};
  if (mode.dryRun !== false) {
    return {
      kind: "dryrun",
      title: "가상 체결 (DryRun)",
      detail: "주문을 증권사로 전송하지 않고, 실제 분봉 시세로 가상 체결합니다.",
    };
  }
  return {
    kind: "live",
    title: "실제 주문",
    detail: "DryRun 꺼짐. 주문이 실제 계좌로 전송됩니다.",
  };
}

// ---- Charts (numbers only; drawing is further down) -------------------------

/** About `count` round tick values covering min..max (steps of 1, 2 or 5 x 10^k). */
export function niceTicks(min, max, count = 4) {
  if (!Number.isFinite(min) || !Number.isFinite(max)) return { ticks: [], step: 0 };
  if (min === max) {
    const pad = Math.abs(min) * 0.001 || 1;
    min -= pad;
    max += pad;
  }
  const raw = (max - min) / count;
  const magnitude = 10 ** Math.floor(Math.log10(raw));
  const step = [1, 2, 5, 10].map((m) => m * magnitude).find((s) => s >= raw * 0.999);
  const ticks = [];
  for (let i = Math.floor(min / step); i <= Math.ceil(max / step); i++) ticks.push(i * step);
  return { ticks, step };
}

/** Axis labels: in 만원 once values reach 100,000, otherwise in 원; decimals only as the step needs. */
export function axisFormat(values, step) {
  const big = Math.max(...values.map((v) => Math.abs(v))) >= 100000;
  if (!big) return { unit: "원", format: (v) => won.format(Math.round(v)) };
  const decimals = step >= 10000 ? 0 : Math.min(2, Math.ceil(-Math.log10(step / 10000)));
  const f = new Intl.NumberFormat("ko-KR", { minimumFractionDigits: decimals, maximumFractionDigits: decimals });
  return { unit: "만원", format: (v) => f.format(v / 10000) };
}

/** The days list (newest first in the file) as chart points, oldest first; days without the value are left out. */
export function chartSeries(list, field) {
  return (list || [])
    .slice()
    .reverse()
    .map((d) => ({ date: String(d.date ?? "-"), value: num(d[field]) }))
    .filter((p) => p.value !== null);
}

// ---- DOM -------------------------------------------------------------------

function el(doc, tag, attrs, ...children) {
  const node = doc.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) continue;
    if (k === "class") node.className = v;
    else node.setAttribute(k, v === true ? "" : String(v));
  }
  for (const child of children.flat()) {
    if (child === null || child === undefined || child === false) continue;
    node.append(typeof child === "string" || typeof child === "number" ? doc.createTextNode(String(child)) : child);
  }
  return node;
}

const SVG_NS = "http://www.w3.org/2000/svg";

function svg(doc, tag, attrs, ...children) {
  const node = doc.createElementNS(SVG_NS, tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v === null || v === undefined || v === false) continue;
    node.setAttribute(k, String(v));
  }
  for (const child of children.flat()) {
    if (child === null || child === undefined || child === false) continue;
    node.append(typeof child === "string" || typeof child === "number" ? doc.createTextNode(String(child)) : child);
  }
  return node;
}

function section(doc, title, ...body) {
  return el(doc, "section", null, el(doc, "h2", null, title), ...body);
}

/**
 * A label | value table: every cell bordered, the label cells light grey. rows: [label, value, class].
 * pairs: label | value pairs side by side in one row (2 on a wide screen, as a statement's summary; 1 on a phone).
 */
function kv(doc, rows, pairs = 1) {
  const list = rows.filter(Boolean);
  const lines = [];
  for (let i = 0; i < list.length; i += pairs) lines.push(list.slice(i, i + pairs));
  return el(
    doc,
    "table",
    { class: "kv", "data-pairs": pairs > 1 ? String(pairs) : null },
    el(
      doc,
      "tbody",
      null,
      lines.map((line) =>
        el(
          doc,
          "tr",
          null,
          line.map(([k, v, cls], j) => [
            el(doc, "th", { scope: "row" }, k),
            el(doc, "td", { class: cls || null, colspan: j === line.length - 1 && line.length < pairs ? String(2 * (pairs - line.length) + 1) : null }, v),
          ]).flat(),
        ),
      ),
    ),
  );
}

/**
 * headers: "label" or ["label", "num"] (a number column: right-aligned).
 * cells: a value, or [value, class]. A number column's cells are right-aligned too.
 */
function table(doc, headers, rows, empty) {
  if (!rows.length) return el(doc, "p", { class: "empty" }, empty);
  const numeric = headers.map((h) => Array.isArray(h) && h[1] === "num");
  const cls = (i, extra) => [numeric[i] ? "num" : null, extra || null].filter(Boolean).join(" ") || null;
  return el(
    doc,
    "div",
    { class: "scroll" },
    el(
      doc,
      "table",
      { class: "grid" },
      el(doc, "thead", null, el(doc, "tr", null, headers.map((h, i) => el(doc, "th", { scope: "col", class: cls(i) }, Array.isArray(h) ? h[0] : h)))),
      el(
        doc,
        "tbody",
        null,
        rows.map((cells) =>
          el(
            doc,
            "tr",
            null,
            cells.map((c, i) => (Array.isArray(c) ? el(doc, "td", { class: cls(i, c[1]) }, c[0]) : el(doc, "td", { class: cls(i) }, c))),
          ),
        ),
      ),
    ),
  );
}

/** "가상" or "실제" in words, as a table cell; real is in the warning colour. */
const kindCell = (isVirtual) => (isVirtual ? ["가상", null] : ["실제", "real"]);

/** The stock: its name (from the watchlist feed) then its code, or the code alone when no name is known. */
export function stock(doc, symbol, name) {
  const code = String(symbol ?? "-");
  return typeof name === "string" && name.trim()
    ? el(doc, "span", null, el(doc, "span", null, name.trim()), el(doc, "span", { class: "code" }, code))
    : el(doc, "span", { class: "code" }, code);
}

/** A Korean name with the raw name beside it in grey, or the raw name alone. */
function named(doc, korean, raw) {
  return korean ? el(doc, "span", null, el(doc, "span", null, korean), el(doc, "span", { class: "code" }, raw)) : el(doc, "span", null, raw);
}

/** "09:00" + 300 minutes -> "14:00"; null when the opening time is unknown. */
function clockAfter(open, minutes) {
  const m = /^(\d{2}):(\d{2})$/.exec(String(open ?? ""));
  const n = num(minutes);
  if (!m || n === null) return null;
  const total = Number(m[1]) * 60 + Number(m[2]) + n;
  return `${String(Math.floor(total / 60) % 24).padStart(2, "0")}:${String(total % 60).padStart(2, "0")}`;
}

function recipeNumbers(doc, numbers, regularOpen) {
  return el(
    doc,
    "span",
    null,
    Object.entries(numbers).map(([k, v]) => {
      const at = k === "exitByMinute" ? clockAfter(regularOpen, v) : null;
      return el(
        doc,
        "span",
        { class: "line" },
        el(doc, "span", null, `${NUMBER_LABELS[k] ?? k}: ${String(v)}${at ? ` (${at})` : ""}`),
        NUMBER_LABELS[k] ? el(doc, "span", { class: "code" }, k) : null,
      );
    }),
  );
}

/** The width to draw charts at: the status area's own width, so one SVG unit is one pixel. */
function chartWidth(root) {
  const w = Number(root.clientWidth);
  return Number.isFinite(w) && w > 0 ? Math.max(280, Math.min(880, Math.floor(w))) : 640;
}

/**
 * One chart: kind "line" (평가금액 추이) or "bars" (일별 실현손익). points: oldest first.
 * Thin lines, no fill, no animation. A hover, tap or arrow key on a day shows its value in the line under it;
 * charts given the same `link` array follow each other to the same day.
 */
export function chart(doc, { kind, title, points, width = 640, describe, link = null }) {
  const box = el(doc, "div", { class: "chart" }, el(doc, "h3", null, title));
  if (points.length < 2) {
    box.append(el(doc, "p", { class: "empty" }, "데이터가 쌓이면 표시됩니다"));
    return box;
  }

  const H = width < 480 ? 170 : 190;
  const pad = { left: 52, right: 10, top: 22, bottom: 22 };
  const plotW = width - pad.left - pad.right;
  const plotH = H - pad.top - pad.bottom;
  const values = points.map((p) => p.value);
  const lo = kind === "bars" ? Math.min(0, ...values) : Math.min(...values);
  const hi = kind === "bars" ? Math.max(0, ...values) : Math.max(...values);
  const { ticks, step } = niceTicks(lo, hi, 4);
  const yMin = ticks[0];
  const yMax = ticks[ticks.length - 1];
  const axis = axisFormat([...values, ...ticks], step);
  const band = plotW / points.length;
  const x = (i) => pad.left + band * (i + 0.5);
  const y = (v) => pad.top + plotH - ((v - yMin) / (yMax - yMin)) * plotH;
  const r1 = (v) => Math.round(v * 10) / 10;

  const last = points.length - 1;
  const graph = svg(doc, "svg", {
    class: `plot plot-${kind}`,
    width,
    height: H,
    viewBox: `0 0 ${width} ${H}`,
    role: "img",
    tabindex: "0",
    "aria-label": `${title}, ${points.length}일, 마지막 ${points[last].date} ${describe(points[last].value)}. 화살표 키로 날짜 이동`,
  });

  // y axis: unit, a few ticks and light lines across.
  graph.append(svg(doc, "text", { class: "axis", x: 0, y: 11 }, `(${axis.unit})`));
  for (const t of ticks) {
    graph.append(
      svg(doc, "line", { class: kind === "bars" && t === 0 ? "zero" : "tick", x1: pad.left, x2: width - pad.right, y1: r1(y(t)), y2: r1(y(t)) }),
      svg(doc, "text", { class: "axis", x: pad.left - 6, y: r1(y(t)) + 4, "text-anchor": "end" }, axis.format(t)),
    );
  }
  // x axis: first, middle and last day.
  const dateLabels = [[0, "start"], [last, "end"]];
  if (points.length >= 5) dateLabels.splice(1, 0, [Math.floor(last / 2), "middle"]);
  for (const [i, anchor] of dateLabels) {
    graph.append(svg(doc, "text", { class: "axis", x: r1(anchor === "start" ? x(i) - band / 2 : anchor === "end" ? x(i) + band / 2 : x(i)), y: H - 6, "text-anchor": anchor }, points[i].date.slice(5)));
  }

  const guide = svg(doc, "line", { class: "guide", x1: r1(x(last)), x2: r1(x(last)), y1: pad.top, y2: pad.top + plotH });
  graph.append(guide);
  let dot = null;
  const bars = [];
  if (kind === "line") {
    graph.append(svg(doc, "polyline", { class: "line", points: points.map((p, i) => `${r1(x(i))},${r1(y(p.value))}`).join(" ") }));
    dot = svg(doc, "circle", { class: "dot", cx: r1(x(last)), cy: r1(y(points[last].value)), r: 3 });
    graph.append(dot);
    const ly = y(points[last].value);
    graph.append(svg(doc, "text", { class: "value", x: r1(x(last)), y: r1(ly < pad.top + 14 ? ly + 16 : ly - 8), "text-anchor": "end" }, describe(points[last].value)));
  } else {
    const y0 = y(0);
    const w = Math.max(1, band * 0.6);
    points.forEach((p, i) => {
      const yv = y(p.value);
      const bar = svg(doc, "rect", { class: `bar ${tone(p.value) || "flat"}`, x: r1(x(i) - w / 2), y: r1(Math.min(y0, yv)), width: r1(w), height: r1(Math.max(p.value === 0 ? 0 : 1, Math.abs(yv - y0))) });
      bars.push(bar);
      graph.append(bar);
    });
  }

  // The readout under the chart: the last day, or the day under the pointer, finger or arrow keys.
  // It has a fixed height, so nothing below it moves when the value changes.
  const readout = el(doc, "p", { class: "readout", "aria-live": "polite" });
  let current = last;
  const show = (i, quiet = false) => {
    const p = points[i];
    const cls = kind === "bars" ? tone(p.value) : "";
    if (bars[current]) bars[current].setAttribute("class", `bar ${tone(points[current].value) || "flat"}`);
    current = i;
    if (bars[i]) bars[i].setAttribute("class", `bar ${tone(p.value) || "flat"} on`);
    readout.replaceChildren(el(doc, "span", { class: "muted" }, `${p.date} `), el(doc, "span", cls ? { class: cls } : null, describe(p.value)));
    guide.setAttribute("x1", String(r1(x(i))));
    guide.setAttribute("x2", String(r1(x(i))));
    if (dot) {
      dot.setAttribute("cx", String(r1(x(i))));
      dot.setAttribute("cy", String(r1(y(p.value))));
    }
    // The other chart follows to the same day (the two charts share their days).
    if (!quiet && link) for (const other of link) if (other !== show) other.byDate(p.date);
  };
  show.byDate = (date) => {
    const i = points.findIndex((p) => p.date === date);
    show(i >= 0 ? i : last, true);
  };
  if (link) link.push(show);
  points.forEach((p, i) => {
    const hit = svg(doc, "rect", { class: "hit", x: r1(pad.left + band * i), y: pad.top, width: r1(band), height: plotH }, svg(doc, "title", null, `${p.date} ${describe(p.value)}`));
    hit.addEventListener("pointerenter", () => show(i));
    hit.addEventListener("click", () => show(i));
    graph.append(hit);
  });
  graph.addEventListener("pointerleave", () => show(last));
  // Keyboard: Tab to the chart, then the arrow keys, Home and End move the day.
  graph.addEventListener("keydown", (event) => {
    const to = { ArrowLeft: current - 1, ArrowRight: current + 1, Home: 0, End: last }[event.key];
    if (to === undefined) return;
    event.preventDefault?.();
    show(Math.max(0, Math.min(last, to)));
  });
  show(last, true);

  box.append(el(doc, "div", { class: "chart-area" }, graph), readout);
  return box;
}

/**
 * Fills root with the snapshot. now: the time to measure the snapshot's age against.
 * The order is what the owner checks first: the mode, whether the server is alive, today's money
 * (holdings, orders, fills), the days; then the reference tables (market, recipe) at the end.
 */
export function render(snapshot, root, now = new Date()) {
  const doc = root.ownerDocument;
  const width = chartWidth(root);
  const pairs = width >= 600 ? 2 : 1; // label | value pairs per table row: two side by side on a wide screen
  root.replaceChildren();

  // 1. Mode: first and largest.
  const mode = modeSummary(snapshot);
  const killed = snapshot.mode && snapshot.mode.tradingEnabled === false;
  root.append(
    el(
      doc,
      "section",
      { class: `mode mode-${mode.kind}`, "aria-label": "매매 방식" },
      el(doc, "p", { class: "mode-title" }, mode.title),
      el(doc, "p", { class: "mode-detail" }, mode.detail),
      killed ? el(doc, "p", { class: "mode-kill" }, "매매 중지: 킬 스위치가 켜져 있습니다 (Risk:TradingEnabled=false)") : null,
    ),
  );

  // 2. Freshness: the state in words first, then how old the snapshot is.
  const fresh = freshness(snapshot, now);
  const state = {
    fresh: "서버 정상",
    stale: `서버 응답 없음: ${fresh.ageMinutes}분째 업데이트 없음`,
    stopped: "프로그램 종료",
    unknown: "업데이트 시각 확인 불가",
  }[fresh.state];
  const explain = {
    stale: `기준 ${fresh.staleAfterMinutes}분. 서버나 프로그램이 멈췄거나 업로드가 실패했을 수 있습니다.`,
    stopped: "종료하면서 남긴 마지막 업데이트입니다 (업데이트나 재시작이면 곧 다시 업데이트됩니다).",
  }[fresh.state];
  const worker = snapshot.worker || {};
  root.append(
    el(
      doc,
      "section",
      { class: `fresh fresh-${fresh.state}`, role: fresh.state === "fresh" ? null : "alert" },
      el(
        doc,
        "p",
        { class: "fresh-line" },
        el(doc, "span", { class: "fresh-state" }, state),
        el(doc, "span", { class: "fresh-age" }, `최근 업데이트: ${fresh.text}`),
        el(doc, "span", { class: "muted" }, `${marketClock(snapshot.generatedAt)} 한국 시간`),
      ),
      explain ? el(doc, "p", { class: "fresh-explain" }, explain) : null,
      el(
        doc,
        "p",
        { class: "muted small" },
        `버전 ${worker.version ?? "-"} (${String(worker.commit ?? "-").slice(0, 7)}) · 프로그램 시작 ${marketClock(worker.startedAt)}`,
      ),
    ),
  );

  // 3. Holdings: the account first (today's realized result among it), then each stock.
  const s = snapshot.session || {};
  const a = snapshot.account || {};
  const realized = num(a.realizedToday);
  // On a phone the result columns come right after the stock (as a brokerage app's 잔고 screen), so
  // they are in view without pushing the table sideways; on a wide screen the statement order.
  const col = {
    stock: "종목", quantity: ["보유수량", "num"], average: ["평균단가", "num"], last: ["현재가", "num"],
    value: ["평가금액", "num"], profit: ["평가손익", "num"], percent: ["수익률(%)", "num"],
  };
  const holdingColumns = (pairs === 1
    ? ["stock", "profit", "percent", "value", "quantity", "average", "last"]
    : ["stock", "quantity", "average", "last", "value", "profit", "percent"]
  ).map((key) => ({ key, head: col[key] }));
  root.append(
    section(
      doc,
      "보유 종목",
      a.problem ? el(doc, "p", { class: "warn note" }, a.problem) : null,
      kv(
        doc,
        [
          a.virtual
            ? ["계좌 구분", "가상 계좌 (DryRun, 실제 계좌 아님)"]
            : ["계좌 구분", "실제 계좌 (이 프로그램의 주문 기록 기준, 직접 매수한 종목 제외)", "real"],
          [el(doc, "span", null, "당일 실현손익", el(doc, "span", { class: "small" }, " (수수료·세금 차감 후)")), realized === null ? "확인 불가" : signedMoney(realized), ["num", "key", tone(realized)].filter(Boolean).join(" ")],
          a.day ? ["기준일", `${a.day}${a.dayClosed ? " (마감)" : ""}`] : null,
          num(a.cash) !== null ? ["예수금", money(a.cash), "num"] : null,
          a.lastBarTime ? ["최근 시세 수신", a.lastBarTime] : null,
        ],
        pairs,
      ),
      table(
        doc,
        holdingColumns.map((c) => c.head),
        (a.positions || []).map((p) => {
          const v = valuation(p);
          const cells = {
            stock: stock(doc, p.symbol, p.name),
            quantity: num(p.quantity) === null ? "-" : won.format(p.quantity),
            average: priceText(p.averagePrice),
            last: v.value === null ? "-" : priceText(p.lastPrice),
            value: money(v.value),
            profit: [signedMoney(v.profit), tone(v.profit)],
            percent: [percentText(v.percent), tone(v.percent)],
          };
          return holdingColumns.map((c) => cells[c.key]);
        }),
        "보유 종목 없음",
      ),
    ),
  );

  // 4. Today's orders and fills.
  const orders = snapshot.orders || [];
  const fills = snapshot.fills || [];
  root.append(
    section(
      doc,
      "당일 주문 내역",
      table(
        doc,
        ["시각", "구분", "종목", "매매 구분", ["주문수량", "num"], ["주문가", "num"], "주문 사유", "상태"],
        orders.map((o) => [
          marketClock(o.decidedAt).slice(6),
          kindCell(o.virtual),
          stock(doc, o.symbol, o.name),
          [label(SIDES, o.side), o.side === "Buy" ? "buy" : "sell"],
          won.format(o.quantity),
          o.type === "Market" ? "시장가" : priceText(o.price),
          label(PURPOSES, o.purpose),
          label(OUTCOMES, o.outcome) + (o.filledQuantity ? ` ${won.format(o.filledQuantity)}주` : ""),
        ]),
        "당일 주문 없음",
      ),
      orders.some((o) => o.reason)
        ? el(
            doc,
            "details",
            null,
            el(doc, "summary", null, "주문 사유 상세"),
            el(doc, "ul", { class: "reasons" }, orders.filter((o) => o.reason).map((o) => el(doc, "li", null, `${marketClock(o.decidedAt).slice(6)} ${o.name ? `${o.name} ` : ""}${o.symbol}: ${o.reason}`))),
          )
        : null,
    ),
    section(
      doc,
      "당일 체결 내역",
      table(
        doc,
        ["시각", "구분", "종목", "매매 구분", ["체결수량", "num"], ["체결가", "num"], ["체결금액", "num"], ["수수료·세금", "num"], ["실현손익", "num"]],
        fills.map((f) => [
          f.time,
          kindCell(f.virtual),
          stock(doc, f.symbol, f.name),
          [label(SIDES, f.side), f.side === "Buy" ? "buy" : "sell"],
          won.format(f.quantity),
          priceText(f.price),
          money(f.amount),
          money(Number(f.commission) + Number(f.tax)),
          [signedMoney(f.netPnL), tone(f.netPnL)],
        ]),
        a.virtual ? "당일 체결 없음" : "실제 주문의 체결은 당일 주문 내역의 상태에서 확인합니다",
      ),
    ),
  );

  // 5. Recent days: two charts that follow each other to the same day, then the table.
  const days = snapshot.days || { list: [] };
  const list = days.list || [];
  const link = [];
  /** Moves both charts to a day (the page keeps a chosen day over a refresh). */
  root.showDay = (date) => {
    for (const show of link) show.byDate(date);
  };
  root.append(
    section(
      doc,
      "일별 손익",
      days.virtual ? el(doc, "p", { class: "note" }, "가상 체결 결과입니다 (DryRun, 실제 매매 아님).") : null,
      days.note ? el(doc, "p", { class: "muted note" }, days.note) : null,
      el(
        doc,
        "div",
        { class: "charts" },
        chart(doc, { kind: "line", title: "평가금액 추이", points: chartSeries(list, "endEquity"), width, describe: money, link }),
        chart(doc, { kind: "bars", title: "일별 실현손익", points: chartSeries(list, "realizedPnL"), width, describe: signedMoney, link }),
      ),
      table(
        doc,
        ["날짜", ["실현손익 (수수료·세금 차감 후)", "num"], ["평가금액", "num"], ["주문 수", "num"], ["체결 수", "num"], "레시피"],
        list.map((d) => [
          d.date,
          [signedMoney(d.realizedPnL), tone(d.realizedPnL)],
          money(d.endEquity),
          won.format(d.ordersSubmitted),
          won.format(d.ordersFilled),
          (d.recipeIds || []).join(", ") || "-",
        ]),
        "내역 없음",
      ),
    ),
  );

  // 6. Market.
  root.append(
    section(
      doc,
      "시장 정보",
      kv(
        doc,
        [
          ["날짜", s.date ?? "-"],
          ["장 상태", label(PHASES, s.phase)],
          ["개장 여부", label(CALENDAR, s.calendar)],
          s.regularOpen ? ["정규장 시간", `${s.regularOpen} ~ ${s.regularClose ?? "-"}`] : null,
          ["신규 매수 마감", s.newEntryCutoff ?? "-"],
          ["장 마감 전 일괄 청산", s.flattenAt ?? "사용 안 함"],
        ],
        pairs,
      ),
    ),
  );

  // 7. Recipe (long values: one pair per row).
  const r = snapshot.recipe || {};
  const recipeRows = [
    ["적용 여부", r.inUse ? "적용 중" : "미적용", r.inUse ? "ok" : "warn"],
    r.reason ? ["미적용 사유", r.reason] : null,
    r.id ? ["레시피 ID", r.id] : null,
    r.ruleType ? ["전략 유형", named(doc, RULE_TYPES[r.ruleType], r.ruleType)] : null,
    r.numbers && Object.keys(r.numbers).length ? ["설정값", recipeNumbers(doc, r.numbers, s.regularOpen)] : null,
    r.validFrom ? ["유효 기간", `${r.validFrom} ~ ${r.validTo ?? "-"}`] : null,
    r.createdAt ? ["생성 일시", marketClock(r.createdAt)] : null,
    r.sha256 ? ["파일 해시 (SHA-256)", el(doc, "code", { class: "hash" }, r.sha256)] : null,
    r.loopRecipeId && r.loopRecipeId !== r.id ? ["현재 매매 중인 레시피", `${r.loopRecipeId} (보유 종목 청산 후 변경)`] : null,
  ];
  root.append(
    section(
      doc,
      "레시피",
      kv(doc, recipeRows),
      r.evidence !== null && r.evidence !== undefined
        ? el(doc, "details", null, el(doc, "summary", null, "백테스트 결과 (참고용)"), el(doc, "pre", null, JSON.stringify(r.evidence, null, 2)))
        : null,
    ),
  );
}
