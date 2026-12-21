# 규칙과 레시피

매매 규칙은 사람이 하나씩 고르지 않는다. 연구용 PC가 과거 분봉으로 규칙의 숫자를 찾아 **레시피**로 만들고, 서버는 그 레시피대로 매매한다 (설계: 이슈 #19). 이 문서는 두 쪽이 함께 쓰는 부분을 다룬다: 규칙의 종류와 숫자, 레시피 파일의 형식, 서버가 레시피를 읽고 쓰는 방법, 검증 도구로 레시피를 돌리는 법, 레시피가 연구용 PC에서 서버로 오는 길.

숫자를 찾는 탐색, 앞뒤 기간 확인, 순위는 [rule-search.md](rule-search.md)에 있다 (검증 도구의 `search` 명령). 연구용 PC의 데이터는 [data-sync.md](data-sync.md). 규칙을 작은 블록의 조합으로 쓰는 설계는 [rule-blocks.md](rule-blocks.md)에 있다. 서버는 그 조합을 담은 **레시피 형식 2**를 읽고 돌린다 ([형식 2: 블록 조합](#형식-2-블록-조합)). 연구용 PC의 `search`는 `--holding on`(보유 방식도 찾음)이면 1등에 따라 형식 2나 3을, `--blocks on`이면 형식 2를, 기본(`--blocks off`, 옛 두 종류의 숫자만 찾음)이면 형식 1을 쓰고, `no-trade`는 언제나 형식 1로 쓴다 ([rule-search.md의 "레시피의 형식"](rule-search.md#레시피의-형식)).

| | 형식 1 | 형식 2 |
| --- | --- | --- |
| 담는 것 | 규칙 종류(`opening-range-breakout`, `oversold-rebound`, `no-trade`)와 숫자 | 진입 블록 1~3개의 묶음, 청산 숫자 셋, 선택 청산 둘 |
| `search`가 쓸 때 | `--blocks off`(기본), `--recipe-format 1`, 그리고 모든 `no-trade` | `--blocks on`(기본 형식), `--recipe-format 2` |
| 읽는 서버 | 모든 판 | v0.14.0 이상 (옛 판은 "모르는 `formatVersion`"으로 받지 않고 매매하지 않음) |
| 같은 규칙 | 옛 종류 하나 | 그 종류의 블록 하나에 선택 청산 없음 (똑같이 매매한다, [rule-blocks.md](rule-blocks.md) 1.5) |

[holding-period.md](holding-period.md)의 여러 날 들고 가는 레시피는 **형식 3**(형식 2에 `holding` 한 칸)이다. 서버는 H8을 담은 판부터 형식 3을 읽고 **가상 체결(DryRun)에서만** 돌린다 ([형식 3: 보유 방식](#형식-3-보유-방식)). 형식 1·2는 언제나 당일 매매이고 그 뜻과 서버의 동작은 바뀌지 않는다.

이 문서가 다루지 않는 것 (이슈 #19의 뒤 단계): **실제 주문에 레시피를 쓰기 위한 승인**. 승인 절차가 없으므로 지금 레시피는 **가상 체결(DryRun)에서만** 쓴다. 서버가 레시피를 받아 오는 것도 이것을 바꾸지 않는다.

> 이 문서와 [docs/recipe-examples](recipe-examples)의 숫자는 모두 **지어낸 예**다. 어느 데이터로도 시험하지 않았고, 어느 규칙이 돈을 번다는 뜻이 아니다.

## 규칙

규칙은 **종류**와 **숫자 몇 개**로 모두 정해진다. 레시피에는 코드나 식을 넣을 수 없고, 서버는 아래 표에 있는 종류만 안다. 규칙 클래스는 `Stonk.Core/Rules`에 있고, 실전 워커와 검증 도구가 같은 클래스를 쓴다 (`ITradingStrategy`).

모든 종류가 함께 지키는 것:

- **사기만 하고, 현금으로만 산다.** 공매도, 신용, 미수는 없다. 한 종목에 보유는 하나다 (보유 중에는 더 사지 않는다).
- **감시 종목 안에서만.** 규칙은 매매 루프가 넘겨 주는 종목(마법공식 피드의 상위 종목)에서만 불린다.
- **매수 한 번의 크기는 레시피가 정하지 않는다.** `Risk:MaxSingleOrderAmount`(1회 주문 한도)와 주문 가능 현금을 1.003으로 나눈 값(수수료 몫) 가운데 작은 금액을 방금 끝난 봉의 종가로 나눈 정수 주다.
- **팔 때는 보유 전량을 시장가로.** 이익 실현(`takeProfitPercent`), 손절(`stopLossPercent`), 보유 마감(`exitByMinute`) 셋 가운데 먼저 오는 것. 값은 방금 끝난 봉의 종가를 평균 매수가에 견준다.
- **15:15의 장 마감 전 정리는 그대로 돈다.** `exitByMinute`가 그보다 늦어도 정리가 먼저 판다.
- **미래를 보지 않는다.** 규칙은 받은 `StrategyContext`(그날의 끝난 봉들, 보유)만 보고, 호출 사이에 아무것도 기억하지 않는다. 그래서 검증과 실전에서, 그리고 재시작 뒤에도 같게 판단한다. 시험이 두 규칙 모두 `LookAheadProbe`로 확인한다.
- 시각은 장 시작(`Risk:MarketSession:MarketOpenTime`, 09:00)에서 센 분이다. 장이 늦게 여는 날(수능일 등)에는 장 초반 구간에 봉이 없어 장 초반 고가 돌파는 그날 사지 않는다.

### `opening-range-breakout` (장 초반 고가 돌파)

장 시작부터 `rangeMinutes`분 동안 시작한 봉들의 고가 가운데 가장 높은 값을 "장 초반 고가"로 잡는다. 그 뒤의 봉 가운데 **처음으로** 종가가 그 값을 넘은 봉이 끝날 때 산다. 한 번 넘은 뒤 다시 넘는 것은 새 돌파로 보지 않는다 (판 뒤에도 그날 그 종목은 다시 사지 않는다).

| 숫자 | 범위 | 뜻 |
| --- | --- | --- |
| `rangeMinutes` | 5 ~ 120, 정수 | 장 초반 구간의 길이 (분) |
| `takeProfitPercent` | 0.2 ~ 20 | 평균 매수가보다 이만큼(%) 오르면 판다 |
| `stopLossPercent` | 0.2 ~ 20 | 평균 매수가보다 이만큼(%) 내리면 판다 |
| `exitByMinute` | 10 ~ 375, 정수 | 장 시작에서 이 분이 지나면 보유를 팔고 새로 사지 않는다 (375 = 15:15). `rangeMinutes`보다 커야 한다 |

### `oversold-rebound` (과하게 빠진 뒤의 반등)

그날 지금까지의 고가, 그 고가 뒤의 가장 낮은 저가, 방금 끝난 봉의 종가를 본다. 저가가 고가보다 `dropPercent`% 이상 낮고, 종가가 그 저가보다 `reboundPercent`% 이상 높은 **첫 봉**이 끝날 때 산다. 바로 앞 봉에서 이미 그 조건이었으면 새로 사지 않는다. 조건이 사라졌다가 다시 생기면(새로 빠지고 새로 오르면) 다시 산다.

| 숫자 | 범위 | 뜻 |
| --- | --- | --- |
| `dropPercent` | 0.5 ~ 15 | 고가에서 그 뒤 저가까지 빠진 폭 (%) |
| `reboundPercent` | 0.1 ~ 5 | 그 저가에서 종가까지 오른 폭 (%) |
| `takeProfitPercent` | 0.2 ~ 20 | 위와 같다 |
| `stopLossPercent` | 0.2 ~ 20 | 위와 같다 |
| `exitByMinute` | 10 ~ 375, 정수 | 위와 같다 |

### `no-trade` (매매하지 않음)

숫자가 없다. 확인 기간에서 "아무것도 하지 않는 것"보다 나은 후보가 없을 때 탐색([rule-search.md](rule-search.md))이 내는 레시피다. 서버는 이 레시피로 아무 주문도 내지 않는다.

범위는 `RuleCatalog`(`src/Stonk.Core/Rules/RuleCatalog.cs`)에 있고 시험이 이 표와 맞춘다. 범위를 바꾸면 이 문서도 함께 바꾼다.

### `blocks` (블록 조합, 형식 2에서만)

진입 블록 1~3개를 AND로 묶고 청산 묶음을 붙인 규칙이다. 블록의 목록, 숫자와 범위, 묶는 규칙(같은 계열 둘 금지, 시간대 혼자 금지, 묶음이 "참이 아니었다가 참이 되는 봉"에서만 산다), 청산의 순서는 [rule-blocks.md](rule-blocks.md)의 1절에 있고 코드는 `BlockCatalog`(`src/Stonk.Core/Rules/Blocks`)다. 위의 "모든 종류가 함께 지키는 것"은 그대로다. 레시피에 쓰는 법은 [형식 2: 블록 조합](#형식-2-블록-조합).

## 레시피 파일

UTF-8 JSON 파일 하나. 64KB를 넘으면 받지 않는다. 형식은 두 가지다: **형식 1**(규칙 종류와 숫자, 아래)과 **형식 2**(블록 조합, [아래](#형식-2-블록-조합)). 예: [opening-range-breakout.json](recipe-examples/opening-range-breakout.json), [oversold-rebound.json](recipe-examples/oversold-rebound.json), [no-trade.json](recipe-examples/no-trade.json), 형식 2는 [blocks/gap-down-vwap-below.json](recipe-examples/blocks/gap-down-vwap-below.json).

```json
{
  "kind": "stonk-recipe",
  "formatVersion": 1,
  "id": "example-orb-0001",
  "createdAt": "2026-12-18T18:00:00+09:00",
  "validFrom": "2026-12-21",
  "validTo": "2026-12-31",
  "rule": {
    "type": "opening-range-breakout",
    "numbers": { "rangeMinutes": 15, "takeProfitPercent": 1.5, "stopLossPercent": 1.0, "exitByMinute": 300 }
  },
  "evidence": { "note": "EXAMPLE ONLY. The numbers are made-up ..." }
}
```

| 칸 | 필수 | 뜻 |
| --- | --- | --- |
| `kind` | 예 | 언제나 `"stonk-recipe"` |
| `formatVersion` | 예 | 형식 버전. `1`(이 절) 또는 `2`([블록 조합](#형식-2-블록-조합)). 다른 값은 받지 않는다 |
| `id` | 예 | 레시피의 이름. 영문자, 숫자, `.`, `_`, `-` 1~64자. 로그, 주문 기록(신호의 사유), 검증 보고서에 남는다 |
| `createdAt` | 예 | 만든 시각, 시간대와 함께 (ISO 8601) |
| `validFrom`, `validTo` | 예 | 쓸 수 있는 거래일 (한국 날짜, 양 끝 포함) |
| `rule.type` | 예 | 위의 규칙 종류 |
| `rule.numbers` | 숫자가 있는 종류는 예 | 그 종류의 숫자 **전부**. JSON 숫자로 쓴다 (`"15"` 같은 글자는 받지 않는다) |
| `evidence` | 아니오 | 탐색의 근거: 찾은 기간과 확인한 기간, 각 기간의 세후 수익, 가장 크게 잃은 폭, 거래 횟수 등. 아무 JSON이나 된다. **정보일 뿐이다.** 서버도 검증 도구도 이 값으로 아무것도 정하지 않는다 |

받지 않는 것 (그때 서버는 매매하지 않는다):

- JSON이 아니거나, 같은 칸이 두 번 있거나, **위 표에 없는 칸**이 있는 파일. 그래서 레시피에 `dryRun`, `maxSingleOrderAmount`, `maxDailyLoss`, 킬 스위치, 정리 시각 같은 것을 넣으면 그 레시피 전체를 받지 않는다. 이런 값은 서버 설정에만 있다.
- 모르는 `kind`, `formatVersion`, `rule.type`. 형식 1에 `"blocks"`를 쓴 것도 받지 않는다 (형식 2로 쓴다).
- 빠진 숫자, 모르는 숫자, 범위 밖의 숫자, 정수 칸의 소수, 함께 둘 수 없는 숫자(`exitByMinute` ≤ `rangeMinutes`).
- `validTo`가 `validFrom`보다 이른 것.

### 형식 2: 블록 조합

`formatVersion`이 `2`이면 `rule` 한 칸만 다르다. 나머지 칸(`kind`, `id`, `createdAt`, `validFrom`, `validTo`, `evidence`)과 그 검사는 형식 1과 같다 ([rule-blocks.md](rule-blocks.md#41-형식-버전-2)).

```json
{
  "kind": "stonk-recipe",
  "formatVersion": 2,
  "id": "example-blocks-0001",
  "createdAt": "2026-12-20T18:00:00+09:00",
  "validFrom": "2026-12-21",
  "validTo": "2026-12-31",
  "rule": {
    "type": "blocks",
    "entry": [
      { "block": "gap-down", "numbers": { "gapPercent": 3.0 } },
      { "block": "vwap-below", "numbers": { "distancePercent": 1.0 } }
    ],
    "exit": {
      "numbers": { "takeProfitPercent": 2.0, "stopLossPercent": 1.0, "exitByMinute": 300 },
      "previousCloseTarget": true,
      "vwapTarget": false
    }
  },
  "evidence": { "note": "EXAMPLE ONLY. The numbers are made-up ..." }
}
```

| 칸 | 필수 | 뜻 |
| --- | --- | --- |
| `rule.type` | 예 | 언제나 `"blocks"`. 형식 2에 다른 종류(`opening-range-breakout` 등)를 쓰면 받지 않는다. 그 종류는 형식 1로 쓰거나, 같은 이름의 블록 하나로 쓴다 |
| `rule.entry` | 예 | 진입 블록 **1~3개**의 목록. 하나하나가 `block`(블록 이름)과 `numbers`(그 블록의 숫자 **전부**)만 갖는다. 모두 참일 때(AND) 산다 |
| `rule.exit.numbers` | 예 | `takeProfitPercent`, `stopLossPercent`, `exitByMinute` 셋 전부 (범위는 위의 규칙 표와 같다) |
| `rule.exit.previousCloseTarget` | 아니오 | `true`면 종가가 전일 종가에 닿을 때 판다. 빠지면 `false` |
| `rule.exit.vwapTarget` | 아니오 | `true`면 종가가 그날 VWAP에 닿을 때 판다. 빠지면 `false` |

진입 블록의 이름과 숫자:

| 블록 | 숫자와 범위 |
| --- | --- |
| `opening-range-breakout` | `rangeMinutes` 5 ~ 120, 정수 |
| `oversold-rebound` | `dropPercent` 0.5 ~ 15, `reboundPercent` 0.1 ~ 5 |
| `gap-down`, `gap-up` | `gapPercent` 0.5 ~ 10 |
| `vwap-below`, `vwap-above` | `distancePercent` 0.3 ~ 5 |
| `rsi-rebound` | `period` 5 ~ 30, 정수. `level` 15 ~ 45 |
| `volume-surge` | `surgeMultiple` 2 ~ 20, `lookbackMinutes` 5 ~ 60, 정수 |
| `time-window` | `startMinute` 0 ~ 360, 정수. `lengthMinutes` 15 ~ 240, 정수. 혼자 쓸 수 없다 |

받지 않는 것 (형식 1의 것에 더해): 모르는 블록 이름, 블록 0개나 4개 이상, 같은 계열의 두 블록(`gap-down`과 `gap-up`, `vwap-below`와 `vwap-above`, 같은 블록 두 번), 시간대 혼자, 블록이나 청산의 빠진·모르는·범위 밖의 숫자, 함께 둘 수 없는 숫자(`exitByMinute` ≤ `rangeMinutes`, `exitByMinute` ≤ `startMinute` + 1), `rule`, 블록, `exit` 안의 모르는 칸(그래서 `trailingStop`, `maxDailyLoss`, 식 같은 것), `true`/`false`가 아닌 `previousCloseTarget`·`vwapTarget`. 받지 못하면 형식 1과 똑같이 서버는 매매하지 않는다.

서버는 형식 2를 블록 해석기(`BlockRule`)로 돌린다. 신호의 사유는 `recipe <id> (blocks): gap-down(gapPercent=3): ... & vwap-below(distancePercent=1): ...` 꼴로 어떤 블록으로 샀는지 남기고, 로그 줄은 `Recipe in use: id=..., rule=blocks, entry=[gap-down{gapPercent=3.0} & vwap-below{distancePercent=1.0}], exit=[...], optionalExits=[previous-close-target], valid=..., sha256=..., file=...`이다. 그날의 가상 결과와 상태 화면의 `numbers`에는 진입 블록의 숫자가 `<블록>.<숫자>`(예: `gap-down.gapPercent`)로, 청산의 숫자가 제 이름으로 한 목록에 든다.

**배포 순서**: 형식 2를 모르는 옛 워커는 형식 2 레시피를 "모르는 `formatVersion`"으로 받지 않고 매매하지 않는다 (받는 유닛의 `recipe verify`도 받지 않으므로 지금 놓인 레시피가 그대로 남는다). 그래서 **서버의 워커를 형식 2를 아는 판으로 먼저 올리고**, 그 뒤에 형식 2 레시피를 올린다 ([rule-blocks.md](rule-blocks.md#44-옛-레시피와의-호환)).

파일의 SHA-256은 로그와 `recipe check`에 앞 12자리가, 그날의 가상 결과 파일과 `recipe verify`에 64자리 전부가 찍힌다. 어느 파일로 매매했는지 가리기 위한 것이다. `search`도 쓴 `recipe.json`의 SHA-256을 찍으므로, 두 값이 같으면 연구용 PC에서 쓴 그 파일이 서버에 온 것이다. 레시피 안에 확인 값을 따로 넣지는 않는다 ([레시피와 가상 결과를 견주기](#레시피와-가상-결과를-견주기)).

### 형식 3: 보유 방식

형식 3은 형식 2의 `rule`에 `holding` 한 칸을 더한 것이다. 칸, 보유 방식 넷(`same-day`, `days`, `rebalance`, `open`), 일봉 진입 블록, 날을 넘기는 청산, 하루 한 번 판단(`decisionMinute`), 크기(`targetPositions`), 종목 비중 한도(`positionWeightPercent`, 선택, 여러 날만, 1~100: 있으면 서버의 `Risk:MaxPositionWeightPercent` 대신 씀)의 뜻과 받는 범위는 [holding-period.md](holding-period.md) 4절에 있다. 예: [holding/mf-monthly.json](recipe-examples/holding/mf-monthly.json)(마법공식을 사서 들고 달마다 리밸런싱, 9절), [holding/daily-breakout-swing.json](recipe-examples/holding/daily-breakout-swing.json)(20일 종가 돌파를 사서 많아야 5거래일 들고 감). 숫자는 모두 지어낸 것이다.

- **읽는 서버**: H8을 담은 판부터. 옛 판은 "모르는 `formatVersion`"으로 받지 않고 매매하지 않는다 (받는 유닛의 `recipe verify`도 받지 않으므로 지금 놓인 레시피가 남는다). 그래서 **서버의 워커를 먼저 올리고**, 그 뒤에 형식 3 레시피를 올린다.
- **`recipe verify`의 줄**: 끝에 ` format=3`이 붙는다 (`ok id=… sha256=… rule=blocks valid=… format=3`). 형식 1·2의 줄은 그대로다. 연구용 도구의 `stonk-research recipe verify`도 같은 줄이고, 예전의 `--research`는 같은 검사로 남겨 두었다.
- **`recipe check`**: 형식 3이면 크기 줄(`targetPositions`)과 여러 날 보유라는 줄, 여러 날이면 쓰는 종목 비중 한도와 그 출처(레시피의 `positionWeightPercent` 또는 서버의 `Risk:MaxPositionWeightPercent`)를 더 찍고, 일봉 블록이나 날을 넘기는 청산이 쓰는 서버 설정이 꺼져 있으면 경고한다: `MarketData:DailyBarsEnabled`가 `false`(일봉이 없어 일봉 판단을 하지 않음), `MarketData:PreviousCloseBasePriceEnabled`가 `true`인데 `MarketData:BasePriceEstimateEnabled`가 `false`(계수 표에 없는 날의 기준가를 모름).
- **DryRun이 꺼져 있으면** 형식 3도 읽지 않는다 (형식 1·2와 같은 문). 실제 주문의 승인은 따로이고, 여러 날 보유는 가상 체결로만 검증한다.

서버에서 형식 3이 하는 일 (holding-period.md 6절):

| 무엇 | 어떻게 |
| --- | --- |
| 보유의 표시 (6.1) | 형식 3의 매수는 그 레시피 파일의 SHA-256과 보유 방식을 가상 계좌의 보유(`virtual-state.json`)와 주문 기록의 매수 의도(`orders-*.jsonl`의 `holding`)에 남긴다. 표시가 없는 보유(형식 1·2의 것, H8 전의 기록)는 당일로 본다. 형식 1·2만 쓰면 이 칸들이 파일에 아예 쓰이지 않아 파일이 H8 전과 바이트까지 같다 |
| 장 마감 전 정리 (6.1) | 15:15부터 **당일 보유만** 판다 (가상과 실제 모두). 여러 날 보유는 넘기고 로그 한 줄: `Holding overnight: N position(s) of a multi-day style …`, 가상 계좌는 장 끝에 `[VIRTUAL] Holding overnight: N position(s), exposure=…% of equity …`. 장 끝에 남은 **당일** 보유만 지금처럼 오류로 남긴다 |
| 들고 있는 종목 (6.4) | 들고 있는 여러 날 보유는 감시 목록(피드 상위 `TopN`)에서 빠져도 규칙에 묻는다. 그 종목의 분봉·일봉·아침 기준가도 받는다. 순위(`exitRank`)는 피드 전체에서 읽는다. 사는 것은 지금처럼 감시 목록 안에서만이다 |
| 기준가를 모르는 날 (5.4) | 일봉으로 판단하는 형식 3 규칙은 그 종목의 기준가를 모르는 날(`PreviousCloseBasis.LastClose`: 계수 표에도 아침 추정에도 없음)에 사지 않고 여러 날 보유를 팔지 않는다. 하루 기다린다. 당일 보유의 청산과 형식 1·2는 그대로다. 로그: `Recipe: Buy of … is not made on …: the day's base price is not known …` (종목·날마다 한 번) |
| 레시피가 바뀌면 (6.2) | 지금 규칙이 형식 3이고 아직 들고 있으면(사는 중 포함) 새 레시피가 **바로** 새 규칙이 되고, 지금 규칙은 **물러나는 규칙**이 되어 자기 보유를 자기 청산으로 팔기만 한다 (`Recipe: recipe … retires: …`). 새 규칙은 물러나는 규칙이 든 종목을 사지 않는다. 물러나는 규칙은 하나까지라, 그것이 아직 들고 있는데 또 바뀌면 새 레시피는 기다린다 (`Recipe: the new recipe waits until the retiring rule …`). 지금 규칙이 형식 1·2면 지금처럼 보유가 없어질 때까지 기다린다 |
| 재시작 (6.2의 7) | 워커는 쓰는 형식 3 레시피의 복사본을 `Recipes:KeepDirectory`(기본 `/var/lib/stonk-worker/recipes`)에 `<sha256>.json`으로 남긴다. 재시작 뒤 보유의 SHA-256이 지금 레시피가 아니면 그 복사본으로 물러나는 규칙을 다시 세운다. 복사본이 없으면 그 보유는 어느 규칙도 팔지 않으므로 오류를 한 번 남긴다: `Recipe: holding(s) bought by recipe sha256=… have no rule … Sell them with 'Stonk.Worker positions close-all'` |
| 그날의 기록 | 형식 1·2와 같다. 물러나는 규칙이 판 날에는 그 레시피도 가상 결과의 `recipes`에 남는다 |

## `positions close-all`: 바로 모두 팔기

들고 있는 것을 기다리지 않고 바로 팔아야 할 때 (레시피를 버릴 때, 규칙을 잃은 보유, 사람이 정한 때) 쓴다. 명령은 **요청 파일만 쓰고**, 도는 워커가 매 루프에 그 파일을 보고 판다. 파는 길은 장 마감 전 정리와 같은 주문 길(`OrderExecutor`: 리스크 가드, 주문 기록, DryRun 문)이고, 보유 방식과 상관없이 프로그램이 산 것을 **모두** 판다. 손으로 산 주식은 지금처럼 건드리지 않는다.

```bash
# 요청. DryRun이면 가상 보유를, DryRun을 끈 서버면 주문 기록의 실제 보유를 판다.
sudo systemd-run --pty --wait --collect --uid=stonk --gid=stonk \
  -p EnvironmentFile=/etc/stonk/stonk.env \
  --working-directory=/opt/stonk/current \
  /opt/stonk/current/Stonk.Worker positions close-all

# 아직 팔기 전에 거두기
sudo systemd-run --pty --wait --collect --uid=stonk --gid=stonk \
  -p EnvironmentFile=/etc/stonk/stonk.env \
  --working-directory=/opt/stonk/current \
  /opt/stonk/current/Stonk.Worker positions close-all --cancel
```

- 요청 파일은 `Worker:CloseAllRequestFile`(기본 `/var/lib/stonk-worker/commands/close-all.json`). 끝 코드 0 = 썼다(또는 거뒀다), 1 = 쓰지 못했다, 2 = 사용법 오류.
- 워커는 장중(매수 마감과 상관없이 매도를 낼 수 있는 때)에 요청을 보면 로그 `Close-all started (positions close-all) …`를 남기고 판다. 그동안 규칙은 부르지 않는다. 팔 것도 열린 주문도 없어지면 요청 파일을 지우고 `positions close-all is done: …`를 남긴 뒤 규칙을 다시 부른다. 주문 사유는 `Close all (positions close-all)`(가상이면 `…, virtual)`)다.
- 장이 닫혀 있으면 다음 장이 열릴 때 판다. 워커가 꺼져 있으면 켜진 뒤 판다.
- 레시피는 그대로다. 지금 레시피가 다시 사지 않게 하려면 `no-trade` 레시피를 함께 올린다.

## 서버가 레시피를 쓰는 방법

워커의 규칙은 `RecipeStrategy`(`src/Stonk.Worker/Recipes`)다. 시작 로그의 `Strategy=recipe`가 그것이다.

| 무엇 | 어떻게 |
| --- | --- |
| 어디서 읽나 | `Recipes:FilePath`(환경 파일에서는 `Recipes__FilePath`). 기본값은 비어 있다: 레시피가 없고 매매하지 않는다 |
| **DryRun이 꺼져 있으면** | **레시피를 읽지도 않고 아무 신호도 내지 않는다.** 로그 한 줄: `Recipe: not applied because DryRun is off. ...`. 실제 주문에 레시피를 쓰려면 아직 없는 승인 절차가 있어야 한다 |
| 쓸 수 없는 레시피 | 파일이 없음, 읽을 수 없음, 모르는 종류·버전·블록, 범위 밖의 숫자, 받지 않는 블록 조합, 오늘이 쓸 수 있는 날이 아님: 아무 신호도 내지 않고(지금까지의 "신호 없음"과 같다) 이유를 한 줄 남긴다. `Recipe: none in use: <이유>. The rule trades nothing.` 이유가 바뀔 때만 다시 남긴다 |
| 쓰는 레시피 | `Recipe in use: id=..., rule=..., numbers=[...], valid=...., sha256=..., file=...` 한 줄 (형식 2는 `numbers` 대신 `entry=[...], exit=[...], optionalExits=[...]`). 신호의 사유는 `recipe <id> (<종류>): ...`로 시작하고(형식 2는 종류가 `blocks`) 그대로 주문 기록(`orders-*.jsonl`의 `reason`)에 남는다 |
| 파일이 바뀌면 | 매분 한 번 파일의 수정 시각과 크기를 본다. 바뀌었으면 다시 읽는다. 재시작은 필요 없다 |
| 보유 중에 바뀌면 | (지금 규칙이 형식 3이면 [형식 3](#형식-3-보유-방식)의 "레시피가 바뀌면": 새 레시피가 바로 쓰이고 지금 규칙은 물러난다.) 지금 규칙이 형식 1·2면 **그 규칙이 산 것을 들고 있는 동안에는 규칙을 바꾸지 않는다.** 그동안 지금 규칙은 팔 수만 있고 새로 사지 않는다 (`Recipe: the file changed (...). It takes over once nothing the current rule (...) bought is held; ...`). 보유가 없어지면(팔렸거나, 체결되지 않고 사라졌거나, 장 마감 전 정리로 팔렸으면) 새 레시피로 바꾼다. 새 파일이 쓸 수 없는 것이면 그때부터 매매하지 않는다 |
| 그날의 기록 | 레시피의 규칙으로 매매한 날은 그날의 가상 결과 파일(`virtual-result-YYYY-MM-DD.json`)의 `recipes`에 그 레시피의 id, 파일의 SHA-256, 규칙과 숫자, 쓸 수 있는 날, 처음 본 봉의 시각이 남는다 ([레시피와 가상 결과를 견주기](#레시피와-가상-결과를-견주기)). 로그: `[VIRTUAL] Virtual day … is traded by recipe <id> (sha256=…) …` |
| 날이 바뀌면 | 그날 쓸 수 있는 날인지 다시 본다. 정리가 켜져 있으면 새 날은 보유 없이 시작하므로 기다리던 레시피가 첫 봉에서 바뀐다. 정리를 끈 서버에서 쓸 수 있는 날이 지난 레시피의 보유가 남았으면, 그 규칙은 새로 사지 않고 자기 청산 조건으로 팔기만 한다 |

**레시피가 바꿀 수 없는 것**: 리스크 가드의 한도(1회 주문 한도, 일일 손실 한도, 매수 마감, 하루·1분 주문 횟수, 중복 주문 간격), DryRun, 킬 스위치(`Risk:TradingEnabled`), 장 마감 전 정리 시각, 주문의 한 길(`OrderExecutor`: 리스크 가드, 주문 기록, DryRun 문). 레시피 형식에 이 칸들이 아예 없고, 넣으면 레시피 전체를 받지 않는다. 규칙의 신호는 지금까지와 같은 길로 간다 ([architecture.md](architecture.md)의 "3. 주문이 나가기까지").

## 검증 도구로 레시피 돌리기

```bash
dotnet run --project src/Stonk.Backtest.Cli -- run \
  --data <묶음 파일 또는 시세 폴더> --out <결과 폴더> \
  --recipe docs/recipe-examples/opening-range-breakout.json --cash <시작 금액> \
  --feed-history <날짜별 피드 폴더> \
  --risk-settings src/Stonk.Worker/appsettings.json
```

- `--strategy` 대신 `--recipe`를 준다 (둘 중 하나만). 형식 1과 2 모두 된다. `--param`은 함께 쓸 수 없다: 숫자는 레시피에서만 온다.
- 워커와 같은 검사(`RecipeFile`)로 읽는다. 워커가 받지 않을 레시피는 검증 도구도 돌리지 않는다 (끝 코드 1).
- 레시피의 유효 기간(`validFrom`~`validTo`)은 서버에서만 본다. 검증은 `--from`/`--to`의 기간을 돈다.
- 매수의 크기는 `--risk-settings`의 `Risk:MaxSingleOrderAmount`(없으면 코드 기본값 1,000,000원)에서 온다. 서버와 같은 크기로 재려면 서버의 값을 담은 파일을 준다.
- 보고서의 "규칙" 줄과 `summary.json`의 `strategy`에 `recipe <id> (<종류>)`가 찍힌다.

같은 레시피를 같은 봉에서 검증 도구와 실전 루프의 가상 체결(DryRun, 중간에 재시작하는 경우 포함)로 돌리면 주문(종목, 방향, 수량, 판단한 분)과 체결 하나하나가 같다 (시험 `ARecipe_GivesTheSameOrdersAndFills_InTheBacktestAndInVirtualFills`, 형식 2는 전일 종가를 쓰는 갭 조합을 포함해 `AFormat2Recipe_GivesTheSameOrdersAndFills_InTheBacktestAndInVirtualFills`, 같은 분 3건 매수의 빠듯한 현금 경계는 `ThreeBuysInOneMinute_WithThreeMillionCash_GiveTheSameShareCounts_InTheBacktestAndInVirtualFills`). 같은 분에 여러 종목을 살 때도 앞 매수가 접수되면 검증이 잔고를 다시 읽으므로, 현금이 빠듯할 때의 수량까지 가상 체결(DryRun)과 같다. 둘이 다를 수 있는 곳은 [architecture.md](architecture.md)의 "검증 도구와 다른 곳"과 [backtest.md](backtest.md#실전과-검증이-그래도-다른-곳)에 있다.

## 레시피가 서버로 오는 길

연구용 PC가 쓴 레시피는 가격 묶음이 가는 것과 **같은 구글 드라이브 폴더**를 거쳐 서버로 온다 ([data-sync.md](data-sync.md)와 반대 방향). 구글은 rclone이 다루고, 이 저장소에는 구글 인증 정보도 구글 API 코드도 없다.

```text
연구용 PC                                  구글 드라이브 (비공개 폴더)                서버
search → recipe.json                       <폴더>/recipes/                            stonk-recipe-fetch (매시 50분쯤)
          │ rclone copyto (사람이 돌림)     ├── current.json      ───────────────────>  rclone cat (64KB까지)
          └──────────────────────────────> └── history/                                  → 워커의 검사 (recipe verify)
                                               └── recipe-YYYYMMDD-HHMMSS.json            → 임시 이름으로 쓰고 이름 바꿈
                                                                                          /var/lib/stonk/recipes/current.json
                                                                                              │ 워커가 매분 보고 다시 읽음
                                                                                              ▼ (DryRun일 때만, 보유가 없을 때 바꿈)
```

- 서버는 `recipes/current.json` 하나만 읽는다. `history/`는 지난 레시피를 남겨 두는 곳이고 서버는 읽지 않는다.
- **원격의 모든 것은 믿지 않는 입력이다.** 서버는 64KB까지만 읽고, 워커와 같은 검사를 통과한 것만 놓는다. 통과하지 못하면 지금의 레시피를 그대로 두고 로그를 남긴다 (아래 "서버가 지키는 것").
- 받은 레시피도 지금까지와 같다: **DryRun이 켜져 있을 때만** 쓰고, 파일이 바뀌면 다시 읽고, 지금 규칙이 산 것을 들고 있는 동안에는 바꾸지 않는다 ([서버가 레시피를 쓰는 방법](#서버가-레시피를-쓰는-방법)). 레시피를 받는 것이 실제 주문을 켤 수는 없다.

### 연구용 PC: 레시피 올리기

`search`가 쓴 `recipe.json`을 올린다 ([rule-search.md](rule-search.md)). `--blocks on`으로 찾은 레시피는 형식 2이므로 **서버의 워커가 v0.14.0 이상인지 먼저 확인한다** (서버에서 `/opt/stonk/current/Stonk.Worker recipe verify <파일>`이 그 파일에 `ok … rule=blocks`를 찍으면 된다. 옛 워커는 `refused: recipe format version 2 is not known`을 찍고, 받는 유닛도 그 파일을 놓지 않아 지금의 레시피가 그대로 남는다). 먼저 `history/`에 날짜를 붙여 남기고, 그다음 `current.json`을 바꾼다. 그래서 지난 레시피는 원격에 그대로 남는다. `<remote>`는 [data-sync.md](data-sync.md#한-번-rclone-설치와-로그인)에서 만든 이름이고 폴더는 기본 `stonk-data`다.

검사는 릴리스의 `stonk-research recipe verify`로 한다 ([release.md](release.md#연구용-pc-도구)). 워커의 `recipe verify`와 같은 검사, 같은 한 줄이고, 증권사 코드가 없는 도구라 연구용 PC에서 그대로 돈다. 형식 3(보유 방식, [형식 3](#형식-3-보유-방식))도 같은 검사로 읽고, 그 줄은 ` format=3`으로 끝난다 (H8을 담은 서버만 받는다. 서버를 먼저 올린다). 예전의 `recipe verify --research <파일>`은 같은 검사로 남아 있다. 소스에서 돌리려면 `dotnet run --project src/Stonk.Backtest.Cli -- recipe verify <파일>`(또는 서버 쪽 `dotnet run --project src/Stonk.Worker -- recipe verify <파일>`)이다.

윈도우 (PowerShell):

```powershell
# 1. (권할 일) 서버와 같은 검사로 먼저 본다. "ok id=... sha256=..." 한 줄이 나와야 한다.
stonk-research recipe verify C:\stonk-research\search\recipe.json

# 2. 올린다: 지난 것으로 남기고, 지금 것으로 바꾼다.
$stamp = Get-Date -Format yyyyMMdd-HHmmss
rclone copyto C:\stonk-research\search\recipe.json "<remote>:stonk-data/recipes/history/recipe-$stamp.json"
rclone copyto C:\stonk-research\search\recipe.json "<remote>:stonk-data/recipes/current.json"
```

리눅스:

```bash
# 1. (권할 일) 서버와 같은 검사로 먼저 본다.
stonk-research recipe verify ~/stonk-research/search/recipe.json

# 2. 올린다.
stamp="$(date +%Y%m%d-%H%M%S)"
rclone copyto ~/stonk-research/search/recipe.json "<remote>:stonk-data/recipes/history/recipe-$stamp.json"
rclone copyto ~/stonk-research/search/recipe.json "<remote>:stonk-data/recipes/current.json"
```

- `copyto`는 파일 하나를 그 이름으로 올린다. 폴더가 없으면 만든다. 원격의 다른 파일은 지우지 않는다.
- 올리기 전에 `search-report.txt`의 **남겨 둔 기간의 결과**를 본다. `no-trade` 레시피도 그대로 올릴 수 있다: 서버는 그 레시피로 아무것도 사지 않는다. 기준을 넘지 못한 1등을 그래도 가상 체결로 시험하려면 [아래](#기준을-넘지-못한-후보를-가상-체결로-시험하기)의 `recipe from-ranking`을 쓴다.
- 지난 레시피로 돌아가려면 `history/`의 파일을 `current.json`으로 복사한다 (`rclone copyto "<remote>:stonk-data/recipes/history/recipe-….json" "<remote>:stonk-data/recipes/current.json"`). 쓸 수 있는 날이 이미 지난 레시피는 서버가 받지 않는다.
- **원격의 `current.json`을 지워도 서버의 레시피는 지워지지 않는다** (없는 것은 "바꿀 것 없음"으로 본다). 서버에서 레시피 매매를 멈추려면 `no-trade` 레시피를 올리거나, 서버의 `Recipes__FilePath`를 비운다.

### 기준을 넘지 못한 후보를 가상 체결로 시험하기

`search`는 내보내는 기준을 모두 만족한 1등만 `recipe.json`으로 쓴다. 하나라도 못 미치면 `no-trade`를 쓰고, 1등은 그 `evidence` 안(`picked` 또는 `bestRanked`)과 `search-ranking.json`의 순위에만 남는다 ([rule-search.md](rule-search.md)). 그래도 그 후보를 서버의 **가상 체결(DryRun)** 로 돌려 보기로 정했으면 (이슈 #111), 손으로 JSON을 고치지 말고 `stonk-research recipe from-ranking`으로 꺼낸다.

```bash
# 순위 파일에서 1등(또는 --rank N)을, 또는 no-trade recipe.json의 evidence에서 1등을 꺼낸다.
stonk-research recipe from-ranking --ranking <결과 폴더>/search-ranking.json --rank 1 --out <폴더>/trial.json
stonk-research recipe from-ranking --ranking <결과 폴더>/recipe.json --out <폴더>/trial.json
```

| 무엇 | 어떻게 |
| --- | --- |
| 쓰는 규칙 | `search`가 그 후보를 통과시켰다면 썼을 바로 그 `rule`이다. 같은 코드(`SearchReportWriter.RuleToWrite`, 같은 JSON 쓰기)로 쓴다. 형식은 `search`의 것과 같다: 보유 방식 탐색(`--holding on`)의 후보는 당일 분봉 조합이면 형식 2, 아니면 형식 3. 블록 탐색은 형식 2, 옛 두 종류는 형식 1. `--recipe-format 1\|2\|3`으로 바꿀 수 있고, 그 형식이 그 후보를 실을 수 없으면 쓰지 않는다 (끝 코드 1) |
| 시험이라는 표시 | `id`가 언제나 `trial-notpassed-`로 시작한다 (기본 `trial-notpassed-r<순위>-<YYYYMMDD-HHMMSS>`, `--id`로 뒷부분만 바꿈). 이 id가 서버 로그(`Recipe in use: id=…`), 주문 사유, 그날의 가상 결과에 그대로 남는다. `evidence`에는 `trial`(통과하지 못한 후보의 가상 체결 시험이라는 말), `passedExportCriteria: false`, `criteriaNotMet`(못 미친 기준과 그 값. 2등 이하면 `rank` 하나이고, 1등의 것은 `topRankedCriteriaNotMet`), `searchNoTradeReason`, `deflatedSharpe`, 기간, 그 후보가 남겨 둔 기간을 돈 1등이면 `holdout`, 후보 그대로(`candidate`), 읽은 파일의 이름과 SHA-256(`source`)이 들어간다. 화면에는 "통과한 레시피가 아닙니다"와 못 미친 기준이 찍힌다 |
| 검사 | 쓰기 전에 워커와 같은 검사(`RecipeFile`)를 통과하고 그 후보로 다시 읽혀야 한다. 쓴 뒤에는 `recipe verify`와 같은 검사를 하고 그 한 줄(`ok id=trial-notpassed-… sha256=… … format=3`)을 찍는다 |
| 쓸 수 있는 날 | 기본은 오늘(한국 날짜)부터 14일. `--valid-from`, `--valid-to`로 바꾼다. 끝나면 서버는 그 레시피로 매매하지 않는다 ("none in use"). 이어 하려면 새로 꺼내 다시 올린다 |
| 받지 않는 것 | 탐색이 통과시킨 후보(순위 파일의 `chosen`)와 이미 매매하는 `recipe.json`(그 파일을 그대로 올린다), 순위가 빈 파일, `no-trade` `recipe.json`의 2등 이하(1등만 들어 있다. 순위 파일을 준다) |
| 바꿀 수 없는 것 | 다른 레시피와 같다. 레시피에는 실제 주문을 켜는 칸이 없고, 이 명령도 그런 칸을 더하지 않는다. 서버는 **DryRun이 켜져 있을 때만** 레시피를 쓴다 |

올리는 길은 [위](#연구용-pc-레시피-올리기)와 같다: 먼저 `history/`에 남기고 `current.json`을 바꾼다. 서버의 받는 유닛이 워커의 `recipe verify`로 다시 검사한다.

```powershell
$stamp = Get-Date -Format yyyyMMdd-HHmmss
rclone copyto C:\stonk-research\trial.json "<remote>:stonk-data/recipes/history/trial-$stamp.json"
rclone copyto C:\stonk-research\trial.json "<remote>:stonk-data/recipes/current.json"
```

서버에서 확인한다 (받는 유닛은 매시 50분쯤 돈다. 기다리지 않으려면 `sudo systemctl start stonk-recipe-fetch.service`):

```bash
journalctl -u stonk-recipe-fetch -n 5 --no-pager          # "installed … only while DryRun is on" 이 보여야 한다
/opt/stonk/current/Stonk.Worker recipe verify /var/lib/stonk/recipes/current.json   # ok id=trial-notpassed-… format=3

# 오늘 이 레시피로 가상 매매하는지 (DryRun, 쓸 수 있는 날, 형식 3의 크기·비중 한도, 일봉·기준가 설정 경고)
sudo systemd-run --pty --wait --collect --uid=stonk --gid=stonk \
  -p EnvironmentFile=/etc/stonk/stonk.env \
  --working-directory=/opt/stonk/current \
  /opt/stonk/current/Stonk.Worker recipe check
```

**형식 3 시험에서 서버가 아직 갖추지 않은 것** (서버 코드를 읽어 확인한 것. 서버 코드는 바꾸지 않는다):

- 형식 3 레시피는 지금 설치된 것만으로 DryRun에서 돈다. 계수 표가 없다고 레시피를 거부하거나 매매를 멈추는 곳은 없다.
- **일봉 받기(`MarketData__DailyBarsEnabled=true`)는 꼭 있어야 한다.** 여러 날 보유의 청산(손절, 목표 수익, 추적 손절, 보유 일수)은 어제의 서버 일봉 종가로 판단한다. 일봉이 없으면 이 청산들은 판단되지 않고 보유가 팔리지 않는다. 일봉 블록도 거짓이다 (`recipe check`가 경고한다).
- **가격 조정 계수 표**(`stonk-adjustments-fetch` 유닛과 `MarketData__BasePriceEstimateEnabled=true`, [price-adjustment-format.md](price-adjustment-format.md#서버가-받아-놓기-stonk-adjustments-fetch))가 없으면 서버는 빈 표를 쓴다. 파일이 있어도 그 스위치가 꺼져 있으면 빈 표다. 달라지는 것은 **들고 있는 종목의 계수 날**뿐이다.
  - 분할·병합·무상증자 권리락 날: 일봉도 가상 계좌의 수량·평균가도 조정되지 않는다. 그래서 값이 크게 떨어진 것처럼 보이고, 손절이나 추적 손절이 가상으로 팔아 실제로는 없는 손실을 남긴다.
  - 현금 배당락 날: 평균가의 배당 보정이 없다 (탐색은 배당 보정 평균가로 판단한다). 배당락만큼의 하락이 손절에 닿을 수 있고, 배당금이 가상 결과에 들어가지 않는다. 연말처럼 배당락일이 많은 때에는 가상 결과가 탐색과 달라질 수 있다.
  - `recipe check`는 계수 표가 없다는 것을 경고하지 않는다. 계수 표 받기를 켜는 것은 서버에서 할 일이다 (이슈 #117의 "가격 조정 계수 표 받기와 아침 기준가 추정 켜기").
- `MarketData__PreviousCloseBasePriceEnabled`가 꺼져 있으면 기준가를 모르는 날의 하루 대기(위 [형식 3](#형식-3-보유-방식)의 "기준가를 모르는 날")는 일어나지 않는다. 켜고 아침 추정을 끄면 계수 표가 덮지 않는 날마다 일봉 판단을 건너뛴다.

**`no-trade`로 돌아가기**: 시험을 끝내려면 `no-trade` 레시피를 같은 길로 올린다. 원격의 `current.json`을 지우는 것으로는 서버의 레시피가 바뀌지 않는다 (위).

```powershell
stonk-research recipe no-trade --out C:\stonk-research\no-trade.json     # 오늘부터 14일, --valid-to 로 늘림. 끝에 "ok id=no-trade-… rule=no-trade"
$stamp = Get-Date -Format yyyyMMdd-HHmmss
rclone copyto C:\stonk-research\no-trade.json "<remote>:stonk-data/recipes/history/no-trade-$stamp.json"
rclone copyto C:\stonk-research\no-trade.json "<remote>:stonk-data/recipes/current.json"
```

- 탐색이 쓴 `no-trade` `recipe.json`을 다시 올려도 된다. 다만 쓸 수 있는 날이 이미 지났으면 받는 유닛이 받지 않고, 시험 레시피가 그대로 남는다. 그래서 `recipe no-trade`로 새로 쓴다.
- 시험 레시피가 형식 3이고 아직 들고 있으면, `no-trade`가 **바로** 새 규칙이 된다. 시험 규칙은 물러나는 규칙이 되어 자기 보유를 **자기 청산으로만** 판다 ([형식 3](#형식-3-보유-방식)의 "레시피가 바뀌면"). 여러 날 보유라 며칠이 걸릴 수 있다. 바로 다 팔려면 서버에서 [`positions close-all`](#positions-close-all-바로-모두-팔기)을 함께 쓴다.
- 형식 1·2 시험이면 지금처럼 보유가 없어질 때(장 마감 전 정리 뒤) `no-trade`로 바뀐다.

### 서버: 받아서 놓기 (stonk-recipe-fetch)

`deploy/linux`에 있고 `install.sh`가 설치한다. 가격 묶음을 올리는 계정(`stonk-sync`)과 rclone 로그인, `/etc/stonk-sync/sync.env`를 함께 쓴다.

| 파일 | 하는 일 |
| --- | --- |
| `/usr/local/bin/stonk-recipe-fetch` | 아래를 한 번 한다 |
| `stonk-recipe-fetch.service` | 위 스크립트를 `stonk-sync` 계정으로, 가장 낮은 CPU·디스크 우선순위(`Nice=19`, `IOSchedulingClass=idle`, `CPUQuota=25%`)와 10분 제한으로 돌린다. 워커의 유닛과 어떤 의존도 없다. 워커의 설정(`/etc/stonk`)과 데이터(`/var/lib/stonk-worker`)는 보지 못하고, 쓸 수 있는 곳은 자기 폴더와 `/var/lib/stonk/recipes`뿐이다 |
| `stonk-recipe-fetch.timer` | 매시 50분 (한국 시간, 5분 안의 무작위 지연). 서버가 꺼져 있어 놓친 실행은 켜진 뒤 곧 한다 |
| `/var/lib/stonk/recipes/` | 레시피 폴더. `stonk-sync`가 주인(0755)이라 받는 쪽만 쓰고, 워커(`stonk`)는 읽기만 한다. 레시피는 0644 |

한 번 돌 때 하는 일:

1. `rclone cat <remote>:<폴더>/recipes/current.json --count 65537`로 **65,537바이트까지만** 읽어 자기 캐시 폴더(`/var/cache/stonk-sync/recipe/`, 0700)에 둔다. 65,536바이트(워커의 한도)를 넘으면 받지 않는다.
2. 받은 것이 지금 놓인 레시피와 같은 바이트면 아무것도 하지 않는다 (`unchanged`).
3. 설치된 워커 프로그램으로 검사한다: `/opt/stonk/current/Stonk.Worker recipe verify <받은 파일>`. 워커가 레시피를 읽을 때와 같은 검사(`RecipeFile`: 형식 1, 2, 3(H8을 담은 판부터), 모르는 칸, 규칙 종류와 블록, 숫자의 범위, 블록 조합, 크기)에 더해 **쓸 수 있는 마지막 날이 이미 지났으면** 받지 않는다. 첫날이 앞으로인 레시피는 받는다 (워커는 그날까지 매매하지 않는다). 이 검사는 설정도 환경 변수도 읽지 않고, 매매 루프를 시작하지 않는다.
4. 통과하면 같은 폴더에 임시 이름(`.current.json.tmp.<번호>`)으로 쓰고 0644로 한 뒤 `current.json`으로 이름을 바꾼다. 워커는 반쯤 쓴 파일을 읽지 않고, 1분 안에 바뀐 것을 보고 다시 읽는다.

**서버가 지키는 것**: 검사를 통과하지 못한 것, 64KB를 넘는 것, 빈 것, 원격에 없는 것, 받다가 실패한 것은 **지금 놓인 레시피를 바꾸지 않는다.** 로그 한 줄로 끝난다. 받는 유닛은 워커를 시작하거나 멈추거나 재시작하지 않고, 워커는 그 유닛이 있는지도 모른다.

로그 (`journalctl -u stonk-recipe-fetch`):

| 줄 | 뜻 | 유닛 |
| --- | --- | --- |
| `not configured …`, `rclone is not installed …`, `rclone config … is missing …` | 설정 전. 아무것도 받지 않음 | 성공 |
| `recipe folder … does not exist or is not writable …` | `install.sh`를 다시 돌린다 | 성공 |
| `the worker (…) is not installed, so a download cannot be checked …` | 워커가 아직 설치되지 않음. 받지 않음 | 성공 |
| `no recipe on the remote (…); kept …` | 원격에 `current.json`이 없음. 지금 것을 둠 | 성공 |
| `unchanged: …` | 같은 레시피 | 성공 |
| `installed the recipe from the remote: id=… sha256=… rule=… valid=… (replaced …)` | 새 레시피를 놓음 | 성공 |
| `refused the recipe on the remote (refused: <이유>); kept …` | 워커의 검사가 받지 않음 (또는 64KB 넘음, 빈 파일). 지금 것을 둠 | 실패 |
| `fetch failed (rclone exit N); kept …` | 네트워크, 로그인 등. 지금 것을 둠. 다음 실행이 다시 함 | 실패 |

### 서버에서 한 번 해야 하는 일

[data-sync.md의 "서버에서 한 번 해야 하는 일"](data-sync.md#서버에서-한-번-해야-하는-일) 1~3(설치, rclone 로그인, `sync.env`의 원격 이름)이 끝난 서버라고 본다. 아직이면 그것부터 한다 (묶음 쓰기를 켜는 4는 레시피와 상관없다).

1. **새 스크립트와 유닛을 설치한다.** `install.sh`를 다시 돌린다 (안전하다. 있는 `stonk.env`와 `sync.env`는 그대로 둔다). `/var/lib/stonk/recipes`가 `stonk-sync`의 것(0755)이 되고, 원격 이름과 rclone 로그인이 있으면 `stonk-recipe-fetch.timer`도 켠다.

   ```bash
   git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
   systemctl list-timers stonk-recipe-fetch.timer
   ```

2. **워커가 그 파일을 읽게 한다** (이미 `/var/lib/stonk/recipes/current.json`으로 해 두었으면 넘어간다). 바꿨으면 장 밖에서 워커를 재시작한다.

   ```bash
   sudo grep '^Recipes__FilePath=' /etc/stonk/stonk.env \
     || echo 'Recipes__FilePath=/var/lib/stonk/recipes/current.json' | sudo tee -a /etc/stonk/stonk.env
   sudo systemctl restart stonk-worker
   ```

3. **연구용 PC에서 레시피를 한 번 올리고** (위 "연구용 PC: 레시피 올리기"), **서버에서 한 번 받아 본다.**

   ```bash
   sudo systemctl start stonk-recipe-fetch.service
   journalctl -u stonk-recipe-fetch -n 20 --no-pager
   ```

   `installed the recipe from the remote: id=…`가 보이면 된다. 그 `sha256`이 연구용 PC의 `search`가 찍은 값과 같아야 한다.

4. **워커가 오늘 그 레시피로 가상 매매하는지 본다** ([아래 4번](#서버에서-레시피-쓰기-설정)의 `recipe check`, 또는 장중 로그의 `Recipe in use:`).

끄려면 `sudo systemctl disable --now stonk-recipe-fetch.timer`. 놓인 레시피는 그대로 남는다. 매매에는 영향이 없다.

### 레시피와 가상 결과를 견주기

워커는 레시피로 가상 매매한 날마다, 그날의 가상 결과 파일(`/var/lib/stonk-worker/virtual/virtual-result-YYYY-MM-DD.json`, [architecture.md](architecture.md))의 `recipes`에 **그날 매매한 레시피**를 적는다.

```json
"recipes": [
  {
    "id": "search-20261218-seed1",
    "sha256": "<레시피 파일의 SHA-256, 64자리>",
    "ruleType": "opening-range-breakout",
    "numbers": { "exitByMinute": 300, "rangeMinutes": 15, "stopLossPercent": 1.0, "takeProfitPercent": 1.5 },
    "validFrom": "2026-12-21",
    "validTo": "2027-01-03",
    "firstBar": "09:00:00"
  }
]
```

(값은 지어낸 예다. 형식 2 레시피는 `ruleType`이 `"blocks"`이고, `numbers`에 진입 블록의 숫자가 `"gap-down.gapPercent"`처럼 블록 이름을 붙여, 청산의 숫자가 제 이름으로 든다. 켠 선택 청산은 여기 적히지 않으므로 `sha256`으로 레시피 파일을 찾아 본다.) 하루 중에 레시피가 바뀌었으면 바뀐 순서대로 여럿이 들고, 레시피 없이 보낸 날은 빈 목록이다. 같은 날 워커가 재시작해도 한 번만 적힌다. 이 칸이 생기면서 결과 파일의 `schemaVersion`은 2가 되었다 (1인 예전 파일에는 이 칸이 없다).

그래서 한 레시피의 **근거**(`evidence`, 특히 남겨 둔 기간의 결과)와 그 레시피로 **실제 장에서 가상 매매한 결과**를 견줄 수 있다: `sha256`이 같은 날들의 결과 파일을 모으면 된다. `search`가 끝에 찍는 `recipe.json sha256=…`, 서버의 `installed the recipe …`와 `Recipe in use: … sha256=<앞 12자리>` 로그, 결과 파일의 `sha256`이 모두 같은 파일을 가리킨다. 레시피 안에 따로 확인 값을 넣지는 않는다: 파일 자체의 해시가 그 일을 한다 (파일이 자기 해시를 담을 수는 없다).

**가상 결과 파일은 하루 가격 묶음에 넣지 않았다.** 묶음(형식 버전 2)은 목록에 없는 파일이 들어 있으면 거절하는 형식이라([data-sync.md](data-sync.md#하루-묶음에-든-것)), 파일을 더하려면 형식 버전을 올려야 하고 지금의 `import-days`는 그 묶음을 거절한다. 그래서 형식을 그대로 두었다. 지금은 서버에서 결과 파일을 직접 본다 (워커의 상태 폴더 안이라 root로):

```bash
sudo ls /var/lib/stonk-worker/virtual/
sudo python3 -c 'import json,sys; d=json.load(open(sys.argv[1])); print(d["date"], [(r["id"], r["sha256"][:12]) for r in d.get("recipes") or []], d["realizedPnL"])' \
  /var/lib/stonk-worker/virtual/virtual-result-2026-12-21.json
```

## 서버에서 레시피 쓰기 (설정)

보통은 위의 받는 유닛이 레시피를 놓는다. 손으로 놓을 수도 있다 (받는 유닛을 켜지 않은 서버, 또는 시험). 워커 유닛은 파일 시스템을 읽기 전용으로 보고 `/home`은 보지 못하므로 `/var/lib/stonk/recipes`에 둔다. 받는 유닛이 켜져 있으면 원격의 `current.json`이 다른 레시피일 때 다음 실행(한 시간 안)이 손으로 놓은 것을 바꾼다.

```bash
# 1. 레시피 폴더. install.sh가 만든다 (stonk-sync의 것, 0755). 워커 계정 stonk 은 읽기만 한다.
sudo install -d -o stonk-sync -g stonk-sync -m 0755 /var/lib/stonk/recipes

# 2. 레시피를 놓는다. 서버와 같은 검사를 먼저 하고, 임시 이름으로 쓴 뒤 바꾸면 워커가 반쯤 쓴 파일을 읽지 않는다.
/opt/stonk/current/Stonk.Worker recipe verify <레시피 파일>
sudo install -o stonk-sync -g stonk-sync -m 0644 <레시피 파일> /var/lib/stonk/recipes/.current.json.tmp
sudo mv /var/lib/stonk/recipes/.current.json.tmp /var/lib/stonk/recipes/current.json

# 3. 환경 파일에 경로를 넣고 (한 번만) 워커를 다시 띄운다.
echo 'Recipes__FilePath=/var/lib/stonk/recipes/current.json' | sudo tee -a /etc/stonk/stonk.env
sudo systemctl restart stonk-worker

# 4. 워커가 이 레시피로 오늘 가상 매매하는지 확인한다.
sudo systemd-run --pty --wait --collect --uid=stonk --gid=stonk \
  -p EnvironmentFile=/etc/stonk/stonk.env \
  --working-directory=/opt/stonk/current \
  /opt/stonk/current/Stonk.Worker recipe check
```

`recipe verify <파일>`은 받는 유닛이 쓰는 검사다: 설정 없이 파일만 읽고 `ok id=… sha256=… rule=… valid=…` 또는 `refused: <이유>` 한 줄을 찍는다 (끝 코드 0 = 받음, 1 = 받지 않음, 2 = 사용법 오류). `recipe check [<파일>]`은 워커와 같은 설정과 같은 검사로 레시피를 읽고, 오늘 그 레시피로 가상 매매하는지, 아니면 왜 안 하는지 말한다 (끝 코드 0 = 쓴다, 1 = 쓰지 않는다, 2 = 사용법 오류). 매매 루프를 시작하지 않고 주문 코드가 없다. 레시피를 바꿀 때는 2번만 다시 하면 된다 (재시작 필요 없음). 장중에는 로그의 `Recipe in use:` 또는 `Recipe: none in use:` 줄로도 본다.

```bash
journalctl -u stonk-worker --since today --no-pager | grep "Recipe"
```

## 아직 없는 것

- **실제 주문용 레시피의 승인** (6단계). 그 전에는 DryRun을 끄면 레시피를 쓰지 않는다 (형식 2도). 시험 `WithDryRunOff_ARecipeIsIgnored_NotEvenRead_AndNothingIsSignalled`, `WithDryRunOff_TheLoopIgnoresARecipe_AndNoOrderIsMade`와 형식 2의 `WithDryRunOff_AFormat2RecipeIsIgnored_NotEvenRead_AndNothingIsSignalled`, `WithDryRunOff_TheLoopIgnoresAFormat2Recipe_AndNoOrderIsMade`가 이것을 지킨다. 승인 절차를 만들 때 이 문을 바꾼다.
- 형식 3도 같다: DryRun을 끄면 읽지 않는다 (시험 `WithDryRunOff_AFormat3RecipeIsNotRead_AndTheLoopMakesNoOrder`). 여러 날 보유의 실제 주문 승인은 가상 체결 3개월 뒤에 따로 정한다.
- 밤을 넘기는 보유의 리스크 가드 한도(`MaxHeldPositions`, `MaxPositionWeightPercent`, `MaxOvernightExposurePercent`), 일일 손실의 새 뜻, 규칙을 잃은 보유를 서버가 파는 `OrphanHoldingMaxDays`, 상태 페이지와 가상 결과의 보유 칸 ([holding-period.md](holding-period.md)의 H9). 그 전에는 규칙을 잃은 보유를 `positions close-all`로만 판다.
- 형식 1의 규칙 종류는 둘(과 `no-trade`)뿐이다. 새 조건은 종류가 아니라 블록으로 더한다 ([rule-blocks.md](rule-blocks.md)).
- 연구용 PC에서 `search --blocks on`이 쓴 형식 2 레시피를 **진짜 서버**가 받아 가상 매매하고, 그날의 가상 결과에 같은 `sha256`이 남는 것을 실제로 본 기록 ([rule-blocks.md](rule-blocks.md#6-구현-단계)의 9단계 "끝났다고 보는 것"). 같은 일을 지어낸 봉과 실전 루프의 가상 체결로 한 시험은 있다 (`VirtualFillSearchRecipeTests`).
- 가상 결과 파일을 연구용 PC로 보내는 길. 하루 가격 묶음의 형식을 바꾸지 않으려고 넣지 않았다 ([레시피와 가상 결과를 견주기](#레시피와-가상-결과를-견주기)).

## 레시피가 오는 길: 확인한 것과 확인하지 못한 것

확인한 것:

- `tests/deploy/test-recipe-fetch.sh` (가짜 rclone, **진짜 워커 프로그램의 `recipe verify`**, CI와 윈도우의 Git Bash에서): 좋은 레시피는 원격의 파일 그대로 놓이고 임시 파일이 남지 않는다. 같은 것을 다시 받으면 바꾸지 않는다. 범위 밖의 숫자, 레시피에 없는 칸(`dryRun`), 이미 끝난 레시피, 64KB를 넘는 파일, 빈 파일, 잘린 파일, 원격에서 사라진 파일, 받기 실패, 워커 프로그램이 없을 때는 지금의 레시피를 그대로 둔다. 원격에서는 65,537바이트까지만 읽는다.
- `tests/deploy/test-systemd.sh` (CI의 진짜 systemd): `install.sh`가 레시피 폴더를 `stonk-sync`의 0755로 만들고, 워커 계정은 그 폴더에 쓰지 못하고 레시피는 읽는다. 받는 유닛은 설정 전에는 꺼져 있고 설정한 뒤에만 켜진다. 유닛의 격리 안에서 진짜 워커 프로그램이 레시피를 검사하고, `stonk.env`, 워커의 데이터, 증권사 키를 보지 못한다. 받지 않는 레시피는 유닛을 실패로 끝내고 지금의 레시피를 둔다. 그동안 워커는 멈추거나 재시작되지 않는다.
- `recipe verify`의 시험 (`RecipeCommandLineTests`)과, 가상 결과가 그날의 레시피(id, SHA-256)를 재시작을 넘어 한 번만 적는다는 시험 (`VirtualFillRecipeTests`).

확인하지 못한 것:

- **진짜 구글 드라이브와 진짜 rclone으로 올리고 받아 보지 않았다.** 특히 `rclone cat --count`가 드라이브에서 정한 바이트까지만 읽는지, 원격에 파일이 없을 때 rclone이 끝 코드 3이나 4를 내는지는 rclone 문서를 따른 것이다. 다른 코드를 내면 그 실행은 "받기 실패"로 남고 지금의 레시피는 그대로다. 처음 할 때 `journalctl -u stonk-recipe-fetch`로 확인한다.
- 진짜 서버에서 받는 유닛의 격리 안에서 설치된 워커 프로그램이 도는지는 CI의 진짜 systemd에서만 보았다.
