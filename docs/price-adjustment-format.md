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
