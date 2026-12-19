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

새 목록은 앞 목록을 바꿉니다. 서버는 켜 두었으면 하루 세 번 `current.json`을 받아 놓습니다 (아래). 그 목록의 분봉을 받는 것(워커)은 11단계이고 아직 없습니다.

## 서버가 받아 놓기 (`stonk-bar-request-fetch`)

[레시피 받기](recipes.md#서버-받아서-놓기-stonk-recipe-fetch)를 그대로 본뜬 스크립트와 유닛입니다. `deploy/linux`에 있고 `install.sh`가 설치합니다. 가격 묶음을 올리는 계정(`stonk-sync`), rclone 로그인, `/etc/stonk-sync/sync.env`를 함께 씁니다. **목록을 받아 검사하고 제자리에 둘 뿐, 분봉은 아직 받지 않습니다** (워커가 받는 것은 [magic-formula-history.md 9의 11단계](magic-formula-history.md#9-구현-단계-작은-pr)이고, 그때도 따로 켜는 설정 뒤에 둡니다).

| 파일 | 하는 일 |
| --- | --- |
| `/usr/local/bin/stonk-bar-request-fetch` | 아래를 한 번 합니다 |
| `stonk-bar-request-fetch.service` | 위 스크립트를 `stonk-sync` 계정으로, 가장 낮은 CPU·디스크 우선순위와 10분 제한으로 돌립니다. 워커의 유닛과 어떤 의존도 없습니다. 워커의 설정(`/etc/stonk`)과 데이터(`/var/lib/stonk-worker`)는 보지 못하고, 쓸 수 있는 곳은 자기 폴더와 `/var/lib/stonk/bar-requests`뿐입니다 |
| `stonk-bar-request-fetch.timer` | 하루 세 번, 장 밖 (16:45, 20:45, 02:45 한국 시간, 5분 안의 무작위 지연). 놓친 실행은 서버가 켜진 뒤 곧 합니다. **기본은 꺼져 있고 `install.sh`는 켜지 않습니다** (원격 이름과 rclone 로그인이 있어도) |
| `/var/lib/stonk/bar-requests/` | 목록 폴더. `stonk-sync`가 주인(0755), 목록은 0644. 워커(`stonk`)는 읽을 수만 있습니다 (아직 읽지 않음) |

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
