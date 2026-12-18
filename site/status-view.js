// Turns a decrypted status snapshot into the page (docs/dashboard.md).
// Every value from the file goes into the page as text (textContent), never as HTML.

export const PHASES = {
  "before-open": "장 시작 전",
  open: "장중",
  "after-close": "장 마감 뒤",
  "closed-day": "휴장일",
  unknown: "모름 (장 운영 정보를 아직 받지 못함)",
};

export const CALENDAR = { open: "거래일", closed: "휴장일", unknown: "모름" };

export const TRIGGERS = {
  start: "워커가 시작할 때",
  interval: "정기 보고",
  session: "장이 열리거나 닫힐 때",
  "day-result": "하루 결과가 나왔을 때",
  stopping: "워커가 멈출 때 (마지막 보고)",
};

export const SIDES = { Buy: "매수", Sell: "매도" };
export const ORDER_TYPES = { Market: "시장가", Limit: "지정가" };
export const PURPOSES = { Signal: "규칙", Flatten: "마감 전 정리" };
export const OUTCOMES = {
  // virtual
  waiting: "기다림",
  filled: "체결",
  lapsed: "체결 안 되고 사라짐",
  refused: "거부",
  // real order records
  Intended: "보내는 중",
  NotSent: "보내지 않음",
  Refused: "증권사가 거절",
  Open: "미체결",
  Filled: "체결",
  Canceled: "취소",
  Rejected: "거절",
  Unknown: "결과 모름",
  NotCreated: "만들어지지 않음",
};

const label = (table, value) => (value in table ? table[value] : String(value ?? "-"));

/**
 * How old the snapshot is, and whether that is too old. The worker writes one at least
 * every intervalSeconds; the publisher runs every 5 minutes and the file's host caches
 * for up to about 5 minutes, so a snapshot is called stale after 2 intervals + 10 minutes.
 */
export function freshness(snapshot, now = new Date()) {
  const generated = new Date(snapshot.generatedAt);
  if (Number.isNaN(generated.getTime())) {
    return { state: "unknown", ageMinutes: null, staleAfterMinutes: null, text: "보고 시각을 알 수 없습니다" };
  }
  const interval = Number.isFinite(snapshot.intervalSeconds) && snapshot.intervalSeconds > 0 ? snapshot.intervalSeconds : 300;
  const staleAfterMinutes = Math.round((2 * interval) / 60 + 10);
  const ageMinutes = Math.floor((now.getTime() - generated.getTime()) / 60000);
  let state = ageMinutes > staleAfterMinutes ? "stale" : "fresh";
  if (snapshot.trigger === "stopping") state = "stopped";
  let text;
  if (ageMinutes < -2) text = "보고 시각이 이 기기의 시계보다 앞섭니다 (시계를 확인하십시오)";
  else if (ageMinutes < 1) text = "방금 전";
  else if (ageMinutes < 60) text = `${ageMinutes}분 전`;
  else if (ageMinutes < 48 * 60) text = `${Math.floor(ageMinutes / 60)}시간 ${ageMinutes % 60}분 전`;
  else text = `${Math.floor(ageMinutes / 1440)}일 전`;
  return { state, ageMinutes, staleAfterMinutes, text };
}

const won = new Intl.NumberFormat("ko-KR", { maximumFractionDigits: 0 });
const price = new Intl.NumberFormat("ko-KR", { maximumFractionDigits: 2 });

export function money(value) {
  if (value === null || value === undefined || !Number.isFinite(Number(value))) return "-";
  return `${won.format(Math.round(Number(value)))}원`;
}

export function signedMoney(value) {
  if (value === null || value === undefined || !Number.isFinite(Number(value))) return "-";
  const n = Math.round(Number(value));
  return `${n > 0 ? "+" : ""}${won.format(n)}원`;
}

export function priceText(value) {
  if (value === null || value === undefined || !Number.isFinite(Number(value))) return "-";
  return price.format(Number(value));
}

export function tone(value) {
  const n = Number(value);
  if (!Number.isFinite(n) || n === 0) return "";
  return n > 0 ? "up" : "down";
}

/** "2026-12-18T10:05:00+09:00" -> "12-18 10:05" in the market's own clock (the text as written). */
export function marketClock(value) {
  if (typeof value !== "string") return "-";
  const m = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})/.exec(value);
  return m ? `${m[2]}-${m[3]} ${m[4]}:${m[5]}` : value;
}

/** The mode line: the first, largest thing on the page. */
export function modeSummary(snapshot) {
  const mode = snapshot.mode || {};
  if (mode.dryRun !== false) {
    return {
      kind: "dryrun",
      title: "가상 체결 (DryRun)",
      detail: "주문을 증권사에 보내지 않습니다. 실제 분봉에 가상으로 체결해 셉니다.",
    };
  }
  return {
    kind: "live",
    title: "실제 주문",
    detail: "DryRun이 꺼져 있습니다. 주문이 실제 계좌로 갑니다.",
  };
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

function section(doc, title, ...body) {
  return el(doc, "section", null, el(doc, "h2", null, title), ...body);
}

function facts(doc, rows) {
  return el(
    doc,
    "dl",
    { class: "facts" },
    rows.filter(Boolean).flatMap(([k, v, cls]) => [el(doc, "dt", null, k), el(doc, "dd", cls ? { class: cls } : null, v)]),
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
      null,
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

/** Fills root with the snapshot. now: the time to measure the snapshot's age against. */
export function render(snapshot, root, now = new Date()) {
  const doc = root.ownerDocument;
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
      killed ? el(doc, "p", { class: "mode-kill" }, "킬 스위치: 매매가 꺼져 있습니다 (Risk:TradingEnabled=false)") : null,
    ),
  );

  // 2. Freshness.
  const fresh = freshness(snapshot, now);
  const freshText = {
    fresh: "서버가 보고하고 있습니다",
    stale: `오래된 보고입니다: ${fresh.staleAfterMinutes}분 넘게 새 보고가 없습니다. 서버나 워커가 멈췄거나, 올리는 유닛이 실패했을 수 있습니다.`,
    stopped: "워커가 멈추면서 남긴 마지막 보고입니다 (업데이트나 재시작이면 곧 새 보고가 옵니다).",
    unknown: "보고 시각을 알 수 없습니다",
  }[fresh.state];
  const worker = snapshot.worker || {};
  root.append(
    el(
      doc,
      "section",
      { class: `fresh fresh-${fresh.state}`, role: fresh.state === "fresh" ? null : "alert" },
      el(doc, "p", { class: "fresh-age" }, `마지막 보고: ${fresh.text}`, el(doc, "span", { class: "muted" }, ` (${marketClock(snapshot.generatedAt)}, 한국 시간)`)),
      el(doc, "p", null, freshText),
      el(
        doc,
        "p",
        { class: "muted small" },
        `보고 까닭: ${label(TRIGGERS, snapshot.trigger)} · 버전 ${worker.version ?? "-"} (${String(worker.commit ?? "-").slice(0, 7)}) · 워커 시작 ${marketClock(worker.startedAt)}`,
      ),
    ),
  );

  // 3. The market day.
  const s = snapshot.session || {};
  root.append(
    section(
      doc,
      "오늘의 장",
      facts(doc, [
        ["날짜", s.date ?? "-"],
        ["지금", label(PHASES, s.phase)],
        ["장 운영 정보", label(CALENDAR, s.calendar)],
        s.regularOpen ? ["정규장", `${s.regularOpen} ~ ${s.regularClose ?? "-"}`] : null,
        ["새 매수 마감", s.newEntryCutoff ?? "-"],
        ["장 마감 전 정리", s.flattenAt ?? "끔"],
      ]),
    ),
  );

  // 4. Recipe.
  const r = snapshot.recipe || {};
  const recipeRows = [
    ["쓰는가", r.inUse ? "예, 오늘 이 레시피로 매매합니다" : "아니오", r.inUse ? "ok" : "warn"],
    r.reason ? ["까닭", r.reason] : null,
    r.id ? ["id", r.id] : null,
    r.ruleType ? ["규칙", r.ruleType] : null,
    r.numbers ? ["숫자", Object.entries(r.numbers).map(([k, v]) => `${k}=${v}`).join(", ")] : null,
    r.validFrom ? ["쓸 수 있는 날", `${r.validFrom} ~ ${r.validTo}`] : null,
    r.createdAt ? ["만든 시각", marketClock(r.createdAt)] : null,
    r.sha256 ? ["파일 SHA-256", el(doc, "code", { class: "hash" }, r.sha256)] : null,
    r.loopRecipeId && r.loopRecipeId !== r.id ? ["매매 루프가 아직 쓰는 것", `${r.loopRecipeId} (보유가 정리되면 바뀝니다)`] : null,
  ];
  root.append(
    section(
      doc,
      "레시피",
      facts(doc, recipeRows),
      r.evidence !== null && r.evidence !== undefined
        ? el(doc, "details", null, el(doc, "summary", null, "근거 (evidence, 정보일 뿐)"), el(doc, "pre", null, JSON.stringify(r.evidence, null, 2)))
        : null,
    ),
  );

  // 5. Holdings.
  const a = snapshot.account || {};
  root.append(
    section(
      doc,
      "보유",
      a.problem ? el(doc, "p", { class: "warn note" }, a.problem) : null,
      facts(doc, [
        a.virtual
          ? ["구분", "가상 계좌 (DryRun). 실제 계좌가 아닙니다."]
          : ["구분", "실제 계좌: 이 프로그램이 산 것 (주문 기록 기준. 손으로 산 주식은 없음)", "real"],
        a.day ? ["계좌의 날", `${a.day}${a.dayClosed ? " (마감됨)" : ""}`] : null,
        a.cash !== null && a.cash !== undefined ? ["현금", money(a.cash)] : null,
        ["오늘의 실현손익 (비용 뒤)", a.realizedToday === null || a.realizedToday === undefined ? "모름" : signedMoney(a.realizedToday), tone(a.realizedToday)],
        a.lastBarTime ? ["마지막으로 받은 분봉", a.lastBarTime] : null,
      ]),
      table(
        doc,
        ["종목", ["수량", "num"], ["평균 매수가", "num"], ["마지막 가격", "num"]],
        (a.positions || []).map((p) => [stock(doc, p.symbol, p.name), won.format(p.quantity), priceText(p.averagePrice), priceText(p.lastPrice)]),
        "보유 없음",
      ),
    ),
  );

  // 6. Today's orders and fills.
  const orders = snapshot.orders || [];
  const fills = snapshot.fills || [];
  root.append(
    section(
      doc,
      "오늘의 주문",
      table(
        doc,
        ["시각", "구분", "종목", "방향", ["수량", "num"], ["가격", "num"], "까닭", "결과"],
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
        "오늘 주문 없음",
      ),
      orders.some((o) => o.reason)
        ? el(
            doc,
            "details",
            null,
            el(doc, "summary", null, "주문의 사유"),
            el(doc, "ul", { class: "reasons" }, orders.filter((o) => o.reason).map((o) => el(doc, "li", null, `${marketClock(o.decidedAt).slice(6)} ${o.name ? `${o.name} ` : ""}${o.symbol}: ${o.reason}`))),
          )
        : null,
    ),
    section(
      doc,
      "오늘의 체결",
      table(
        doc,
        ["시각", "구분", "종목", "방향", ["수량", "num"], ["가격", "num"], ["금액", "num"], ["수수료+세금", "num"], ["실현손익", "num"]],
        fills.map((f) => [
          f.time,
          kindCell(f.virtual),
          stock(doc, f.symbol, f.name),
          [label(SIDES, f.side), f.side === "Buy" ? "buy" : "sell"],
          won.format(f.quantity),
          priceText(f.price),
          money(f.amount),
          money(Number(f.commission) + Number(f.tax)),
          [f.netPnL === null || f.netPnL === undefined ? "-" : signedMoney(f.netPnL), tone(f.netPnL)],
        ]),
        a.virtual ? "오늘 체결 없음" : "실제 주문 모드에서는 체결을 주문 표의 결과로 봅니다",
      ),
    ),
  );

  // 7. Recent days.
  const days = snapshot.days || { list: [] };
  root.append(
    section(
      doc,
      "지난 날의 결과",
      days.virtual ? el(doc, "p", { class: "note" }, "가상 결과입니다 (DryRun). 실제 매매가 아닙니다.") : null,
      days.note ? el(doc, "p", { class: "muted note" }, days.note) : null,
      table(
        doc,
        ["날짜", ["실현손익 (비용 뒤)", "num"], ["끝 평가액", "num"], ["주문", "num"], ["체결", "num"], "레시피"],
        (days.list || []).map((d) => [
          d.date,
          [signedMoney(d.realizedPnL), tone(d.realizedPnL)],
          money(d.endEquity),
          won.format(d.ordersSubmitted),
          won.format(d.ordersFilled),
          (d.recipeIds || []).join(", ") || "없음",
        ]),
        "아직 없음",
      ),
    ),
  );
}
