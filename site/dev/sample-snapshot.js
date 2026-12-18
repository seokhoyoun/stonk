// A MADE-UP status snapshot for previewing the page and for the tests. Every value
// here is invented: no real holdings, orders, results or amounts (docs/dashboard.md).
// The stock names are made up too ("예시..."); 000002 has none, to show a code alone.
export function sampleSnapshot({ now = new Date(), live = false, stopping = false, minutesOld = 0 } = {}) {
  const at = new Date(now.getTime() - minutesOld * 60000);
  const kst = (d) => {
    const k = new Date(d.getTime() + 9 * 3600000).toISOString().slice(0, 19);
    return `${k}+09:00`;
  };
  const date = kst(at).slice(0, 10);
  return {
    kind: "stonk-status",
    schemaVersion: 1,
    generatedAt: kst(at),
    trigger: stopping ? "stopping" : "interval",
    intervalSeconds: 300,
    worker: { version: "0.0.0-example", commit: "0000000000000000000000000000000000000000", startedAt: kst(new Date(at.getTime() - 3 * 3600000)) },
    mode: { dryRun: !live, tradingEnabled: true, virtualFills: !live },
    session: {
      date,
      marketTime: kst(at),
      calendar: "open",
      phase: "open",
      regularOpen: "09:00",
      regularClose: "15:30",
      flattenAt: "15:15",
      newEntryCutoff: "15:10",
    },
    recipe: {
      inUse: !live,
      reason: live ? "DryRun이 꺼져 있습니다. 레시피는 가상 체결(DryRun)에서만 쓰므로 읽지도 않고, 규칙은 매매하지 않습니다." : null,
      id: live ? null : "example-orb-0001",
      ruleType: live ? null : "opening-range-breakout",
      numbers: live ? null : { exitByMinute: 300, rangeMinutes: 15, stopLossPercent: 1.0, takeProfitPercent: 1.5 },
      validFrom: live ? null : date,
      validTo: live ? null : date,
      createdAt: live ? null : "2026-12-18T18:00:00+09:00",
      sha256: live ? null : "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
      evidence: live ? null : { note: "EXAMPLE ONLY. Made-up numbers, tested on no data." },
      loopRecipeId: live ? null : "example-orb-0001",
    },
    account: {
      virtual: !live,
      source: live ? "order-records" : "virtual-account",
      day: date,
      dayClosed: false,
      initialCash: live ? null : 10000000,
      cash: live ? null : 9001234,
      realizedToday: live ? null : 4321,
      lastBarTime: live ? null : "10:04",
      positions: [{ symbol: "000001", name: "예시전자", quantity: 10, averagePrice: 50000, lastPrice: 50500 }],
      problem: null,
    },
    orders: [
      { virtual: !live, decidedAt: `${date}T09:16:00+09:00`, symbol: "000001", name: "예시전자", side: "Buy", type: "Market", quantity: 10, price: 0, purpose: "Signal", outcome: live ? "Filled" : "filled", filledQuantity: live ? 10 : null, filledAmount: live ? 500000 : null, reason: "recipe example-orb-0001 (opening-range-breakout): EXAMPLE" },
      { virtual: !live, decidedAt: `${date}T09:31:00+09:00`, symbol: "000002", name: null, side: "Buy", type: "Market", quantity: 5, price: 0, purpose: "Signal", outcome: live ? "Canceled" : "lapsed", filledQuantity: null, filledAmount: null, reason: null },
    ],
    fills: live ? [] : [
      { virtual: true, time: "09:17", symbol: "000001", name: "예시전자", side: "Buy", quantity: 10, price: 50000, amount: 500000, commission: 250, tax: 0, netPnL: null },
    ],
    days: live
      ? { virtual: false, note: "DryRun이 꺼져 있어 가상 결과를 읽지 않습니다. 실제 주문의 날마다 결과는 아직 따로 기록하지 않습니다.", list: [] }
      : {
          virtual: true,
          note: null,
          list: [
            { date: "2026-12-17", realizedPnL: -1200, commission: 500, tax: 1000, startEquity: 10000000, endEquity: 9998800, endCash: 9998800, ordersSubmitted: 4, ordersFilled: 4, ordersLapsed: 0, ordersRefused: 0, positionsLeft: 0, recipeIds: ["example-orb-0001"] },
            { date: "2026-12-16", realizedPnL: 2500, commission: 500, tax: 1000, startEquity: 9997500, endEquity: 10000000, endCash: 10000000, ordersSubmitted: 2, ordersFilled: 2, ordersLapsed: 0, ordersRefused: 0, positionsLeft: 0, recipeIds: [] },
          ],
        },
  };
}
