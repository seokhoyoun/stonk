# 규칙과 레시피

매매 규칙은 사람이 하나씩 고르지 않는다. 연구용 PC가 과거 분봉으로 규칙의 숫자를 찾아 **레시피**로 만들고, 서버는 그 레시피대로 매매한다 (설계: 이슈 #19). 이 문서는 두 쪽이 함께 쓰는 부분을 다룬다: 규칙의 종류와 숫자, 레시피 파일의 형식, 서버가 레시피를 읽고 쓰는 방법, 검증 도구로 레시피를 돌리는 법.

숫자를 찾는 탐색, 앞뒤 기간 확인, 순위는 [rule-search.md](rule-search.md)에 있다 (검증 도구의 `search` 명령). 연구용 PC의 데이터는 [data-sync.md](data-sync.md).

이 문서가 다루지 않는 것 (이슈 #19의 뒤 단계): 레시피를 서버로 보내는 통로, **실제 주문에 레시피를 쓰기 위한 승인**. 승인 절차가 없으므로 지금 레시피는 **가상 체결(DryRun)에서만** 쓴다.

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

## 레시피 파일

UTF-8 JSON 파일 하나. 64KB를 넘으면 받지 않는다. 예: [opening-range-breakout.json](recipe-examples/opening-range-breakout.json), [oversold-rebound.json](recipe-examples/oversold-rebound.json), [no-trade.json](recipe-examples/no-trade.json).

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
| `formatVersion` | 예 | 형식 버전. 지금은 `1`뿐이다. 다른 값은 받지 않는다 |
| `id` | 예 | 레시피의 이름. 영문자, 숫자, `.`, `_`, `-` 1~64자. 로그, 주문 기록(신호의 사유), 검증 보고서에 남는다 |
| `createdAt` | 예 | 만든 시각, 시간대와 함께 (ISO 8601) |
| `validFrom`, `validTo` | 예 | 쓸 수 있는 거래일 (한국 날짜, 양 끝 포함) |
| `rule.type` | 예 | 위의 규칙 종류 |
| `rule.numbers` | 숫자가 있는 종류는 예 | 그 종류의 숫자 **전부**. JSON 숫자로 쓴다 (`"15"` 같은 글자는 받지 않는다) |
| `evidence` | 아니오 | 탐색의 근거: 찾은 기간과 확인한 기간, 각 기간의 세후 수익, 가장 크게 잃은 폭, 거래 횟수 등. 아무 JSON이나 된다. **정보일 뿐이다.** 서버도 검증 도구도 이 값으로 아무것도 정하지 않는다 |

받지 않는 것 (그때 서버는 매매하지 않는다):

- JSON이 아니거나, 같은 칸이 두 번 있거나, **위 표에 없는 칸**이 있는 파일. 그래서 레시피에 `dryRun`, `maxSingleOrderAmount`, `maxDailyLoss`, 킬 스위치, 정리 시각 같은 것을 넣으면 그 레시피 전체를 받지 않는다. 이런 값은 서버 설정에만 있다.
- 모르는 `kind`, `formatVersion`, `rule.type`.
- 빠진 숫자, 모르는 숫자, 범위 밖의 숫자, 정수 칸의 소수, 함께 둘 수 없는 숫자(`exitByMinute` ≤ `rangeMinutes`).
- `validTo`가 `validFrom`보다 이른 것.

파일의 SHA-256은 로그와 `recipe check`에 앞 12자리가 찍힌다. 어느 파일로 매매했는지 가리기 위한 것이다. 파일이 오는 길에 바뀌지 않았음을 확인하는 값을 레시피에 넣는 일은 전달 통로를 정할 때(이슈 #19의 5단계) 함께 정한다.

## 서버가 레시피를 쓰는 방법

워커의 규칙은 `RecipeStrategy`(`src/Stonk.Worker/Recipes`)다. 시작 로그의 `Strategy=recipe`가 그것이다.

| 무엇 | 어떻게 |
| --- | --- |
| 어디서 읽나 | `Recipes:FilePath`(환경 파일에서는 `Recipes__FilePath`). 기본값은 비어 있다: 레시피가 없고 매매하지 않는다 |
| **DryRun이 꺼져 있으면** | **레시피를 읽지도 않고 아무 신호도 내지 않는다.** 로그 한 줄: `Recipe: not applied because DryRun is off. ...`. 실제 주문에 레시피를 쓰려면 아직 없는 승인 절차가 있어야 한다 |
| 쓸 수 없는 레시피 | 파일이 없음, 읽을 수 없음, 모르는 종류·버전, 범위 밖의 숫자, 오늘이 쓸 수 있는 날이 아님: 아무 신호도 내지 않고(지금까지의 "신호 없음"과 같다) 이유를 한 줄 남긴다. `Recipe: none in use: <이유>. The rule trades nothing.` 이유가 바뀔 때만 다시 남긴다 |
| 쓰는 레시피 | `Recipe in use: id=..., rule=..., numbers=[...], valid=...., sha256=..., file=...` 한 줄. 신호의 사유는 `recipe <id> (<종류>): ...`로 시작하고 그대로 주문 기록(`orders-*.jsonl`의 `reason`)에 남는다 |
| 파일이 바뀌면 | 매분 한 번 파일의 수정 시각과 크기를 본다. 바뀌었으면 다시 읽는다. 재시작은 필요 없다 |
| 보유 중에 바뀌면 | **지금 규칙이 산 것을 들고 있는 동안에는 규칙을 바꾸지 않는다.** 그동안 지금 규칙은 팔 수만 있고 새로 사지 않는다 (`Recipe: the file changed (...). It takes over once nothing the current rule (...) bought is held; ...`). 보유가 없어지면(팔렸거나, 체결되지 않고 사라졌거나, 장 마감 전 정리로 팔렸으면) 새 레시피로 바꾼다. 새 파일이 쓸 수 없는 것이면 그때부터 매매하지 않는다 |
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

- `--strategy` 대신 `--recipe`를 준다 (둘 중 하나만). `--param`은 함께 쓸 수 없다: 숫자는 레시피에서만 온다.
- 워커와 같은 검사(`RecipeFile`)로 읽는다. 워커가 받지 않을 레시피는 검증 도구도 돌리지 않는다 (끝 코드 1).
- 레시피의 유효 기간(`validFrom`~`validTo`)은 서버에서만 본다. 검증은 `--from`/`--to`의 기간을 돈다.
- 매수의 크기는 `--risk-settings`의 `Risk:MaxSingleOrderAmount`(없으면 코드 기본값 1,000,000원)에서 온다. 서버와 같은 크기로 재려면 서버의 값을 담은 파일을 준다.
- 보고서의 "규칙" 줄과 `summary.json`의 `strategy`에 `recipe <id> (<종류>)`가 찍힌다.

같은 레시피를 같은 봉에서 검증 도구와 실전 루프의 가상 체결(DryRun, 중간에 재시작하는 경우 포함)로 돌리면 주문(종목, 방향, 수량, 판단한 분)과 체결 하나하나가 같다 (시험 `ARecipe_GivesTheSameOrdersAndFills_InTheBacktestAndInVirtualFills`). 둘이 다를 수 있는 곳은 [architecture.md](architecture.md)의 "검증 도구와 다른 곳"과 [backtest.md](backtest.md#실전과-검증이-그래도-다른-곳)에 있다. 그중 하나: 같은 분에 여러 종목을 살 때 검증은 그 분에 한 번 찍은 잔고를, 실전은 종목마다 그때의 잔고를 본다. 현금이 넉넉하면 매수 크기가 같고, 모자라면 다를 수 있다.

## 서버에서 레시피 쓰기 (설정)

전달 통로가 정해지기 전까지는 사람이 파일을 놓는다. 워커 유닛은 파일 시스템을 읽기 전용으로 보고 `/home`은 보지 못하므로 다른 곳에 둔다.

```bash
# 1. 레시피 폴더 (한 번만). 워커 계정 stonk 은 읽기만 한다.
sudo install -d -o root -g root -m 0755 /var/lib/stonk/recipes

# 2. 레시피를 놓는다. 임시 이름으로 쓴 뒤 바꾸면 워커가 반쯤 쓴 파일을 읽지 않는다.
sudo install -o root -g root -m 0644 <레시피 파일> /var/lib/stonk/recipes/current.json.tmp
sudo mv /var/lib/stonk/recipes/current.json.tmp /var/lib/stonk/recipes/current.json

# 3. 환경 파일에 경로를 넣고 (한 번만) 워커를 다시 띄운다.
echo 'Recipes__FilePath=/var/lib/stonk/recipes/current.json' | sudo tee -a /etc/stonk/stonk.env
sudo systemctl restart stonk-worker

# 4. 워커가 이 레시피로 오늘 가상 매매하는지 확인한다.
sudo systemd-run --pty --wait --collect --uid=stonk --gid=stonk \
  -p EnvironmentFile=/etc/stonk/stonk.env \
  --working-directory=/opt/stonk/current \
  /opt/stonk/current/Stonk.Worker recipe check
```

`recipe check [<파일>]`은 워커와 같은 설정과 같은 검사로 레시피를 읽고, 오늘 그 레시피로 가상 매매하는지, 아니면 왜 안 하는지 말한다 (끝 코드 0 = 쓴다, 1 = 쓰지 않는다, 2 = 사용법 오류). 매매 루프를 시작하지 않고 주문 코드가 없다. 레시피를 바꿀 때는 2번만 다시 하면 된다 (재시작 필요 없음). 장중에는 로그의 `Recipe in use:` 또는 `Recipe: none in use:` 줄로도 본다.

```bash
journalctl -u stonk-worker --since today --no-pager | grep "Recipe"
```

## 아직 없는 것

- 레시피 전달 통로와 파일 확인 값 (5단계).
- **실제 주문용 레시피의 승인** (6단계). 그 전에는 DryRun을 끄면 레시피를 쓰지 않는다. 시험 `WithDryRunOff_ARecipeIsIgnored_NotEvenRead_AndNothingIsSignalled`와 `WithDryRunOff_TheLoopIgnoresARecipe_AndNoOrderIsMade`가 이것을 지킨다. 승인 절차를 만들 때 이 문을 바꾼다.
- 규칙 종류는 둘(과 `no-trade`)뿐이다. 새 종류는 `RuleCatalog`에 숫자와 범위를 더하고, 같은 클래스가 검증과 실전에서 돌며 미래를 보지 않는다는 시험을 붙여 넣는다.
