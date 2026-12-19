# 가격 조정 계수 표 형식 (`v1`)

분할·병합, 무상증자 권리락, 재상장처럼 **거래소가 기준가를 바꾼 날**을 모은 표의 형식입니다. 연구용 PC의 `stonk-research mf-history adjustments`가 이미 받아 둔 공공데이터포털 시세(`raw/datago/stock-price/`)에서 만들고, 검증 도구와 (나중에) 서버가 읽습니다. 왜 이렇게 하는지는 [holding-period.md 5.3](holding-period.md#53-가격-조정-계수-공공데이터포털에서-만들고-읽을-때-적용한다)에 있습니다.

읽고 쓰는 코드는 `Stonk.Core.MarketData`의 `PriceAdjustmentFile`(파일), `PriceAdjustments`와 `PriceAdjustmentView`(읽을 때 적용) 하나뿐이고, 쓰는 쪽과 읽는 쪽이 같은 코드를 씁니다.

> 실제 시세로 만든 표는 이 저장소에 넣지 않습니다. 이 문서와 시험의 숫자는 지어낸 것입니다 (에코프로의 예는 설계 문서에 적힌 공개 값).

## 계수

거래일 t의 기준가는 그날의 `clpr − vs`(종가 − 대비)입니다. 보통은 앞 거래일 종가와 같고, 거래소가 기준가를 바꾼 날에만 다릅니다. 그날의 계수는

```text
r_t = (clpr_t − vs_t) / clpr_{t−1}        "앞 거래일 가격 × r_t = 오늘 기준가"
```

- `t−1`은 그 종목이 **마지막으로 거래된 날**입니다. 거래 정지일(거래량 `trqu` 0)은 건너뜁니다.
- **원본은 고치지 않습니다.** 분봉, 일봉, 받은 응답은 모두 그날 실제 값 그대로이고, 이 표를 읽을 때 곱합니다.
- 현금배당락은 거래소가 기준가를 바꾸지 않으므로 이 표에 잡히지 않습니다 (두 번째 단계 H6에서 `cash_dividend` 칸으로).

## 자리

```text
<mf-history 폴더>/derived/adjustments/factors.csv     표
<mf-history 폴더>/reports/adjustments.md              검산과 표시 보고서
```

## 파일

UTF-8(BOM 없음), 줄 끝은 LF입니다 (읽을 때는 CRLF와 끝의 빈 줄도 받습니다). 첫 줄은 머리줄이고, 그 뒤로 **계수가 1이 아닌 종목·날만** 한 줄씩, 날짜 순 그다음 종목 코드 순입니다. 같은 줄들은 언제나 같은 바이트로 써집니다.

```text
symbol,date,previous_date,previous_close,base_price,factor,share_ratio,cash_dividend,kind,flags
100020,2024-04-15,2024-04-12,20000,10000,0.5,1,,rights,
100030,2024-04-17,2024-04-15,1000,10000,10,0.1,,split-merge,
100010,2024-04-25,2024-04-08,517000,103400,0.2,5,,split-merge,relist-open
```

| 칸 | 뜻 |
| --- | --- |
| `symbol` | KRX 6자리 종목 코드 |
| `date` | 기준가가 바뀐 거래일 (`YYYY-MM-DD`) |
| `previous_date` | 그 앞에 마지막으로 거래된 날. 거래 정지가 있었으면 여러 날 앞 |
| `previous_close` | `previous_date`의 종가 (원, 고치지 않은 값) |
| `base_price` | `date`의 기준가 = `clpr − vs` (원) |
| `factor` | `base_price ÷ previous_close`, 소수 12자리까지. 1은 쓰지 않음 |
| `share_ratio` | `date`의 상장주식수 ÷ `previous_date`의 상장주식수, 소수 6자리까지. 모르면 빈칸 |
| `cash_dividend` | 주당 현금 배당 (원). 첫 단계에서는 언제나 빈칸 |
| `kind` | 아래 "종류" |
| `flags` | 아래 "표시"를 `;`로 이은 것. 없으면 빈칸 |

숫자는 소수점 `.`, 천 단위 구분 없음, 지수 표기 없음, 끝의 0 없음입니다.

### 종류 (`kind`)

| 값 | 언제 | 흔한 경우 |
| --- | --- | --- |
| `split-merge` | 그날 상장주식수 비가 `1 / factor`와 1% 안에서 맞음 | 액면분할(`factor < 1`), 액면병합(`factor > 1`). 보통 거래 정지 뒤 |
| `rights` | `factor < 1`이고 상장주식수가 그날 바뀌지 않음 | 무상·유상증자 권리락, 주식배당락. 새 주식은 몇 주 뒤에 상장되므로 그날은 주식수가 그대로 |
| `relisting` | 거래 정지 뒤 첫 거래일에 기준가 = 그날 시가 (시가 기준가)이고 위 둘이 아님 | 감자·인적분할 뒤 재상장 |
| `other` | 위 어느 것도 아님 (예: `factor > 1`인데 주식수가 맞지 않음) | 언제나 `review` |

### 표시 (`flags`)

| 값 | 뜻 |
| --- | --- |
| `relist-open` | 거래 정지 뒤이고 기준가가 그날 시가와 같음 |
| `spinoff-suspect` | `relisting`이고 `factor < 1`: 인적분할일 수 있음. 존속 회사의 값만 내려가고 새 회사 주식을 따로 받으므로 가격 비만으로는 수익률이 틀림. 검증은 그 보유를 그날 판 것으로 본다 (초안, H5) |
| `isin-changed` | ISIN이 앞 거래일과 다름 |
| `long-gap` | 30거래일 넘게 거래가 없다가 처음 거래됨 |
| `fltrt-mismatch` | 공표된 등락률 `fltRt`가 `vs ÷ 기준가 × 100`과 0.05%p 넘게 다름 |
| `gap-over-30` | 그날 시가가 기준가에서 ±30% 밖 |
| `review` | 사람이 보고 나서 믿을 줄. `relisting`, `other`, 그리고 위의 `isin-changed`·`long-gap`·`fltrt-mismatch`·`gap-over-30`이 있는 줄 |

읽는 쪽은 모르는 표시를 받아야 합니다 (뒤의 판이 표시를 더할 수 있습니다). 종류는 모르는 값이면 표 전체를 거절합니다.

## 검사 (읽을 때)

`PriceAdjustmentFile.Read`는 줄 하나라도 맞지 않으면 **표 전체를 거절**합니다 (`PriceAdjustmentFormatException`, 파일 이름과 줄 번호). 일부만 틀린 표는 몇 종목의 가격을 조용히 바꾸기 때문입니다.

- 머리줄이 위와 바이트까지 같음, 줄마다 칸 10개
- 종목 코드 6자리, 날짜 `YYYY-MM-DD`, `previous_date < date`
- `previous_close`, `base_price`, `factor`, `share_ratio`(있으면)는 0보다 큼, `cash_dividend`(있으면)는 0 이상
- `factor`가 1이 아님, `|previous_close × factor − base_price| ≤ 0.01원`
- 같은 (종목, 날짜)가 두 번 나오지 않음
- 종류는 위의 넷 가운데 하나, 표시는 영문 소문자·숫자·`-`만

## 읽을 때 적용하는 법

`PriceAdjustments.AsOf(t)`는 **거래일 t 아침의 보기**입니다. 거래소는 장 시작 전에 기준가를 알리므로 그날 t의 계수까지 알고, **t 뒤의 계수는 보기에서 닿을 수 없습니다.** t 뒤의 날을 물으면 예외가 납니다 (미래를 보는 실수가 조용히 지나가지 않게).

| 무엇 | 식 | 메서드 |
| --- | --- | --- |
| 지난날 u의 가격을 t의 값으로 | `가격 × C(u→t)`, `C(u→t) = ∏ r_d` (`u < d ≤ t`) | `Adjust(symbol, u, price)`, `Cumulative(symbol, u)` |
| t의 기준가 (고친 전일 종가) | `앞 거래일 종가 × C(앞 거래일→t)` | `BasePrice(symbol, previousDay, previousClose)` |
| 지난날의 봉 | 가격 × C, 거래량 ÷ C (정수로 반올림) | `Adjust(MinuteBar)` |
| 날을 넘긴 보유 | 계수 날마다 수량 ← 수량 × `previous_close ÷ base_price`, 평균 매수가 ← 평균 매수가 × `base_price ÷ previous_close` (원가는 그대로). 소수 주는 그날 기준가로 현금 정산 | `AdjustHolding(symbol, quantity, averagePrice, since)` |

- 보유의 수량은 가격의 비로 셉니다. 거래소가 기준가를 원 단위로 반올림하므로 실제 배정 주식수와 1주 차이가 날 수 있고, 실제 계좌에서는 증권사 잔고가 최종입니다 (H5에서 맞춤).
- 미리 고친 시계열(오늘 받은 수정 캔들 전체)은 쓰지 않습니다. t 뒤에 일어난 분할까지 t의 과거에 들어가기 때문입니다.

## 만드는 명령

```text
stonk-research mf-history adjustments [--data <시세 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
```

- `mf-history fetch --datago`로 받아 둔 시세를 날짜 순으로 한 번 훑습니다. 키를 쓰지 않고 아무것도 부르지 않으며, 원본 파일은 고치지 않습니다.
- 표와 보고서를 통째로 다시 씁니다 (임시 이름으로 쓴 뒤 이름 바꾸기). 같은 원본이면 같은 바이트입니다.
- 시세 폴더(`--data` 또는 설정 파일의 `"data"`)가 있으면 분봉도 봅니다: 종목마다 이어진 두 기록일에서 `뒷날 첫 봉 시가 ÷ (앞날 마지막 봉 종가 × C(앞날→뒷날)) − 1`이 ±30% 안인지.
- 보고서(`reports/adjustments.md`)에 적는 것:
  - 기간, 거래일 수, **표의 행 수**와 종류마다의 수, `review` 수
  - 등락률 검산 어긋남, 일봉 시가와 분봉의 ±30% 밖 갭 (재상장은 빼고 따로 셈). 0이 아니면 계수가 빠졌거나 틀렸을 수 있다. 정리매매(상장폐지 전)는 가격제한폭이 없어 여기에 나올 수 있다
  - 알려진 일: 에코프로(`086520`) 2024-04-25가 `r = 0.2`인지 (기간 밖이면 "보지 않음")
  - 권리락 줄마다 `1/r − 1` (무상증자 배정 비율의 어림, DART와 대조용), 분할·병합, 재상장(인적분할 의심), 그 밖
  - 계수가 1인 날의 ISIN 바뀜과 30거래일 넘게 빈 뒤의 첫날
- 끝 코드는 표를 쓰면 0입니다. 검사 결과는 보고서와 화면의 수로 판단합니다.

## 검사 (`adjustments verify`)

```text
stonk-research adjustments verify <계수 표 파일>
```

한 줄을 찍습니다. 통과면 `ok rows=<행 수> symbols=<종목 수> range=<첫날>..<끝날> sha256=<64자리>`와 끝 코드 0, 아니면 `refused: <까닭>`과 끝 코드 1, 인자가 틀리면 끝 코드 2입니다. 파일 크기는 **2MB**(2,097,152바이트)까지이며 빈 파일이나 마지막 줄바꿈이 없는 잘린 파일도 거절합니다. 설정도 환경 변수도 키도 읽지 않고 아무것도 부르지 않습니다. 서버 워커에도 같은 코드(`PriceAdjustmentFile.VerifyFile`)로 같은 명령이 있습니다: `Stonk.Worker adjustments verify <계수 표 파일>`.

## 연구용 PC: 계수 표 올리기

`mf-history adjustments`가 쓴 `derived/adjustments/factors.csv`를 [레시피 올리기](recipes.md#연구용-pc-레시피-올리기)와 같은 방식으로 올립니다 (`<remote>`와 폴더 `stonk-data`는 [data-sync.md](data-sync.md)와 같습니다).

윈도우 (PowerShell):

```powershell
# 1. 서버와 같은 검사로 먼저 확인한다. "ok rows=... sha256=..." 한 줄이 나와야 한다.
stonk-research adjustments verify C:\stonk-research\mf-history\derived\adjustments\factors.csv

# 2. 올린다: 이력을 남기고, 서버가 읽을 경로를 바꾼다.
$stamp = Get-Date -Format yyyyMMdd-HHmmss
rclone copyto C:\stonk-research\mf-history\derived\adjustments\factors.csv "<remote>:stonk-data/adjustments/history/factors-$stamp.csv"
rclone copyto C:\stonk-research\mf-history\derived\adjustments\factors.csv "<remote>:stonk-data/adjustments/factors.csv"
```

리눅스:

```bash
stonk-research adjustments verify ~/stonk-research/mf-history/derived/adjustments/factors.csv
stamp="$(date +%Y%m%d-%H%M%S)"
rclone copyto ~/stonk-research/mf-history/derived/adjustments/factors.csv "<remote>:stonk-data/adjustments/history/factors-$stamp.csv"
rclone copyto ~/stonk-research/mf-history/derived/adjustments/factors.csv "<remote>:stonk-data/adjustments/factors.csv"
```

## 서버가 받아 놓기 (`stonk-adjustments-fetch`)

[레시피 받기](recipes.md#서버-받아서-놓기-stonk-recipe-fetch)와 같은 구조입니다. `deploy/linux`에 있고 `install.sh`가 설치합니다 (`stonk-sync` 계정, rclone 로그인, `/etc/stonk-sync/sync.env` 공유).

| 파일 | 하는 일 |
| --- | --- |
| `/usr/local/bin/stonk-adjustments-fetch` | `<remote>:<폴더>/adjustments/factors.csv`를 최대 2MB+1바이트만 읽어 `Stonk.Worker adjustments verify`로 검사하고, 통과하면 임시 이름으로 쓴 뒤 이름 바꾸기로 놓습니다 |
| `stonk-adjustments-fetch.service` | `stonk-sync` 계정, 최저 CPU·디스크 우선순위, 워커의 `/etc/stonk`·`/var/lib/stonk-worker`는 보지 못하고 `/var/lib/stonk/adjustments`만 씁니다 |
| `stonk-adjustments-fetch.timer` | 하루 세 번, 장 밖 (02:55, 16:55, 20:55 한국 시간, 5분 안 무작위 지연). **기본은 꺼져 있고 `install.sh`는 켜지 않습니다** |
| `/var/lib/stonk/adjustments/factors.csv` | 폴더 `0755 stonk-sync`, 파일 `0644`. 워커(`stonk`)는 읽기만 합니다 |

원격에 없는 것, 2MB 넘음, 빈 파일, 잘린 파일, 검사가 거절한 것, rclone 실패는 지금 놓인 표를 바꾸지 않습니다. 켜려면:

```bash
sudo systemctl enable --now stonk-adjustments-fetch.timer
sudo systemctl start stonk-adjustments-fetch.service
journalctl -u stonk-adjustments-fetch -n 20 --no-pager
```

## 서버의 아침 기준가 추정 (`MarketData:BasePriceEstimateEnabled`)

공공데이터포털은 다음 영업일 13시 뒤에 나오므로, 서버가 장 시작 전에 **어제와 오늘**의 기준가를 알기 위해 아침마다 가격제한 조회(`GET /api/v1/price-limits`)로 상·하한가를 받아 KRX ±30% 호가 단위 절사 규칙을 되짚어 기준가를 추정합니다 ([holding-period.md 5.4](holding-period.md#54-서버는-계수를-어떻게-아는가), H3). **기본은 꺼짐**입니다.

| 설정 (`/etc/stonk/stonk.env`) | 기본값 | 뜻 |
| --- | --- | --- |
| `MarketData__BasePriceEstimateEnabled` | `false` | 켜고 끔. 끄면 조회·쓰기·판단 건너뜀이 모두 동작하지 않습니다 |
| `MarketData__AdjustmentsFile` | `/var/lib/stonk/adjustments/factors.csv` | 받아 놓은 계수 표 (읽기만) |
| `MarketData__BasePriceQueryStartMinutesBeforeOpen` | `30` | 장 시작 몇 분 전부터 조회할지 (기본 08:30) |
| `MarketData__BasePriceQueryCutoffMinutesBeforeOpen` | `1` | 장 시작 몇 분 전에 멈출지 (기본 08:59, 장중에는 절대 실행하지 않음) |
| `MarketData__BasePriceKeepDays` | `90` | 이보다 오래된 추정 파일은 지움 |
| `MarketData__PreviousCloseBasePriceEnabled` | `false` | 켜면 규칙이 받는 전일 종가가 그날 기준가(받아 둔 표 + 아침 추정, 모르면 앞 종가 표시와 ±30% 방어선)입니다. 검증의 `--adjustments`와 같은 코드 ([holding-period.md 5.5](holding-period.md#55-고친-전일-종가-갭-블록에도), H4). 끄면 앞 종가 그대로 |

- **대상과 한도**: 감시 종목(`MalphiteFeed:TopN` 또는 `Worker:WatchSymbols`) ∪ 들고 있는 종목. 기존 토스 클라이언트·단일 토큰·`MARKET_DATA` 속도 제한을 그대로 쓰고, 실패는 로그만 남기고 건너뜁니다.
- **조회 실패 시**: `BasePriceEstimateEnabled=true`일 때 아침 조회가 실패했거나 가격제한폭이 없는 종목은 그날 기준가를 모르는 것으로 보고, 매매 루프가 그 종목의 **새 매수 신호만 막습니다**. 이미 들고 있는 보유의 청산(손절·목표 수익 등 매도 신호), 분봉 기록, 장 마감 전 정리는 그대로 돕니다.
- **보유 조정 시점 (`IPriceAdjustmentSource`)**: 워커는 `FilePriceAdjustmentSource`를 `IPriceAdjustmentSource`로 등록해 H5의 주문 기록(`OrderLedger`), 가상 계좌(`VirtualAccount`), 일봉 보기(`LiveDailyBarHistory`)에 받아 둔 `factors.csv`를 연결합니다. 기능이 꺼져 있거나 파일이 없거나 검사를 통과하지 못하면 빈 표(`PriceAdjustments.Empty`)를 돌려주어 아무것도 고치지 않습니다. 주문 기록과 가상 계좌는 자정 직후 새 날을 열 때(`OpenDay`) 받아 둔 `factors.csv`만 쓰며, 08:30~08:59에 도착하는 아침 기준가 추정에 의존하거나 장전에 보유를 다시 고치지 않습니다(아침 추정은 장전 확인·새 매수 차단·하루 묶음 기록 역할).
- **저장 및 하루 묶음**: 서버는 `/var/lib/stonk-worker/market-data/base-prices/YYYY-MM-DD.csv`에 쓰고, `DataOutbox__Enabled=true`이면 하루 묶음(형식 버전 3)의 `bars/YYYY-MM-DD/base-prices.csv`로 싣습니다. `import-days`는 그날 폴더의 분봉 옆에 그대로 풉니다.

```text
#stonk-base-prices v1 date=2026-12-16 tz=Asia/Seoul source=toss-price-limits
symbol,status,upper_limit,lower_limit,base_price,candidate_min,candidate_max,candidate_count,previous_close,estimated_factor,queried_at,flags
005930,ok,91000,49000,70000,70000,70000,1,70000,1,2026-12-16T08:30:05+09:00,
```

- `status`: `ok`, `no-limits`(제한폭 없음·신규상장 등), `failed`(조회 실패).
- 호가 단위 경계에서 같은 상·하한가를 내는 기준가가 둘이면 가운데 값을 `base_price`에 적고 `candidate_min`·`candidate_max`·`candidate_count`와 `estimated` 표시를 남깁니다. 앞 종가가 후보에 들지 않으면 `changed` 표시와 추정 계수를 적습니다.

## 연구용 PC: 추정과 계수 표 대조 (`mf-history adjustments-compare`)

```text
stonk-research mf-history adjustments-compare [--data <시세 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
```

하루 묶음(형식 3)이 가져온 `<시세 폴더>/YYYY-MM-DD/base-prices.csv`를 `derived/adjustments/factors.csv` 및 `raw/datago/stock-price/`의 공식 기준가(`clpr − vs`)와 견주어, 정확 일치·호가 경계 후보 안 일치·어긋난 수·오탐·미확인 건수를 `reports/adjustments-compare.md`에 적습니다. 부르는 것은 없습니다.
