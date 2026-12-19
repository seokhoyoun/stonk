# 빠진 분봉 목록 형식 (`stonk-bar-request` 버전 1)

연구용 PC가 "이 종목의 이 날 분봉이 없다"고 서버에 넘기는 목록의 형식입니다. 왜 필요한지, 서버가 받아서 무엇을 하는지는 [magic-formula-history.md의 7](magic-formula-history.md#7-빠진-분봉-받기-서버)에 있습니다. 읽고 검사하는 코드는 `Stonk.Core.MarketData`의 `BarRequestFile` 하나이고, 만드는 쪽(연구용 PC)과 받는 쪽(서버)이 같은 코드를 씁니다.

> **목록에는 종목코드와 날짜만 듭니다.** 시세 값(가격, 시가총액, 거래량), 피드의 순위나 점수, 회사 이름, 키, 계좌, 서버 주소는 넣을 칸이 없고, 모르는 칸이 있으면 검사가 거절합니다.

## 예

```json
{
  "format": "stonk-bar-request",
  "version": 1,
  "requestId": "20261220-090000",
  "createdAt": "2026-12-20T09:00:00+09:00",
  "items": [
    { "symbol": "000000", "dates": ["2023-03-02", "2023-03-03"] }
  ]
}
```

(값은 지어낸 것입니다.)

## 칸

| 칸 | 뜻 | 규칙 |
| --- | --- | --- |
| `format` | 형식 이름 | `"stonk-bar-request"` 그대로 |
| `version` | 형식 버전 | 정수 `1`. 다른 버전은 거절 (읽는 쪽이 모르는 형식을 짐작하지 않음) |
| `requestId` | 목록의 이름 | 영문자, 숫자, `.`, `_`, `-`로 1~64자. 만드는 명령은 한국 시간의 `yyyyMMdd-HHmmss` |
| `createdAt` | 만든 때 | 날짜와 시각과 시간대 (`2026-12-20T09:00:00+09:00`). 정보일 뿐 무엇을 정하지 않음 |
| `items` | 종목마다 하나 | 배열. 비어도 됨 (빠진 것이 없음) |
| `items[].symbol` | 종목코드 | KRX 6자리 (`^[0-9][0-9A-Z]{5}$`, [분봉 파일](minute-bar-format.md)과 같은 규칙). 한 목록에 한 번만 |
| `items[].dates` | 분봉이 없는 날 | `YYYY-MM-DD` 배열, 비면 안 됨. 같은 날 두 번 안 됨. 2022-11-23(토스 1분봉의 첫날) 이상이고 검사하는 쪽의 **오늘(한국 날짜)보다 앞** |

목록 전체에 대해:

- 파일은 **2MB**(2,097,152바이트)까지. 서버는 원격 파일을 이만큼만 읽습니다. 쌍 3만 개가 400KB쯤입니다.
- (종목, 날) 쌍은 **50,000개**까지.
- JSON 주석, 끝의 쉼표, 같은 이름의 칸 두 번은 거절합니다.

## 검사 (`bar-request verify`)

```text
stonk-research bar-request verify <목록 파일>
```

한 줄을 찍습니다. 통과면 `ok id=<requestId> symbols=<종목 수> pairs=<쌍 수>`와 끝 코드 0, 아니면 `refused: <까닭>`과 끝 코드 1, 인자가 틀리면 끝 코드 2. 설정도 환경 변수도 키도 읽지 않고 아무것도 부르지 않습니다. 서버의 워커에도 같은 코드로 같은 명령을 둡니다 ([magic-formula-history.md 9의 10단계](magic-formula-history.md#9-구현-단계-작은-pr), 아직 없음).

## 만들기 (`mf-history bars-request`)

```text
stonk-research mf-history bars-request [--top-n N] [--data <시세 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
```

1. 받아 둔 data.go.kr 시세의 거래일 T마다(`--from`/`--to`로 좁힘, 오늘 앞의 날만) `--feed-history <mf-history>/feeds`가 그날 고를 감시 종목을 구합니다. 검증과 같은 코드(`DatedFeedWatchlist`)이므로 고르는 규칙도 같습니다: 그날 장 시작 전에 만들어진 가장 새 피드의 앞 `--top-n`(기본 30, 검증의 `--top-n`과 같게) 종목. 그날 아침까지 피드가 없는 날은 건너뜁니다.
2. 시세 폴더(`--data`나 설정 파일의 `"data"`, `sync`가 하루 묶음을 넣는 곳)에 `T/<종목>.csv`가 있으면 뺍니다. data.go.kr가 그날 그 종목의 거래량(`trqu`)을 0으로 준 것(거래정지 등, 봉이 없는 것이 맞음)도 뺍니다.
3. 남은 것을 종목마다 날짜로 묶어 위 형식으로 만들고, **같은 검사를 그 바이트에 돌려** 통과해야 `<mf-history>/request.json`과 `<mf-history>/state/bar-requests/request-<requestId>.json`에 씁니다. 통과하지 못하면(예: 쌍이 50,000개를 넘음) 아무것도 쓰지 않고 끝 코드 1.
4. 화면에 거래일 수, 감시한 종목·날 수, 그 가운데 분봉이 있는 것·거래량 0·빠진 것, **목록의 종목 수와 쌍 수**, 검사 줄, 올리는 rclone 명령을 찍습니다. 같은 자료로 같은 때에 두 번 돌리면 같은 바이트입니다.

키를 쓰지 않고 아무것도 부르지 않습니다. 서버가 "토스에 없음"이라고 알려 온 쌍을 빼는 것은 서버의 상태 파일(`stonk-extra-status.json`)이 생긴 뒤(12단계)에 더합니다. 그때까지는 다시 돌리면 그런 쌍도 다시 목록에 들지만, 서버는 받은 결과를 적어 두므로 다시 묻지 않습니다.

## 올리기 (사람이 돌림)

`<remote>`와 폴더(`stonk-data`)는 [data-sync.md](data-sync.md#한-번-rclone-설치와-로그인)의 것과 같습니다.

```text
rclone copyto <mf-history>/request.json "<remote>:stonk-data/bar-requests/history/request-<requestId>.json"
rclone copyto <mf-history>/request.json "<remote>:stonk-data/bar-requests/current.json"
```

새 목록은 앞 목록을 바꿉니다. 서버가 목록을 받아 놓는 것(`stonk-bar-request-fetch`)과 받는 것(워커)은 10·11단계이고 아직 없습니다.
