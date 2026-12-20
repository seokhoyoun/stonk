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

한 줄을 찍습니다. 통과면 `ok id=<requestId> symbols=<종목 수> pairs=<쌍 수>`와 끝 코드 0, 아니면 `refused: <까닭>`과 끝 코드 1, 인자가 틀리면 끝 코드 2. 설정도 환경 변수도 키도 읽지 않고 아무것도 부르지 않습니다. 서버의 워커에도 같은 코드로 같은 명령이 있습니다: `Stonk.Worker bar-request verify <목록 파일>` (아래 "서버가 받아 놓기").

## 만들기 (`mf-history bars-request`)

```text
stonk-research mf-history bars-request [--top-n N] [--data <시세 폴더>] [--archives <묶음 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
```

1. 받아 둔 data.go.kr 시세의 거래일 T마다(`--from`/`--to`로 좁힘, 오늘 앞의 날만) `--feed-history <mf-history>/feeds`가 그날 고를 감시 종목을 구합니다. 검증과 같은 코드(`DatedFeedWatchlist`)이므로 고르는 규칙도 같습니다: 그날 장 시작 전에 만들어진 가장 새 피드의 앞 `--top-n`(기본 30, 검증의 `--top-n`과 같게) 종목. 그날 아침까지 피드가 없는 날은 건너뜁니다.
2. 시세 폴더(`--data`나 설정 파일의 `"data"`, `sync`가 하루 묶음을 넣는 곳)에 `T/<종목>.csv`가 있으면 뺍니다. data.go.kr가 그날 그 종목의 거래량(`trqu`)을 0으로 준 것(거래정지 등, 봉이 없는 것이 맞음)도 뺍니다. 서버의 상태 파일이 토스에 없다고 한 것도 뺍니다 (아래).
3. 남은 것을 종목마다 날짜로 묶어 위 형식으로 만들고, **같은 검사를 그 바이트에 돌려** 통과해야 `<mf-history>/request.json`과 `<mf-history>/state/bar-requests/request-<requestId>.json`에 씁니다. 통과하지 못하면(예: 쌍이 50,000개를 넘음) 아무것도 쓰지 않고 끝 코드 1.
4. 화면에 거래일 수, 감시한 종목·날 수, 그 가운데 분봉이 있는 것·거래량 0·빠진 것, **목록의 종목 수와 쌍 수**, 검사 줄, 올리는 rclone 명령을 찍습니다. 같은 자료로 같은 때에 두 번 돌리면 같은 바이트입니다.

키를 쓰지 않고 아무것도 부르지 않습니다. 서버가 "토스에 없음"이라고 알려 온 쌍(`no-bars`, `unknown-symbol`)은 뺍니다. 서버의 상태 파일(`stonk-extra-status.json`, 아래 "서버가 받기")은 `sync`가 `<묶음 폴더>/extra/`로 받아 두고, 이 명령은 `--archives`나 설정 파일의 `"archives"`로 그 폴더를 찾습니다. 상태 파일이 없거나 읽을 수 없으면 그렇다고 한 줄 찍고 빼지 않습니다 (서버는 받은 결과를 적어 두므로 다시 묻지 않습니다).

## 무엇이 남았는지 (`mf-history bars-coverage`)

```text
stonk-research mf-history bars-coverage [--top-n N] [--data <시세 폴더>] [--archives <묶음 폴더>] [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--dir <폴더>] [--config <설정 파일>]
```

`bars-request`와 같은 (종목, 날)을 같은 규칙으로 구해, 하나하나를 시세 폴더와 서버의 상태 파일로 나눕니다: 하루 묶음에 있음, 받아서 더함(그날 `import.json`의 `extras`), 거래정지(그날 거래량 0), 토스에 없음(봉 없음 / 없는 종목), 그리고 남은 것(서버가 받았지만 아직 더하지 않음, 서버의 하루 묶음에 있음, 서버가 받지 못함, 아직). 수와 비율을 화면과 `<mf-history>/reports/bars-coverage.md`에 쓰고, 토스에 없는 것과 남은 것은 종목마다 날짜를 적습니다. 키를 쓰지 않고 아무것도 부르지 않습니다.

## 올리기 (사람이 돌림)

`<remote>`와 폴더(`stonk-data`)는 [data-sync.md](data-sync.md#한-번-rclone-설치와-로그인)의 것과 같습니다.

```text
rclone copyto <mf-history>/request.json "<remote>:stonk-data/bar-requests/history/request-<requestId>.json"
rclone copyto <mf-history>/request.json "<remote>:stonk-data/bar-requests/current.json"
```

새 목록은 앞 목록을 바꿉니다. 서버는 켜 두었으면 하루 세 번 `current.json`을 받아 놓고(아래 "서버가 받아 놓기"), 워커가 따로 켜 두었으면 그 목록의 분봉을 받습니다(아래 "서버가 받기").

## 서버가 받아 놓기 (`stonk-bar-request-fetch`)

[레시피 받기](recipes.md#서버-받아서-놓기-stonk-recipe-fetch)를 그대로 본뜬 스크립트와 유닛입니다. `deploy/linux`에 있고 `install.sh`가 설치합니다. 가격 묶음을 올리는 계정(`stonk-sync`), rclone 로그인, `/etc/stonk-sync/sync.env`를 함께 씁니다. **목록을 받아 검사하고 제자리에 둘 뿐, 분봉은 받지 않습니다.** 분봉은 워커가 따로 켜는 설정 뒤에서 받습니다 (아래 "서버가 받기").

| 파일 | 하는 일 |
| --- | --- |
| `/usr/local/bin/stonk-bar-request-fetch` | 아래를 한 번 합니다 |
| `stonk-bar-request-fetch.service` | 위 스크립트를 `stonk-sync` 계정으로, 가장 낮은 CPU·디스크 우선순위와 10분 제한으로 돌립니다. 워커의 유닛과 어떤 의존도 없습니다. 워커의 설정(`/etc/stonk`)과 데이터(`/var/lib/stonk-worker`)는 보지 못하고, 쓸 수 있는 곳은 자기 폴더와 `/var/lib/stonk/bar-requests`뿐입니다 |
| `stonk-bar-request-fetch.timer` | 하루 세 번, 장 밖 (16:45, 20:45, 02:45 한국 시간, 5분 안의 무작위 지연). 놓친 실행은 서버가 켜진 뒤 곧 합니다. **기본은 꺼져 있고 `install.sh`는 켜지 않습니다** (원격 이름과 rclone 로그인이 있어도) |
| `/var/lib/stonk/bar-requests/` | 목록 폴더. `stonk-sync`가 주인(0755), 목록은 0644. 워커(`stonk`)는 읽을 수만 있습니다 (`MarketData__ExtraBarsEnabled`를 켰을 때만 읽음) |

한 번 돌 때 하는 일:

1. `rclone cat <remote>:<폴더>/bar-requests/current.json --count 2097153`으로 **2,097,153바이트까지만** 읽어 자기 캐시 폴더(`/var/cache/stonk-sync/bar-request/`, 0700)에 둡니다. 2MB를 넘거나 비었으면 받지 않습니다.
2. 지금 놓인 목록과 같은 바이트면 아무것도 하지 않습니다 (`unchanged`).
3. 설치된 워커로 검사합니다: `/opt/stonk/current/Stonk.Worker bar-request verify <받은 파일>`. 위 "검사"와 같은 코드(`BarRequestFile`)이고 같은 줄을 찍습니다. 설정도 환경 변수도 읽지 않고, 매매 루프를 시작하지 않습니다.
4. 통과하면 같은 폴더에 임시 이름으로 복사해 0644로 하고, 검사한 파일과 해시가 같은지 본 뒤 `current.json`으로 이름을 바꿉니다.

**지켜지는 것**: 검사를 통과하지 못한 것, 2MB를 넘는 것, 빈 것, 원격에 없는 것, 받다가 실패한 것은 지금 놓인 목록을 바꾸지 않습니다. 로그 한 줄로 끝납니다. 이 유닛은 워커를 시작하거나 멈추거나 재시작하지 않습니다. 켜지 않은 서버에서는 폴더 하나(비어 있음)와 유닛 파일이 생길 뿐 아무것도 돌지 않습니다.

로그 (`journalctl -u stonk-bar-request-fetch`):

| 줄 | 뜻 | 유닛 |
| --- | --- | --- |
| `not configured …`, `rclone is not installed …`, `rclone config … is missing …` | 설정 전. 아무것도 받지 않음 | 성공 |
| `bar request folder … does not exist or is not writable …` | `install.sh`를 다시 돌립니다 | 성공 |
| `the worker (…) is not installed, so a download cannot be checked …` | 워커가 아직 설치되지 않음. 받지 않음 | 성공 |
| `no bar request on the remote (…); kept …` | 원격에 `current.json`이 없음. 지금 것을 둠 | 성공 |
| `unchanged: …` | 같은 목록 | 성공 |
| `installed the bar request from the remote: id=… symbols=… pairs=… sha256=… (replaced …)` | 새 목록을 놓음 | 성공 |
| `refused the bar request on the remote (refused: <이유>); kept …` | 검사가 받지 않음 (또는 2MB 넘음, 빈 파일). 지금 것을 둠 | 실패 |
| `fetch failed (rclone exit N); kept …` | 네트워크, 로그인 등. 지금 것을 둠. 다음 실행이 다시 함 | 실패 |

### 서버에서 켜는 법 (사람이 한 번)

[data-sync.md의 "서버에서 한 번 해야 하는 일"](data-sync.md#서버에서-한-번-해야-하는-일) 1~3(설치, rclone 로그인, `sync.env`의 원격 이름)이 끝난 서버라고 봅니다.

1. 새 스크립트와 유닛을 설치합니다. `install.sh`를 다시 돌립니다 (안전합니다. 있는 설정 파일은 그대로 두고, 이 타이머는 켜지 않습니다).

   ```bash
   git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
   ```

2. 설치된 워커가 `bar-request verify`를 아는 버전(v0.9.0보다 새 릴리스)인지 봅니다. 자동 업데이트가 켜져 있으면 곧 그렇게 됩니다. 모르는 버전이면 검사가 60초 제한에 걸려 `could not check the bar request …`로 끝나고 아무것도 놓지 않습니다 (그 사이 키도 설정도 볼 수 없는 계정이라 매매와 상관없습니다). 그러니 버전이 오른 뒤에 켭니다.

   ```bash
   /opt/stonk/current/Stonk.Worker --version
   ```

3. 타이머를 켜고 한 번 돌려 봅니다.

   ```bash
   sudo systemctl enable --now stonk-bar-request-fetch.timer
   sudo systemctl start stonk-bar-request-fetch.service
   journalctl -u stonk-bar-request-fetch -n 20 --no-pager
   ```

   연구용 PC가 목록을 올렸으면 `installed the bar request from the remote: id=…`가, 아직이면 `no bar request on the remote`가 보입니다. `symbols`와 `pairs`가 연구용 PC의 `bars-request`가 찍은 수와 같아야 합니다.

끄려면 `sudo systemctl disable --now stonk-bar-request-fetch.timer`. 놓인 목록은 그대로 남고, 매매에는 영향이 없습니다.

## 서버가 받기 (워커, `MarketData:ExtraBarsEnabled`)

놓인 목록의 (종목, 날)마다 분봉을 받아 하루 묶음과 같은 길로 연구용 PC에 보내는 일입니다 ([magic-formula-history.md 9의 11단계](magic-formula-history.md#9-구현-단계-작은-pr), 설계는 [7](magic-formula-history.md#서버-받기-워커-장-밖-시간)). **기본은 꺼져 있고, 꺼진 서버에서는 목록 파일이 있어도 읽지 않으며 하는 일이 바이트까지 예전과 같습니다** (시험 `ExtraBarsTests`가 확인합니다).

| 설정 (`/etc/stonk/stonk.env`) | 기본값 | 뜻 |
| --- | --- | --- |
| `MarketData__ExtraBarsEnabled` | `false` | 켜면 목록의 분봉을 받습니다 |
| `MarketData__ExtraRequestFile` | `/var/lib/stonk/bar-requests/current.json` | 위 유닛이 놓는 목록. 워커는 읽기만 합니다 |
| `MarketData__ExtraMaxMegabytes` | `512` | 받았지만 올라간 것이 확인되지 않은 것(`extra/`의 파일과 그 묶음)의 합의 한도. 닿으면 업로드 확인을 기다립니다 |

**언제.** 장이 열렸을 수 있는 동안에는 하지 않습니다. 장 밖에서도 기록 쪽의 다른 일(장 마감 뒤 다시 받기, 하루 묶음 쓰기, 과거 분봉 받기)이 모두 할 일이 없을 때(또는 과거 분봉 받기가 용량 한도로 기다릴 때)만 한 걸음씩 합니다. 디스크 여유가 `MarketData__LowDiskFreeMegabytes` 아래면 받지 않습니다. 하루 묶음(`DataOutbox__Enabled`)이 꺼져 있으면 내보낼 길이 없으므로 받지 않고, 그렇다고 한 줄 남깁니다.

**토큰과 호출 한도.** 따로 프로세스를 띄우지 않고 매매 프로그램 안의 기록 쪽이 같은 캔들 조회(`TossMinuteBarClient.GetMinuteBarsAsync`, 15:31부터(수능 날은 16:31부터, [market-data.md "장 시간이 다른 날"](market-data.md#장-시간이-다른-날)) `before`로 앞으로, `adjusted=false`)를 부릅니다. 그래서 토스 접근 토큰은 서버에 하나인 그대로이고([market-data.md의 "접근 토큰을 나눠 쓰는 것"](market-data.md#접근-토큰을-나눠-쓰는-것)), 호출은 모든 조회가 나눠 쓰는 초당 10회 간격 하나를 지나며, 종목·날 하나마다 `MarketData__FetchPauseMilliseconds`(0.3초)를 쉽니다. 한 번에 한 쌍씩만 묻습니다. 장중에는 묻지 않으므로 매매 루프의 조회와 겹치지 않습니다.

**어디에.** 서버의 분봉 폴더(`minute/`)가 아니라 `market-data/extra/YYYY-MM-DD/<종목>.csv`에 [분봉 파일 형식](minute-bar-format.md) 그대로(출처 `toss-candles`) 씁니다. 서버의 창(`KeepDays`, `MaxTotalMegabytes`), 비운 날(`released.json`), 과거 분봉 받기(`backfill.json`), 하루 묶음은 바뀌지 않습니다. 서버의 `minute/D/<종목>.csv`가 있는 쌍은 묻지 않습니다 (`on-server`, 하루 묶음이 나릅니다). 다만 수능 날에 그 파일이 15:30에서 끊겼으면 있는 것으로 보지 않고 물어 `extra/`에 씁니다.

**결과 (`market-data/state/extra.json`, 쌍마다).**

| 상태 | 뜻 |
| --- | --- |
| `fetched` | 봉이 와서 `extra/`에 씀 |
| `no-bars` | 성공했지만 그날 정규장 봉이 하나도 없음 |
| `unknown-symbol` | 4xx(400, 404, 422)가 왔고, 그 종목의 목록의 가장 늦은 날로 한 번 더 물어 같은 답(같은 HTTP 상태와 오류 코드)이 옴. 그 종목의 모든 날을 이렇게 적고 더 묻지 않음 (뒤의 목록에 같은 종목의 새 날이 와도). 그 종목에 봉을 준 날이 이미 있으면 4xx는 한 번의 실패로만 셈 |
| `failed` | 다른 오류로 다섯 번 실패. 실패할 때마다 기록 쪽 전체가 1, 2, 4, …분(최대 60분) 물러나고, 그 쌍은 줄의 뒤로 감. 429는 토스 클라이언트가 `Retry-After`만큼 기다림. 새 목록(다른 `requestId`)이 그 쌍을 다시 넣으면 다시 시도 |
| `on-server` | 서버의 `minute/`에 있어 묻지 않음 |

수능 날(16:30 마감)의 `fetched`·`on-server`에는 `"through": "16:30"`(그 마감까지 받았음)을 붙입니다. 이것이 없는 수능 날의 `fetched`·`on-server`는 v0.31.0까지의 서버가 15:30까지만 받은 것이라, 새 목록이 그 쌍을 다시 넣으면 다시 묻고(로그 `N of them are fetched again`), 그 파일은 이미 묶음에 나갔어도 다음 번호의 묶음에 다시 담습니다 (`refetch`에 적어 두었다가 묶으면 지움). 보통 날에는 `through`를 적지 않습니다.

한 번 답을 얻은 쌍(`failed`와 위의 수능 날 말고)은 새 목록에 다시 나와도 묻지 않습니다. 다시 시작해도 남은 것부터 이어 가고, `extra/`에 파일이 있는 쌍은 상태 파일을 잃었어도 받은 것으로 봅니다. 줄은 최근 날부터, 날마다 종목끼리 모아 돌므로 날이 하나씩 끝납니다.

**묶음.** 한 날의 쌍이 모두 답을 얻으면 그날 `extra/`에 새로 생긴 파일을 `stonk-extra-YYYY-MM-DD-NN.tar.gz`(하루 묶음과 같은 버전 2, `day.json` 없음, 목록에 `"kind": "extra"`)로 묶음 폴더(`DataOutbox__Directory`)에 씁니다. `NN`은 01부터이고 한 번 쓴 이름은 다시 쓰지 않습니다 (뒤에 같은 날에 종목이 더 오면 다음 번호). 같은 폴더에 `stonk-extra-status.json`(목록 아이디, 쌍마다의 상태, 상태별 합계, 받는 중에는 30분마다, 묶음을 쓰거나 목록을 끝내면 곧)을 씁니다. 둘 다 0640이고 [`stonk-data-sync`](data-sync.md#서버-올리는-쪽-stonk-data-sync)가 `<폴더>/extra/`로 올립니다.

**지우기.** `stonk-data-sync`가 원격을 확인해 쓴 영수증에 이름, 크기, SHA-256이 맞게 적힌 묶음만, 그 묶음과 그것이 나른 `extra/`의 파일을 지웁니다. 확인되기 전에는 아무리 오래되어도 지우지 않고, `ExtraMaxMegabytes`에 닿으면 받기를 멈추고 기다립니다(그동안 받은 것은 곧 묶어 올라갈 수 있게 함). 확인 전에 묶음 폴더에서 사라진 묶음은 그 파일을 다음 번호로 다시 묶습니다.

로그 (`journalctl -u stonk-worker`, 모두 `Extra minute bars`로 시작):

| 줄 | 뜻 |
| --- | --- |
| `… are on: the research PC's list … is fetched into …` | 켜졌음 (한 번) |
| `… are on, but the daily archives (DataOutbox:Enabled) are off …` | 하루 묶음이 꺼져 있어 받지 않음 (한 번) |
| `…: there is no list at …` | 놓인 목록이 없음 |
| `…: list <id> has N symbol-day(s) for M symbol(s); K to fetch, …` | 새 목록을 읽음 |
| `…: the list is not used: <이유>` | 목록이 검사를 통과하지 못함. 바뀔 때까지 받지 않음 |
| `…: the broker does not know <종목> …` | `unknown-symbol` |
| `…: wrote stonk-extra-… (N symbol(s), M bars) into the outbox.` | 묶음 하나 |
| `…: N archive(s) confirmed uploaded by stonk-data-sync; deleted …` | 영수증 뒤에 지움 |
| `… are waiting: N MB not yet confirmed uploaded …` | 한도에 닿아 기다림 |
| `…: list <id> is done …` | 목록을 다 받음 |

### 켜는 법 (사람이 한 번)

위 "서버에서 켜는 법"으로 목록 받기를 켰고, [data-sync.md](data-sync.md#서버에서-한-번-해야-하는-일)대로 하루 묶음(`DataOutbox__Enabled=true`)과 `stonk-data-sync.timer`가 켜져 있는 서버라고 봅니다.

1. 워커가 이 설정을 아는 버전인지 봅니다 (이 변경이 든 릴리스보다 새 것). `install.sh`를 다시 돌려 새 `stonk-data-sync` 스크립트도 설치합니다 (예전 스크립트는 `extra/`를 올리지 않으므로, 워커만 새것이면 묶음이 올라가지 않고 한도에서 멈춥니다).

   ```bash
   /opt/stonk/current/Stonk.Worker --version
   git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
   ```

2. `/etc/stonk/stonk.env`에 한 줄을 넣고 워커를 재시작합니다. 재시작은 장 밖 시간에 합니다.

   ```bash
   echo 'MarketData__ExtraBarsEnabled=true' | sudo tee -a /etc/stonk/stonk.env
   sudo systemctl restart stonk-worker
   journalctl -u stonk-worker -n 50 --no-pager | grep 'Extra minute bars'
   ```

   장 밖이고 과거 분봉 받기가 할 일이 없으면 곧 `list <id> has N symbol-day(s) …`가 보입니다. 과거 분봉 받기가 아직 돌고 있으면 그것이 끝나거나 한도로 기다릴 때 시작합니다.

3. 다음 업로드 뒤에 `journalctl -u stonk-data-sync -n 20 --no-pager`에 `extra done; N of M extra archive(s) confirmed`가 보이고, 워커 로그에 `archive(s) confirmed uploaded … deleted`가 보입니다.

끄려면 그 줄을 지우거나 `false`로 하고 워커를 재시작합니다. 받다 만 것은 `extra/`와 `state/extra.json`에 남고, 다시 켜면 이어 갑니다. 끈 동안 남은 묶음은 `stonk-data-sync`가 그대로 올리지만, 워커가 영수증을 읽지 않으므로 지워지지 않습니다. 매매에는 어느 쪽도 영향이 없습니다.
