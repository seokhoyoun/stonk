// Turns a decrypted status snapshot into the page (docs/dashboard.md).
// Every value from the file goes into the page as text (textContent), never as HTML.
// The charts and the day's timeline are inline SVG drawn here (no library); the page's CSP stays as it is.
//
// The page is something to work with, not only to read: a stock picked anywhere (the timeline, a
// holding, an order, a fill) is marked in every table; the days can be scoped, sorted and opened;
// and after a refresh what changed since the last update is said and marked. The choices live in
// root.viewState, which the caller hands back at the next render so a refresh keeps them.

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

/** Order outcomes that mean "filled", and those still waiting (미체결 so far). */
const FILLED = new Set(["filled", "Filled"]);
const PENDING = new Set(["waiting", "Intended", "Open"]);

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

/** The 일별 손익 scopes: the newest N days (0: all of them). The first view shows the newest 10. */
export const RANGES = [10, 20, 0];
export const DEFAULT_RANGE = 10;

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

/** Minutes after midnight of a clock in the text: "09:16", or the time in "2026-12-18T09:16:00+09:00". */
export function minuteOf(value) {
  const text = String(value ?? "");
  const m = /T(\d{2}):(\d{2})/.exec(text) || /^(\d{2}):(\d{2})/.exec(text);
  return m ? Number(m[1]) * 60 + Number(m[2]) : null;
}

const clock = (minute) => `${String(Math.floor(minute / 60) % 24).padStart(2, "0")}:${String(minute % 60).padStart(2, "0")}`;

/** The date and minute of the day in Korea for a moment (the market's clock, whatever the device's zone). */
export function koreaNow(now) {
  const k = new Date(now.getTime() + 9 * 3600000).toISOString();
  return { date: k.slice(0, 10), minute: Number(k.slice(11, 13)) * 60 + Number(k.slice(14, 16)) };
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

/** The holdings added up: 평가금액, 평가손익 and 수익률 over the stocks whose current price is known. */
export function holdingsTotal(positions) {
  let value = 0;
  let profit = 0;
  let cost = 0;
  let counted = 0;
  for (const p of positions || []) {
    const v = valuation(p);
    if (v.value === null) continue;
    value += v.value;
    counted++;
    if (v.profit !== null) {
      profit += v.profit;
      cost += v.value - v.profit;
    }
  }
  if (!counted) return { value: null, profit: null, percent: null };
  return { value, profit, percent: cost > 0 ? (profit / cost) * 100 : null };
}

/** A holding's style as a brokerage would say it, with "거래정지 N일째 · 매도 불가" when it had no trades (docs/holding-period.md 6.4). */
export function holdingStyleText(position) {
  const names = { days: "기간 보유", rebalance: "리밸런싱", open: "기한 없음" };
  const style = position.holding ? names[position.holding] ?? String(position.holding) : "당일";
  const halted = num(position.daysWithoutBar);
  return halted ? `${style} · 거래정지 ${won.format(halted)}일째 · 매도 불가` : style;
}

/** One line on the multi-day holdings together against the evaluation amount and the server's limits, or null. */
function overnightLine(doc, overnight) {
  if (!overnight) return null;
  const percent = num(overnight.percentOfEquity);
  const limit = num(overnight.limitPercent);
  const over = percent !== null && limit !== null && limit > 0 && percent > limit;
  const parts = [
    `익일 이월 보유 ${won.format(overnight.positions)}종목 · 평가금액 ${money(overnight.amount)}`,
    percent === null ? null : ` (총평가금액의 ${percentText(percent).replace(/^\+/, "")}${limit ? ` · 한도 ${price.format(limit)}%` : ""})`,
    num(overnight.heldPositionsLimit) ? ` · 보유 종목 수 ${won.format(overnight.heldPositions)}/${won.format(overnight.heldPositionsLimit)}` : null,
    num(overnight.positionWeightLimitPercent) ? ` · 종목당 비중 한도 ${price.format(overnight.positionWeightLimitPercent)}%` : null,
  ].filter(Boolean);
  return el(doc, "p", { class: over ? "warn note" : "note" }, parts.join(""));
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
      title: "PAPER TRADING",
      detail: "주문을 증권사로 전송하지 않고, 실제 분봉 시세로 가상 체결합니다.",
    };
  }
  return {
    kind: "live",
    title: "LIVE TRADING",
    detail: "DryRun 꺼짐. 주문이 실제 계좌로 전송됩니다.",
  };
}

// ---- What changed since the last update ----------------------------------------

export const orderKey = (o) => ["o", o.decidedAt, o.symbol, o.side, o.quantity, o.purpose].join("|");
export const fillKey = (f) => ["f", f.time, f.symbol, f.side, f.quantity, f.price].join("|");

/**
 * What is new in `next` against the snapshot shown before it (null: nothing to compare with).
 * same: the server has not written a new snapshot since (the page asked again, the file is the same).
 */
export function changes(previous, next) {
  if (!previous || !next) return null;
  const same = previous.generatedAt === next.generatedAt;
  const before = new Map((previous.orders || []).map((o) => [orderKey(o), o]));
  const orders = new Set();
  const statuses = new Set();
  for (const o of next.orders || []) {
    const b = before.get(orderKey(o));
    if (!b) orders.add(orderKey(o));
    else if (b.outcome !== o.outcome || b.filledQuantity !== o.filledQuantity) statuses.add(orderKey(o));
  }
  const seenFills = new Set((previous.fills || []).map(fillKey));
  const fills = new Set((next.fills || []).map(fillKey).filter((k) => !seenFills.has(k)));
  const r0 = num(previous.account?.realizedToday);
  const r1 = num(next.account?.realizedToday);
  const realized = r0 !== null && r1 !== null && r0 !== r1 ? r1 - r0 : null;
  const lastPrice = new Map((previous.account?.positions || []).map((p) => [String(p.symbol), num(p.lastPrice)]));
  const prices = new Set();
  const holdings = new Set();
  for (const p of next.account?.positions || []) {
    const s = String(p.symbol);
    if (!lastPrice.has(s)) holdings.add(s);
    else if (lastPrice.get(s) !== num(p.lastPrice)) prices.add(s);
  }
  const count = orders.size + statuses.size + fills.size + holdings.size + prices.size + (realized === null ? 0 : 1);
  return { same, orders, statuses, fills, holdings, prices, realized, count };
}

/**
 * The line that says what changed, in words. settled: the page asked again and the file had not
 * changed; the marks of the last real change stay, and the line says so.
 */
export function changesText(change, checkedAt, settled = false) {
  if (!change) return null;
  const at = checkedAt ? `${checkedAt} 확인` : "확인";
  if (change.same) return `${at} · 새 업데이트 없음`;
  if (settled) return `${at} · 새 업데이트 없음${change.count ? " · 표시는 직전 업데이트에서 바뀐 것" : ""}`;
  if (!change.count) return `${at} · 새 업데이트, 주문·체결·보유 변동 없음`;
  const parts = [];
  if (change.orders.size) parts.push(`새 주문 ${change.orders.size}건`);
  if (change.statuses.size) parts.push(`상태가 바뀐 주문 ${change.statuses.size}건`);
  if (change.fills.size) parts.push(`새 체결 ${change.fills.size}건`);
  if (change.holdings.size) parts.push(`새 보유 종목 ${change.holdings.size}`);
  if (change.realized !== null) parts.push(`당일 실현손익 ${signedMoney(change.realized)}`);
  if (change.prices.size) parts.push(`현재가 변동 ${change.prices.size}종목`);
  return `${at} · 지난 업데이트 이후 ${parts.join(" · ")}`;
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

/** The newest `range` days of the list (0: all), and their sums: what the scoped view says. */
export function scopeDays(list, range) {
  const days = range > 0 ? (list || []).slice(0, range) : (list || []).slice();
  let realized = 0;
  let wins = 0;
  let losses = 0;
  for (const d of days) {
    const r = num(d.realizedPnL);
    if (r === null) continue;
    realized += r;
    if (r > 0) wins++;
    else if (r < 0) losses++;
  }
  const newest = num(days[0]?.endEquity);
  const oldest = num(days[days.length - 1]?.startEquity);
  return { days, realized, wins, losses, equity: newest, equityChange: newest !== null && oldest !== null ? newest - oldest : null };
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

/** Adds or removes one class (works the same on HTML and SVG elements). */
function mark(node, name, on) {
  const set = new Set(String(node.getAttribute("class") || "").split(/\s+/).filter(Boolean));
  if (on) set.add(name);
  else set.delete(name);
  node.setAttribute("class", [...set].join(" "));
}

/** Shows or hides a node with the hidden attribute. */
function reveal(node, on) {
  if (on) node.removeAttribute("hidden");
  else node.setAttribute("hidden", "");
}

/** A button. key: a stable name, so the page can give focus back to it after a refresh. */
function button(doc, text, attrs, onClick) {
  const b = el(doc, "button", { type: "button", ...attrs }, text);
  if (onClick) b.addEventListener("click", onClick);
  return b;
}

function section(doc, title, attrs, ...body) {
  return el(doc, "section", attrs, el(doc, "h2", { lang: "en" }, title), ...body);
}

/** A heading with its count beside it in grey ("당일 주문 내역 2건"). */
function headed(doc, title, count) {
  return el(doc, "h2", { lang: "en" }, title, count === null ? null : el(doc, "span", { class: "count", lang: "ko" }, count));
}

/**
 * A label | value table: every cell bordered, the label cells tinted. rows: [label, value, class].
 * pairs: label | value pairs side by side in one row (2 on a wide column, 1 on a phone).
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
 * A grid table. columns: { head, num, sort (a value to sort by; the column can then be sorted), cell(row) }.
 * cell returns a value or [value, class]. rows: the items. Each row is handed to onRow(tr, item) once
 * made (to mark it, to link it to a stock). sort: { key, dir } kept by the caller across refreshes.
 */
function grid(doc, { columns, items, empty, onRow, sort, onSort, label: caption, details, afterFill }) {
  if (!items.length) return el(doc, "p", { class: "empty" }, empty);
  const tbody = el(doc, "tbody");
  const heads = [];
  const fill = () => {
    let list = items.slice();
    const col = sort && columns.find((c) => c.key === sort.key && c.sort);
    if (col) {
      list = list
        .map((item, i) => ({ item, i, v: col.sort(item) }))
        .sort((a, b) => {
          if (a.v === null || a.v === undefined) return 1;
          if (b.v === null || b.v === undefined) return -1;
          return (a.v < b.v ? -1 : a.v > b.v ? 1 : a.i - b.i) * (sort.dir === "asc" ? 1 : -1);
        })
        .map((x) => x.item);
    }
    const rows = [];
    for (const item of list) {
      const tr = el(
        doc,
        "tr",
        null,
        columns.map((c) => {
          const v = c.cell(item);
          const [value, extra] = Array.isArray(v) ? v : [v, null];
          return el(doc, "td", { class: [c.num ? "num" : null, extra].filter(Boolean).join(" ") || null }, value);
        }),
      );
      onRow?.(tr, item);
      rows.push(tr);
      const more = details?.(item, columns.length);
      if (more) rows.push(more);
    }
    tbody.replaceChildren(...rows);
    afterFill?.();
    heads.forEach(({ th, c }) => {
      const on = sort && sort.key === c.key;
      if (on) th.setAttribute("aria-sort", sort.dir === "asc" ? "ascending" : "descending");
      else th.removeAttribute("aria-sort");
    });
  };
  const thead = el(
    doc,
    "thead",
    null,
    el(
      doc,
      "tr",
      null,
      columns.map((c) => {
        const th = el(doc, "th", { scope: "col", class: c.num ? "num" : null });
        if (c.sort && onSort) {
          const b = button(doc, c.head, { class: "sort", "data-key": `sort-${caption}-${c.key}` }, () => {
            sort = sort && sort.key === c.key ? { key: c.key, dir: sort.dir === "desc" ? "asc" : "desc" } : { key: c.key, dir: c.firstDir || "desc" };
            if (sort.key === c.resetKey && sort.dir === (c.firstDir || "desc")) sort = null;
            onSort(sort);
            fill();
          });
          th.append(b);
        } else th.append(c.head);
        heads.push({ th, c });
        return th;
      }),
    ),
  );
  fill();
  return el(doc, "div", { class: "scroll" }, el(doc, "table", { class: "grid", "aria-label": caption }, thead, tbody));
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

const stockText = (symbol, name) => (typeof name === "string" && name.trim() ? `${name.trim()} ${symbol}` : String(symbol ?? "-"));

/** A Korean name with the raw name beside it in grey, or the raw name alone. */
function named(doc, korean, raw) {
  return korean ? el(doc, "span", null, el(doc, "span", null, korean), el(doc, "span", { class: "code" }, raw)) : el(doc, "span", null, raw);
}

/** "09:00" + 300 minutes -> "14:00"; null when the opening time is unknown. */
function clockAfter(open, minutes) {
  const m = /^(\d{2}):(\d{2})$/.exec(String(open ?? ""));
  const n = num(minutes);
  if (!m || n === null) return null;
  return clock(Number(m[1]) * 60 + Number(m[2]) + n);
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

/** The width the page is drawn at (the status area's own width), so one SVG unit is one pixel. */
function areaWidth(root) {
  const w = Number(root.clientWidth);
  return Number.isFinite(w) && w > 0 ? Math.max(280, Math.min(1400, Math.floor(w))) : 640;
}

/** From this width the page has two columns (today | the days, 7 : 5; market | recipe), with this gap. */
export const TWO_COLUMNS = 1080;
export const COLUMN_GAP = 48;

/**
 * One chart: kind "line" (평가금액 추이) or "bars" (일별 실현손익). points: oldest first.
 * Thin lines, no fill. A hover, tap or arrow key on a day shows its value in the line under it;
 * charts given the same `link` array follow each other to the same day. onDay(date): the day moved
 * (by the reader); onPick(date): a day was clicked or chosen with Enter.
 */
export function chart(doc, { kind, title, points, width = 640, describe, link = null, onDay = null, onPick = null, key = null }) {
  const box = el(doc, "div", { class: "chart" }, el(doc, "h3", { lang: "en" }, title));
  if (points.length < 2) {
    box.append(el(doc, "p", { class: "empty" }, "데이터가 쌓이면 표시됩니다"));
    return box;
  }

  const H = width < 480 ? 150 : 170;
  const pad = { left: 52, right: 10, top: 20, bottom: 22 };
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
    "data-key": key,
    "aria-label": `${title}, ${points.length}일, 마지막 ${points[last].date} ${describe(points[last].value)}. 화살표 키로 날짜 이동, Enter로 그날 자세히`,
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
    dot = svg(doc, "circle", { class: "dot", cx: r1(x(last)), cy: r1(y(points[last].value)), r: 3.5 });
    graph.append(dot);
    const ly = y(points[last].value);
    graph.append(svg(doc, "text", { class: "value", x: r1(x(last)), y: r1(ly < pad.top + 14 ? ly + 16 : ly - 8), "text-anchor": "end" }, describe(points[last].value)));
  } else {
    const y0 = y(0);
    const w = Math.max(1, Math.min(28, band * 0.62));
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
    // The other chart follows to the same day (the two charts share their days), and the table's row is lit.
    if (!quiet && link) for (const other of link) if (other !== show) other.byDate(p.date);
    if (!quiet) onDay?.(p.date);
  };
  show.byDate = (date) => {
    const i = points.findIndex((p) => p.date === date);
    show(i >= 0 ? i : last, true);
  };
  show.current = () => points[current].date;
  if (link) link.push(show);
  points.forEach((p, i) => {
    const hit = svg(doc, "rect", { class: "hit", x: r1(pad.left + band * i), y: pad.top, width: r1(band), height: plotH }, svg(doc, "title", null, `${p.date} ${describe(p.value)}`));
    hit.addEventListener("pointerenter", () => show(i));
    hit.addEventListener("click", () => {
      show(i);
      onPick?.(p.date);
    });
    graph.append(hit);
  });
  graph.addEventListener("pointerleave", () => {
    show(last);
    onDay?.(null);
  });
  graph.addEventListener("blur", () => onDay?.(null));
  // Keyboard: Tab to the chart, then the arrow keys, Home and End move the day; Enter opens it in the table.
  graph.addEventListener("keydown", (event) => {
    if (event.key === "Enter" || event.key === " ") {
      event.preventDefault?.();
      onPick?.(points[current].date);
      return;
    }
    const to = { ArrowLeft: current - 1, ArrowRight: current + 1, Home: 0, End: last }[event.key];
    if (to === undefined) return;
    event.preventDefault?.();
    show(Math.max(0, Math.min(last, to)));
  });
  show(last, true);

  box.append(el(doc, "div", { class: "chart-area" }, graph), readout);
  return box;
}

// ---- The day's timeline -------------------------------------------------------

/** Today's orders and fills as moments on the day, in time order. */
export function dayEvents(snapshot) {
  const events = [];
  for (const o of snapshot.orders || []) {
    const t = minuteOf(o.decidedAt);
    if (t !== null) events.push({ t, kind: "order", key: orderKey(o), symbol: String(o.symbol ?? "-"), item: o });
  }
  for (const f of snapshot.fills || []) {
    const t = minuteOf(f.time);
    if (t !== null) events.push({ t, kind: "fill", key: fillKey(f), symbol: String(f.symbol ?? "-"), item: f });
  }
  return events.sort((a, b) => a.t - b.t || (a.kind === b.kind ? 0 : a.kind === "order" ? -1 : 1));
}

/** One moment of the day in words. */
export function eventText(event) {
  const x = event.item;
  const side = label(SIDES, x.side);
  if (event.kind === "order") {
    const at = x.type === "Market" ? "시장가" : `${priceText(x.price)}원`;
    const outcome = label(OUTCOMES, x.outcome) + (x.filledQuantity ? ` ${won.format(x.filledQuantity)}주` : "");
    return `${clock(event.t)} 주문 · ${side} ${stockText(x.symbol, x.name)} ${won.format(x.quantity)}주 ${at} · ${outcome} · ${x.virtual ? "가상" : "실제"}`;
  }
  return `${clock(event.t)} 체결 · ${side} ${stockText(x.symbol, x.name)} ${won.format(x.quantity)}주 × ${priceText(x.price)} = ${money(x.amount)}${num(x.netPnL) === null ? "" : ` · 실현손익 ${signedMoney(x.netPnL)}`}`;
}

let patternId = 0;

/**
 * The trading day as a ruler from the opening to the close: the part of the day gone by in a heavy line,
 * the orders above it and the fills below it (red buy, blue sell), the stretch after the new-buy cutoff
 * shaded, "now", and when the server has gone quiet the stretch since its last update hatched.
 */
function timeline(doc, { snapshot, now, width, fresh, onHover, onPick, pickedSymbol }) {
  const s = snapshot.session || {};
  const open = minuteOf(s.regularOpen) ?? 9 * 60;
  const close = minuteOf(s.regularClose) ?? 15 * 60 + 30;
  const cutoff = minuteOf(s.newEntryCutoff);
  const flatten = minuteOf(s.flattenAt);
  const events = dayEvents(snapshot);
  const today = koreaNow(now);
  const sameDay = s.date && s.date === today.date;
  const updated = minuteOf(snapshot.generatedAt);
  // Where the day is: "now" on today's ruler; a past day's ruler is gone by entirely.
  const nowMinute = sameDay ? today.minute : s.date && s.date < today.date ? close : null;
  const narrow = width < 520;

  const H = 104;
  const base = 54;
  const pad = { left: narrow ? 18 : 24, right: narrow ? 18 : 24 };
  const plotW = width - pad.left - pad.right;
  const x = (t) => pad.left + ((Math.max(open, Math.min(close, t)) - open) / (close - open)) * plotW;
  const r1 = (v) => Math.round(v * 10) / 10;
  const id = `gap-${++patternId}`;

  const graph = svg(doc, "svg", {
    class: "plot ruler",
    width,
    height: H,
    viewBox: `0 0 ${width} ${H}`,
    role: "img",
    tabindex: events.length ? "0" : null,
    "data-key": "ruler",
    "aria-label": `오늘 장 흐름, ${clock(open)}부터 ${clock(close)}까지, 주문 ${events.filter((e) => e.kind === "order").length}건, 체결 ${events.filter((e) => e.kind === "fill").length}건.${events.length ? " 화살표 키로 이동, Enter로 그 종목 선택" : ""}`,
  });
  graph.append(
    svg(doc, "defs", null, svg(doc, "pattern", { id, width: 6, height: 6, patternUnits: "userSpaceOnUse", patternTransform: "rotate(45)" }, svg(doc, "line", { class: "hatch", x1: 0, y1: 0, x2: 0, y2: 6 }))),
  );

  // After the new-buy cutoff: only selling (and the flatten) is left. Shaded under the line.
  if (cutoff !== null && cutoff > open && cutoff < close) {
    graph.append(svg(doc, "rect", { class: "zone", x: r1(x(cutoff)), y: base - 26, width: r1(x(close) - x(cutoff)), height: 52 }));
  }
  // The hours.
  const step = narrow ? 120 : 60;
  for (let h = Math.ceil(open / 60) * 60; h <= close; h += 60) {
    graph.append(svg(doc, "line", { class: "hour", x1: r1(x(h)), x2: r1(x(h)), y1: base - 4, y2: base + 4 }));
    if ((h - Math.ceil(open / 60) * 60) % step === 0 && h - open >= (narrow ? 50 : 25) && close - h >= (narrow ? 50 : 25)) {
      graph.append(svg(doc, "text", { class: "axis", x: r1(x(h)), y: H - 4, "text-anchor": "middle" }, `${Math.floor(h / 60)}시`));
    }
  }
  graph.append(
    svg(doc, "text", { class: "axis", x: pad.left, y: H - 4, "text-anchor": "start" }, clock(open)),
    svg(doc, "text", { class: "axis", x: width - pad.right, y: H - 4, "text-anchor": "end" }, clock(close)),
    svg(doc, "line", { class: "track", x1: r1(x(open)), x2: r1(x(close)), y1: base, y2: base }),
  );
  if (nowMinute !== null && nowMinute > open) {
    graph.append(svg(doc, "line", { class: "elapsed", x1: r1(x(open)), x2: r1(x(nowMinute)), y1: base, y2: base }));
  }
  if (flatten !== null && flatten > open && flatten < close) {
    graph.append(svg(doc, "line", { class: "flatten", x1: r1(x(flatten)), x2: r1(x(flatten)), y1: base - 26, y2: base + 26 }));
  }
  // The server's silence: from its last update to now, hatched (only today's, only while it is quiet).
  let gapShown = false;
  if (fresh.state === "stale" && sameDay && updated !== null && nowMinute !== null && nowMinute > updated) {
    const a = x(updated);
    const b = x(nowMinute);
    if (b - a >= 1) {
      graph.append(svg(doc, "rect", { class: "gap", x: r1(a), y: base - 26, width: r1(b - a), height: 52, fill: `url(#${id})` }));
      // One label for both ends (a separate "지금" label would run into it on a phone).
      graph.append(svg(doc, "text", { class: "gap-label", x: r1(Math.min(a + 4, width - pad.right - 4)), y: 12, "text-anchor": a > width - 200 ? "end" : "start" }, `업데이트 없음 ${clock(updated)}부터 · 지금 ${clock(nowMinute)}`));
      gapShown = true;
    }
  }
  if (sameDay && nowMinute !== null && nowMinute >= open && nowMinute <= close) {
    const nx = x(nowMinute);
    graph.append(svg(doc, "line", { class: "now", x1: r1(nx), x2: r1(nx), y1: 18, y2: base + 30 }));
    if (!gapShown) graph.append(svg(doc, "text", { class: "now-label", x: r1(nx), y: 12, "text-anchor": nx < 60 ? "start" : nx > width - 60 ? "end" : "middle" }, `지금 ${clock(nowMinute)}`));
  }

  // The moments: orders above the line, fills below. A square head on a stem; an order that did not
  // fill (yet) is hollow.
  const marks = events.map((e) => {
    const ex = r1(x(e.t));
    const above = e.kind === "order";
    const side = e.item.side === "Buy" ? "buy" : "sell";
    const done = e.kind === "fill" || FILLED.has(e.item.outcome);
    const g = svg(
      doc,
      "g",
      { class: `event ${e.kind} ${side}${done ? "" : " open"}`, "data-symbol": e.symbol },
      svg(doc, "line", { class: "stem", x1: ex, x2: ex, y1: base, y2: above ? base - 18 : base + 18 }),
      svg(doc, "rect", { class: "head", x: r1(ex - 4.5), y: above ? base - 27 : base + 18, width: 9, height: 9 }),
    );
    graph.append(g);
    return g;
  });

  const readout = el(doc, "p", { class: "readout ruler-readout", "aria-live": "polite" });
  let current = events.length - 1;
  const show = (i, quiet = false) => {
    if (marks[current]) mark(marks[current], "on", false);
    current = i;
    if (i < 0) {
      readout.replaceChildren(el(doc, "span", { class: "muted" }, "오늘 주문 없음"));
      return;
    }
    mark(marks[i], "on", true);
    const e = events[i];
    readout.replaceChildren(el(doc, "span", { class: e.item.side === "Buy" ? "buy" : "sell" }, eventText(e)));
    if (!quiet) onHover?.(e.key);
  };
  // Hit areas: each moment owns the stretch halfway to its neighbours (so moments a minute apart
  // can each be pointed at), at most 40px wide.
  events.forEach((e, i) => {
    const cx = x(e.t);
    const left = i > 0 ? Math.max((x(events[i - 1].t) + cx) / 2, cx - 20) : cx - 20;
    const right = i < events.length - 1 ? Math.min((x(events[i + 1].t) + cx) / 2, cx + 20) : cx + 20;
    const w = Math.max(2, right - left);
    const above = e.kind === "order";
    const hit = svg(doc, "rect", { class: "hit", x: r1(left), y: above ? 16 : base, width: r1(w), height: above ? base - 16 : 36 }, svg(doc, "title", null, eventText(e)));
    hit.addEventListener("pointerenter", () => show(i));
    hit.addEventListener("click", () => {
      show(i);
      onPick?.(e.symbol);
    });
    graph.append(hit);
  });
  let rest = events.length - 1; // the moment the line goes back to
  graph.addEventListener("pointerleave", () => {
    show(rest, true);
    onHover?.(null);
  });
  graph.addEventListener("keydown", (event) => {
    if (!events.length) return;
    if (event.key === "Enter" || event.key === " ") {
      event.preventDefault?.();
      onPick?.(events[current].symbol);
      return;
    }
    const to = { ArrowLeft: current - 1, ArrowRight: current + 1, Home: 0, End: events.length - 1 }[event.key];
    if (to === undefined) return;
    event.preventDefault?.();
    show(Math.max(0, Math.min(events.length - 1, to)));
  });
  graph.addEventListener("blur", () => onHover?.(null));
  show(events.length - 1, true);

  const legend = [
    "위 주문 · 아래 체결 · 빈 칸은 체결 안 됨",
    cutoff !== null ? `옅은 칸: 신규 매수 마감 ${clock(cutoff)} 이후` : null,
    flatten !== null ? `세로선: 장 마감 전 일괄 청산 ${clock(flatten)}` : null,
  ].filter(Boolean);
  const box = el(doc, "div", { class: "ruler-box" }, graph, readout, el(doc, "p", { class: "legend" }, legend.join(" · ")));
  box.select = (symbol) => {
    marks.forEach((m, i) => {
      mark(m, "picked", symbol !== null && events[i].symbol === symbol);
      mark(m, "dim", symbol !== null && events[i].symbol !== symbol);
    });
    // The line under the ruler says the picked stock's latest moment (or the day's latest).
    let latest = events.length - 1;
    if (symbol !== null) for (let i = events.length - 1; i >= 0; i--) if (events[i].symbol === symbol) { latest = i; break; }
    rest = latest;
    show(latest, true);
  };
  box.select(pickedSymbol);
  return box;
}

// ---- The page ------------------------------------------------------------------

function newState() {
  return { symbol: null, range: DEFAULT_RANGE, open: [], daySort: null, holdingSort: null, more: false };
}

/**
 * Fills root with the snapshot. now: the time to measure the snapshot's age against.
 * options.state: root.viewState from the last render (the reader's choices, kept over a refresh).
 * options.previous: the snapshot shown before, to say and mark what changed (none on the first load).
 * options.settled: the page asked again and got the same file: the marks stay, without moving again.
 * options.still: the same view drawn again (a new width): the marks stay, without moving again.
 * The order is what the owner checks first: the mode, whether the server is alive and today's numbers,
 * the day's timeline, today's holdings, orders and fills beside the recent days, then the reference tables.
 * Returns { mode, fresh } for the page's title and edge.
 */
export function render(snapshot, root, now = new Date(), options = {}) {
  const doc = root.ownerDocument;
  const width = areaWidth(root);
  const twoColumns = width >= TWO_COLUMNS;
  // Today's tables are wider than the days' (7 : 5); the reference tables share the width equally.
  const column = twoColumns ? Math.floor(((width - COLUMN_GAP) * 5) / 12) : width;
  const todayColumn = twoColumns ? width - COLUMN_GAP - column : width;
  const pairs = (twoColumns ? Math.floor((width - COLUMN_GAP) / 2) : width) >= 600 ? 2 : 1; // label | value pairs per table row
  const state = { ...newState(), ...(options.state || {}) };
  root.viewState = state;
  const change = changes(options.previous, snapshot);
  const isNew = (key) => Boolean(change && !change.same && (change.orders.has(key) || change.fills.has(key) || change.statuses.has(key)));
  root.replaceChildren();
  const top = el(doc, "div", { class: "top" });
  root.append(top);

  // Everything that can be linked to a stock: rows of the three tables and the timeline's marks.
  const linked = []; // { node, symbol, key }
  let ruler = null;
  const selection = el(doc, "div", { class: "selection", hidden: true, role: "status" });
  const select = (symbol) => {
    state.symbol = symbol;
    for (const r of linked) {
      mark(r.node, "picked", symbol !== null && r.symbol === symbol);
      mark(r.node, "dim", symbol !== null && r.symbol !== symbol);
    }
    for (const r of linked) if (r.toggle) r.toggle.setAttribute("aria-pressed", String(symbol !== null && r.symbol === symbol));
    ruler?.select(symbol);
    mark(root, "has-pick", symbol !== null);
    if (symbol === null) {
      reveal(selection, false);
      selection.replaceChildren();
      return;
    }
    const orders = (snapshot.orders || []).filter((o) => String(o.symbol) === symbol);
    const fills = (snapshot.fills || []).filter((f) => String(f.symbol) === symbol);
    const held = (snapshot.account?.positions || []).find((p) => String(p.symbol) === symbol);
    const name = [...orders, ...fills, held].find((x) => x && x.name)?.name;
    selection.replaceChildren(
      el(doc, "span", { class: "selection-name" }, stock(doc, symbol, name)),
      el(doc, "span", null, `주문 ${orders.length}건 · 체결 ${fills.length}건 · ${held ? `보유 ${won.format(held.quantity)}주` : "보유 없음"}`),
      button(doc, "선택 해제", { class: "quiet", "data-key": "clear-pick", "aria-keyshortcuts": "Escape" }, () => select(null)),
    );
    reveal(selection, true);
  };
  const toggleSymbol = (symbol) => select(state.symbol === symbol ? null : symbol);
  root.clearPick = () => {
    if (state.symbol === null) return false;
    select(null);
    return true;
  };
  const light = (key) => {
    for (const r of linked) mark(r.node, "lit", key !== null && r.key === key);
  };
  /** A stock cell that is also the button to pick that stock. */
  const pickCell = (symbol, name, key) => {
    const b = button(doc, stock(doc, symbol, name), { class: "pick", "aria-pressed": "false", "data-key": key, title: "이 종목의 보유, 주문, 체결을 표시" }, () => toggleSymbol(String(symbol ?? "-")));
    return b;
  };
  const link = (tr, symbol, key, toggle) => {
    tr.setAttribute("data-symbol", String(symbol ?? "-"));
    linked.push({ node: tr, symbol: String(symbol ?? "-"), key, toggle });
  };

  // 1. Mode: first and largest.
  const mode = modeSummary(snapshot);
  const killed = snapshot.mode && snapshot.mode.tradingEnabled === false;
  top.append(
    el(
      doc,
      "section",
      { class: `mode mode-${mode.kind}`, "aria-label": "매매 방식" },
      el(doc, "p", { class: "mode-title", lang: "en" }, mode.title),
      el(doc, "p", { class: "mode-detail" }, mode.detail),
      killed ? el(doc, "p", { class: "mode-kill" }, "매매 중지: 킬 스위치가 켜져 있습니다 (Risk:TradingEnabled=false)") : null,
    ),
  );

  // 2. Freshness: the state in words first, then how old the snapshot is; details fold out.
  const fresh = freshness(snapshot, now);
  const stateText = {
    fresh: "Server OK",
    stale: "Server not responding",
    stopped: "Server stopped",
    unknown: "Update time unknown",
  }[fresh.state];
  const stateNote = fresh.state === "stale" ? `${fresh.ageMinutes}분째 업데이트 없음` : null;
  const explain = {
    stale: `기준 ${fresh.staleAfterMinutes}분. 서버나 프로그램이 멈췄거나 업로드가 실패했을 수 있습니다.`,
    stopped: "종료하면서 남긴 마지막 업데이트입니다 (업데이트나 재시작이면 곧 다시 업데이트됩니다).",
  }[fresh.state];
  const worker = snapshot.worker || {};
  const s = snapshot.session || {};
  const a = snapshot.account || {};
  const more = el(
    doc,
    "div",
    { class: "more", id: "server-more", hidden: !state.more },
    el(
      doc,
      "p",
      { class: "muted small" },
      `버전 ${worker.version ?? "-"} (${String(worker.commit ?? "-").slice(0, 7)}) · 프로그램 시작 ${marketClock(worker.startedAt)}`,
    ),
    el(
      doc,
      "p",
      { class: "muted small" },
      `${label(PHASES, s.phase)} · ${label(CALENDAR, s.calendar)}${a.lastBarTime ? ` · 최근 시세 수신 ${a.lastBarTime}` : ""}`,
    ),
  );
  const moreButton = button(doc, state.more ? "접기" : "자세히", { class: "quiet small-button", "aria-expanded": String(state.more), "aria-controls": "server-more", "data-key": "server-more" }, () => {
    state.more = !state.more;
    reveal(more, state.more);
    moreButton.setAttribute("aria-expanded", String(state.more));
    moreButton.replaceChildren(state.more ? "접기" : "자세히");
  });
  const checked = koreaNow(now);
  const changeLine = changesText(change, clock(checked.minute), Boolean(options.settled));
  top.append(
    el(
      doc,
      "section",
      { class: `fresh fresh-${fresh.state}`, role: fresh.state === "fresh" ? null : "alert" },
      el(
        doc,
        "p",
        { class: "fresh-line" },
        el(doc, "span", { class: "fresh-state" }, el(doc, "span", { lang: "en" }, stateText), stateNote ? el(doc, "span", { class: "fresh-note", lang: "ko" }, stateNote) : null),
        el(doc, "span", { class: "fresh-age" }, `최근 업데이트: ${fresh.text}`),
        el(doc, "span", { class: "muted" }, `${marketClock(snapshot.generatedAt)} 한국 시간`),
        moreButton,
      ),
      explain ? el(doc, "p", { class: "fresh-explain" }, explain) : null,
      more,
      changeLine ? el(doc, "p", { class: `changes${change.count && !change.same ? " has-changes" : ""}`, role: "status" }, changeLine) : null,
    ),
  );

  // 3. Today in numbers: the realized result first and larger, then the holdings and the orders.
  const realized = num(a.realizedToday);
  const total = holdingsTotal(a.positions);
  const orders = snapshot.orders || [];
  const fills = snapshot.fills || [];
  const filledOrders = orders.filter((o) => FILLED.has(o.outcome)).length;
  const pendingOrders = orders.filter((o) => PENDING.has(o.outcome)).length;
  const figure = (name, value, cls, note, changed) =>
    el(
      doc,
      "p",
      { class: ["figure", cls && cls.includes("key") ? "figure-key" : null, changed ? "changed" : null].filter(Boolean).join(" ") },
      el(doc, "span", { class: "figure-label" }, name, note ? el(doc, "span", { class: "figure-note" }, ` ${note}`) : null),
      el(doc, "span", { class: `figure-value ${cls || ""}`.trim() }, value),
    );
  top.append(
    el(
      doc,
      "section",
      { class: "figures", "aria-labelledby": "figures-title" },
      el(doc, "h2", { id: "figures-title", lang: "en" }, "Summary"),
      figure("당일 실현손익", realized === null ? "확인 불가" : signedMoney(realized), ["key", tone(realized), realized === null ? "unknown" : null].filter(Boolean).join(" "), a.virtual === false ? "(수수료·세금 차감 후 · 배당은 실현손익에 없음)" : "(수수료·세금 차감 후)", change && change.realized !== null),
      figure("평가손익", total.profit === null ? "-" : `${signedMoney(total.profit)}`, tone(total.profit), total.percent === null ? null : percentText(total.percent), change && change.prices.size > 0),
      figure("평가금액", money(total.value), null, a.positions?.length ? `${a.positions.length}종목` : "보유 없음"),
      num(a.cash) !== null ? figure("예수금", money(a.cash)) : null,
      figure("주문 · 체결", `${orders.length}건 · ${filledOrders}건`, null, pendingOrders ? `미체결 ${pendingOrders}건` : null, change && (change.orders.size > 0 || change.statuses.size > 0)),
    ),
  );

  // 4. The day: a ruler from the opening to the close with each order and fill on it.
  ruler = timeline(doc, {
    snapshot,
    now,
    width,
    fresh,
    onHover: (key) => light(key),
    onPick: (symbol) => toggleSymbol(symbol),
    pickedSymbol: state.symbol,
  });
  root.append(
    el(
      doc,
      "section",
      { class: "day", id: "sec-day" },
      el(doc, "h2", { lang: "en" }, "Today", el(doc, "span", { class: "count", lang: "ko" }, `${s.date ?? ""} ${label(PHASES, s.phase)}`.trim())),
      ruler,
    ),
  );

  // 5. Today: holdings, orders and fills. Every stock can be picked; the rest of the page follows.
  const col = {
    stock: { key: "stock", head: "종목", cell: (p) => pickCell(p.symbol, p.name, `pick-pos-${p.symbol}`), sort: (p) => String(p.name || p.symbol), firstDir: "asc" },
    quantity: { key: "quantity", head: "보유수량", num: true, cell: (p) => (num(p.quantity) === null ? "-" : won.format(p.quantity)), sort: (p) => num(p.quantity) },
    average: { key: "average", head: "평균단가", num: true, cell: (p) => priceText(p.averagePrice), sort: (p) => num(p.averagePrice) },
    last: { key: "last", head: "현재가", num: true, cell: (p) => [valuation(p).value === null ? "-" : priceText(p.lastPrice), change?.prices.has(String(p.symbol)) ? "changed" : null], sort: (p) => num(p.lastPrice) },
    value: { key: "value", head: "평가금액", num: true, cell: (p) => money(valuation(p).value), sort: (p) => valuation(p).value },
    profit: { key: "profit", head: "평가손익", num: true, cell: (p) => [signedMoney(valuation(p).profit), tone(valuation(p).profit)], sort: (p) => valuation(p).profit },
    percent: { key: "percent", head: "수익률(%)", num: true, cell: (p) => [percentText(valuation(p).percent), tone(valuation(p).percent)], sort: (p) => valuation(p).percent },
    // Multi-day holdings only (docs/holding-period.md 6.5): shown when the account holds one, so a same-day day looks as before.
    style: { key: "style", head: "보유 방식", cell: (p) => [holdingStyleText(p), num(p.daysWithoutBar) ? "warn" : null], sort: (p) => String(p.holding ?? "") },
    bought: { key: "bought", head: "매수일", cell: (p) => p.boughtOn ?? "-", sort: (p) => String(p.boughtOn ?? "") },
    days: { key: "days", head: "보유일수", num: true, cell: (p) => (num(p.daysHeld) === null ? "-" : `${won.format(p.daysHeld)}일`), sort: (p) => num(p.daysHeld) },
    previous: { key: "previous", head: "전일종가", num: true, cell: (p) => priceText(p.previousClose), sort: (p) => num(p.previousClose) },
  };
  // On a phone the result columns come right after the stock (as a brokerage app's 잔고 screen), so
  // they are in view without pushing the table sideways; on a wide column the statement order.
  const holdingColumns = (todayColumn < 600
    ? ["stock", "profit", "percent", "value", "quantity", "average", "last"]
    : ["stock", "quantity", "average", "last", "value", "profit", "percent"]
  ).concat((a.positions || []).some((p) => p.holding) ? ["style", "bought", "days", "previous"] : []).map((k) => col[k]);
  const positions = a.positions || [];
  const accountLine = [
    a.virtual ? el(doc, "span", null, "가상 계좌 (DryRun, 실제 계좌 아님)") : el(doc, "span", { class: "real" }, "실제 계좌 (이 프로그램의 주문 기록 기준, 직접 매수한 종목 제외)"),
    a.day ? el(doc, "span", { class: "muted" }, ` · 기준일 ${a.day}${a.dayClosed ? " (마감)" : ""}`) : null,
    a.lastBarTime ? el(doc, "span", { class: "muted" }, ` · 최근 시세 수신 ${a.lastBarTime}`) : null,
  ];
  const holdings = el(
    doc,
    "section",
    { id: "sec-holdings" },
    headed(doc, "Holdings", positions.length ? `${positions.length}종목` : null),
    el(doc, "p", { class: "note" }, accountLine),
    a.problem ? el(doc, "p", { class: "warn note" }, a.problem) : null,
    overnightLine(doc, a.overnight),
    grid(doc, {
      columns: holdingColumns,
      items: positions,
      empty: "보유 종목 없음",
      label: "holdings",
      sort: state.holdingSort,
      onSort: (sort) => (state.holdingSort = sort),
      onRow: (tr, p) => {
        const key = `pos|${p.symbol}`;
        if (change && !change.same && change.holdings.has(String(p.symbol))) mark(tr, "new", true);
        link(tr, p.symbol, key, tr.childNodes[0].childNodes[0]);
      },
    }),
  );

  const newTag = (key) => (isNew(key) ? el(doc, "span", { class: "new-tag" }, change.statuses.has(key) ? " 바뀜" : " 새로") : null);
  const orderSection = el(
    doc,
    "section",
    { id: "sec-orders" },
    headed(doc, "Orders", orders.length ? `${orders.length}건` : null),
    grid(doc, {
      label: "orders",
      columns: [
        { key: "time", head: "시각", cell: (o) => el(doc, "span", null, marketClock(o.decidedAt).slice(6), newTag(orderKey(o))) },
        { key: "kind", head: "구분", cell: (o) => kindCell(o.virtual) },
        { key: "stock", head: "종목", cell: (o) => pickCell(o.symbol, o.name, `pick-${orderKey(o)}`) },
        { key: "side", head: "매매 구분", cell: (o) => [label(SIDES, o.side), o.side === "Buy" ? "buy" : "sell"] },
        { key: "qty", head: "주문수량", num: true, cell: (o) => won.format(o.quantity) },
        { key: "price", head: "주문가", num: true, cell: (o) => (o.type === "Market" ? "시장가" : priceText(o.price)) },
        { key: "purpose", head: "주문 사유", cell: (o) => label(PURPOSES, o.purpose) },
        { key: "outcome", head: "상태", cell: (o) => [label(OUTCOMES, o.outcome) + (o.filledQuantity ? ` ${won.format(o.filledQuantity)}주` : ""), PENDING.has(o.outcome) ? "pending" : null] },
      ],
      items: orders,
      empty: "당일 주문 없음",
      onRow: (tr, o) => {
        if (isNew(orderKey(o))) mark(tr, "new", true);
        link(tr, o.symbol, orderKey(o), tr.childNodes[2].childNodes[0]);
      },
    }),
    orders.some((o) => o.reason)
      ? el(
          doc,
          "details",
          null,
          el(doc, "summary", null, "주문 사유 상세"),
          el(doc, "ul", { class: "reasons" }, orders.filter((o) => o.reason).map((o) => el(doc, "li", null, `${marketClock(o.decidedAt).slice(6)} ${o.name ? `${o.name} ` : ""}${o.symbol}: ${o.reason}`))),
        )
      : null,
  );
  const fillSection = el(
    doc,
    "section",
    { id: "sec-fills" },
    headed(doc, "Fills", fills.length ? `${fills.length}건` : null),
    grid(doc, {
      label: "fills",
      columns: [
        { key: "time", head: "시각", cell: (f) => el(doc, "span", null, String(f.time ?? "-"), newTag(fillKey(f))) },
        { key: "kind", head: "구분", cell: (f) => kindCell(f.virtual) },
        { key: "stock", head: "종목", cell: (f) => pickCell(f.symbol, f.name, `pick-${fillKey(f)}`) },
        { key: "side", head: "매매 구분", cell: (f) => [label(SIDES, f.side), f.side === "Buy" ? "buy" : "sell"] },
        { key: "qty", head: "체결수량", num: true, cell: (f) => won.format(f.quantity) },
        { key: "price", head: "체결가", num: true, cell: (f) => priceText(f.price) },
        { key: "amount", head: "체결금액", num: true, cell: (f) => money(f.amount) },
        { key: "cost", head: "수수료·세금", num: true, cell: (f) => money(Number(f.commission) + Number(f.tax)) },
        { key: "pnl", head: "실현손익", num: true, cell: (f) => [signedMoney(f.netPnL), tone(f.netPnL)] },
      ],
      items: fills,
      empty: a.virtual ? "당일 체결 없음" : "실제 주문의 체결은 당일 주문 내역의 상태에서 확인합니다",
      onRow: (tr, f) => {
        if (isNew(fillKey(f))) mark(tr, "new", true);
        link(tr, f.symbol, fillKey(f), tr.childNodes[2].childNodes[0]);
      },
    }),
  );

  // 6. The recent days: a scope (10 days, 20, all), the sums over it, two charts that follow each
  // other, and the table (sortable; a day opens to its details).
  const days = snapshot.days || { list: [] };
  const list = days.list || [];
  const daysBody = el(doc, "div", { class: "days-body" });
  const rangeButtons = [];
  const rangeGroup = list.length > RANGES[0]
    ? el(
        doc,
        "div",
        { class: "segmented", role: "group", "aria-label": "기간" },
        RANGES.filter((n) => n === 0 || n < list.length).map((n) => {
          const b = button(doc, n === 0 ? `전체 ${list.length}일` : `${n}일`, { "aria-pressed": String(state.range === n), "data-key": `range-${n}` }, () => {
            state.range = n;
            for (const [m, other] of rangeButtons) other.setAttribute("aria-pressed", String(m === n));
            drawDays();
          });
          rangeButtons.push([n, b]);
          return b;
        }),
      )
    : null;
  if (rangeGroup && !rangeButtons.some(([n]) => n === state.range)) state.range = 0;
  const drawDays = () => {
    const scoped = scopeDays(list, list.length > RANGES[0] ? state.range : 0);
    const chartLink = [];
    const rows = []; // { date, tr, detail, toggle }
    const openDay = (date, on) => {
      const r = rows.find((x) => x.date === date);
      if (!r) return;
      const isOpen = on ?? !state.open.includes(date);
      state.open = isOpen ? [...state.open.filter((d) => d !== date), date] : state.open.filter((d) => d !== date);
      reveal(r.detail, isOpen);
      r.toggle.setAttribute("aria-expanded", String(isOpen));
      mark(r.tr, "opened", isOpen);
    };
    const lightDay = (date) => {
      for (const r of rows) mark(r.tr, "lit", date !== null && r.date === date);
    };
    const series = scoped.days;
    const totals = series.length
      ? el(
          doc,
          "p",
          { class: "totals" },
          el(doc, "span", { class: "muted" }, `${state.range === 0 || list.length <= RANGES[0] ? "전체" : "최근"} ${series.length}일 실현손익 `),
          el(doc, "span", { class: `total-value ${tone(scoped.realized)}`.trim() }, signedMoney(scoped.realized)),
          el(doc, "span", { class: "muted" }, ` · 이익 ${scoped.wins}일 · 손실 ${scoped.losses}일`),
          scoped.equityChange !== null ? el(doc, "span", { class: "muted" }, ` · 평가금액 ${money(scoped.equity)} (기간 중 ${signedMoney(scoped.equityChange)})`) : null,
        )
      : null;
    const table = grid(doc, {
      label: "days",
      columns: [
        {
          key: "date",
          head: "날짜",
          cell: (d) => {
            const date = String(d.date ?? "-");
            return button(doc, date, { class: "disclose", "aria-expanded": "false", "aria-controls": `day-${date}`, "data-key": `day-${date}` }, () => openDay(date));
          },
          sort: (d) => String(d.date ?? ""),
          resetKey: "date",
        },
        { key: "pnl", head: "실현손익 (수수료·세금 차감 후)", num: true, cell: (d) => [signedMoney(d.realizedPnL), tone(d.realizedPnL)], sort: (d) => num(d.realizedPnL) },
        { key: "equity", head: "평가금액", num: true, cell: (d) => money(d.endEquity), sort: (d) => num(d.endEquity) },
        { key: "orders", head: "주문 · 체결", num: true, cell: (d) => `${won.format(d.ordersSubmitted)} · ${won.format(d.ordersFilled)}` },
      ],
      items: series,
      empty: "내역 없음",
      sort: state.daySort,
      onSort: (sort) => {
        state.daySort = sort;
        rows.length = 0; // the rows are made again; afterFill opens the open ones again
      },
      afterFill: () => {
        for (const r of rows) if (state.open.includes(r.date)) openDay(r.date, true);
      },
      onRow: (tr, d) => {
        const date = String(d.date ?? "-");
        rows.push({ date, tr, toggle: tr.childNodes[0].childNodes[0] });
      },
      details: (d, span) => {
        const date = String(d.date ?? "-");
        const pair = (k, v, cls) => el(doc, "span", { class: "pair" }, el(doc, "span", { class: "pair-label" }, k), el(doc, "span", { class: cls || null }, v));
        const tr = el(
          doc,
          "tr",
          { class: "detail", id: `day-${date}`, hidden: true },
          el(
            doc,
            "td",
            { colspan: String(span) },
            el(
              doc,
              "div",
              { class: "pairs" },
              pair("주문", `${won.format(d.ordersSubmitted)}건`),
              pair("체결", `${won.format(d.ordersFilled)}건`),
              pair("미체결", `${won.format(d.ordersLapsed ?? 0)}건`),
              pair("거부", `${won.format(d.ordersRefused ?? 0)}건`),
              pair("수수료", money(d.commission)),
              pair("세금", money(d.tax)),
              pair("시작 평가금액", money(d.startEquity)),
              pair("마감 평가금액", money(d.endEquity)),
              num(d.positionsLeft) ? pair("넘긴 보유", `${won.format(d.positionsLeft)}종목`, "warn") : null,
              pair("레시피", (d.recipeIds || []).join(", ") || "-"),
            ),
          ),
        );
        rows[rows.length - 1].detail = tr;
        return tr;
      },
    });
    const pick = (date) => {
      openDay(date, true);
      lightDay(date);
    };
    daysBody.replaceChildren(
      ...[
        totals,
        el(
          doc,
          "div",
          { class: "charts" },
          chart(doc, { kind: "line", title: "Equity", points: chartSeries(series, "endEquity"), width: column, describe: money, link: chartLink, onDay: lightDay, onPick: pick, key: "chart-line" }),
          chart(doc, { kind: "bars", title: "Realized P&L", points: chartSeries(series, "realizedPnL"), width: column, describe: signedMoney, link: chartLink, onDay: lightDay, onPick: pick, key: "chart-bars" }),
        ),
        table,
      ].filter(Boolean),
    );
    root.showDay = (date) => {
      for (const show of chartLink) show.byDate(date);
    };
    root.chartDay = () => chartLink[0]?.current();
  };
  const daysSection = el(
    doc,
    "section",
    { class: "days", id: "sec-days" },
    el(doc, "div", { class: "section-head" }, headed(doc, "Daily P&L", null), rangeGroup),
    days.virtual ? el(doc, "p", { class: "note" }, "가상 체결 결과입니다 (DryRun, 실제 매매 아님).") : null,
    days.note ? el(doc, "p", { class: "muted note" }, days.note) : null,
    daysBody,
  );
  drawDays();

  root.append(
    el(
      doc,
      "div",
      { class: "columns" },
      el(doc, "div", { class: "column today" }, selection, holdings, orderSection, fillSection),
      el(doc, "div", { class: "column" }, daysSection),
    ),
  );

  // 7. Reference: market and recipe, side by side on a wide screen.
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
    el(
      doc,
      "div",
      { class: "columns reference" },
      el(
        doc,
        "div",
        { class: "column" },
        section(
          doc,
          "Market",
          { id: "sec-market" },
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
      ),
      el(
        doc,
        "div",
        { class: "column" },
        section(
          doc,
          "Recipe",
          { id: "sec-recipe" },
          kv(doc, recipeRows),
          r.evidence !== null && r.evidence !== undefined
            ? el(doc, "details", null, el(doc, "summary", null, "백테스트 결과 (참고용)"), el(doc, "pre", null, JSON.stringify(r.evidence, null, 2)))
            : null,
        ),
      ),
    ),
  );

  if (state.symbol !== null && !linked.some((x) => x.symbol === state.symbol)) state.symbol = null;
  select(state.symbol);
  mark(root, "live", mode.kind === "live");
  mark(root, "settled", Boolean(options.settled || options.still));
  return { mode: mode.kind, fresh: fresh.state, changed: Boolean(change && !change.same && change.count) };
}

// ---- The page around the status (browser only: app.js and the preview) ----------------

const WEEKDAYS = ["일", "월", "화", "수", "목", "금", "토"];

/**
 * The masthead's dateline: the day the snapshot speaks of and when the server wrote it, in the
 * market's clock ("2026년 12월 18일 금요일 · 10:05 업데이트 (한국 시간)").
 */
export function dateline(snapshot) {
  const written = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(String(snapshot?.generatedAt ?? ""));
  const day = /^(\d{4})-(\d{2})-(\d{2})$/.exec(String(snapshot?.session?.date ?? "")) || written;
  if (!day) return "업데이트 시각 알 수 없음";
  const [y, m, d] = [day[1], day[2], day[3]].map(Number);
  const weekday = WEEKDAYS[new Date(Date.UTC(y, m - 1, d)).getUTCDay()];
  const time = written ? ` · ${written[4]}:${written[5]} 업데이트 (한국 시간)` : "";
  return `${y}년 ${m}월 ${d}일 ${weekday}요일${time}`;
}

/**
 * Draws the snapshot again without losing the reader's place: the focused control (and a chart's day),
 * tables pushed sideways, the picked stock, the scope and open days (root.viewState). Sets the page's
 * edge and title for real orders and a stale server.
 */
export function redraw(output, snapshot, { previous = null, settled = false, still = false, now = new Date() } = {}) {
  const doc = output.ownerDocument;
  const active = doc.activeElement && output.contains(doc.activeElement) ? doc.activeElement.getAttribute("data-key") : null;
  const day = active && active.startsWith("chart-") ? output.chartDay?.() : null;
  const scrolls = [...output.querySelectorAll(".scroll")].map((box) => box.scrollLeft);
  const result = render(snapshot, output, now, { previous, settled, still, state: output.viewState });
  output.querySelectorAll(".scroll").forEach((box, i) => {
    if (scrolls[i]) box.scrollLeft = scrolls[i];
  });
  if (active) {
    const again = [...output.querySelectorAll("[data-key]")].find((n) => n.getAttribute("data-key") === active);
    if (day) output.showDay?.(day);
    again?.focus({ preventScroll: true });
  }
  doc.documentElement.setAttribute("data-mode", result.mode);
  const line = typeof doc.getElementById === "function" ? doc.getElementById("dateline") : null;
  if (line) {
    line.textContent = dateline(snapshot);
    reveal(line, true);
  }
  doc.title = `${result.mode === "live" ? "LIVE TRADING · " : ""}${result.fresh === "stale" ? "Server not responding · " : ""}stonk status`;
  return result;
}

/**
 * The keyboard shortcuts (listed in index.html): R refresh, 1-4 go to a section, ? the list, Esc
 * clears the picked stock or closes the list. Keys are read by their place on the keyboard
 * (event.code), so they work with the Korean layout on too. Not while typing in a field.
 */
export function wireKeys(doc, { output, refresh, keysToggle, keysPanel }) {
  const setKeys = (on) => {
    keysPanel.hidden = !on;
    keysToggle.setAttribute("aria-expanded", String(on));
  };
  keysToggle.addEventListener("click", () => setKeys(keysPanel.hidden));
  const sections = { Digit1: "sec-day", Digit2: "sec-holdings", Digit3: "sec-orders", Digit4: "sec-days" };
  const reduced = () => doc.defaultView?.matchMedia?.("(prefers-reduced-motion: reduce)").matches;
  doc.addEventListener("keydown", (event) => {
    if (event.defaultPrevented || event.ctrlKey || event.metaKey || event.altKey || event.isComposing) return;
    const t = event.target;
    if (t && (t.tagName === "INPUT" || t.tagName === "TEXTAREA" || t.tagName === "SELECT" || t.isContentEditable)) return;
    if (event.key === "Escape") {
      if (output.clearPick?.()) event.preventDefault();
      else if (!keysPanel.hidden) {
        setKeys(false);
        keysToggle.focus();
      }
      return;
    }
    if (output.hidden) return;
    if (event.code === "Slash" && event.shiftKey) {
      event.preventDefault();
      setKeys(keysPanel.hidden);
      return;
    }
    if (event.shiftKey) return;
    if (event.code === "KeyR") {
      event.preventDefault();
      refresh();
      return;
    }
    const target = sections[event.code] && doc.getElementById(sections[event.code]);
    if (!target) return;
    event.preventDefault();
    target.scrollIntoView({ block: "start", behavior: reduced() ? "auto" : "smooth" });
    const heading = target.querySelector("h2");
    if (heading) {
      heading.setAttribute("tabindex", "-1");
      heading.focus({ preventScroll: true });
    }
  });
}
