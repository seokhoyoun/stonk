# 서버 설치와 운영 (리눅스, systemd)

서버는 GitHub Release를 주기적으로 확인해 새 버전을 스스로 받아 교체한다 (pull 방식, [release.md](release.md)). 이 문서는 새 리눅스 서버(예: Oracle Cloud)에서 처음부터 따라 하는 절차와 평소 쓰는 명령이다.

> **주의: 자동 교체의 뜻.** 기본 설정(`STONK_APPROVAL=none`, 교체 금지 시간 없음)에서는 GitHub에 새 정식 릴리스가 올라오면 서버가 장중이든 아니든 사람 없이 그것을 실계좌 키와 함께 실행한다. 장중 교체가 무엇을 잃는지는 아래 "장중 교체와 교체 금지 시간"에 적었다. GitHub 계정이나 저장소가 탈취되면 공격자의 릴리스도 똑같이 실행된다. 체크섬과 출처 증명은 이것을 막지 못한다 (공격자의 릴리스도 이 저장소의 워크플로가 만든다). 실전 계좌로 돌리기 전에 아래 "자동 교체 대신 승인"을 검토한다. 승인 모드가 막는 것과 못 막는 것도 거기에 적었다.

## 구성

| 경로 | 내용 | 누가 쓰나 |
| --- | --- | --- |
| `/opt/stonk/releases/<tag>/` | 버전별 묶음 (`Stonk.Worker`, `appsettings.json`, `BUILD_INFO`) | stonk-update |
| `/opt/stonk/current` | 지금 쓰는 버전으로 가는 링크 | stonk-update |
| `/etc/stonk/stonk.env` | 비밀값과 서버 설정 (root, 0600) | 사람. systemd가 워커에 넘김. **stonk-update는 읽지 못한다** (유닛에서 막음) |
| `/etc/stonk-updater/updater.conf` | 자동 업데이트 스크립트 설정 (비밀값 없음) | 사람 |
| `/var/lib/stonk/feeds/magic-formula/` | 마법공식 피드 (`latest.json`, `history/`). root:stonk-feed 2775 | 쓰기: `stonk-feed` 그룹 (`stonk-magic-formula` 유닛, 또는 바깥에서 피드를 가져다 놓는 쪽). 워커는 읽기만 |
| `/var/lib/stonk-updater/` | 자동 업데이트 스크립트 상태 (멈춤 표시, 직전 버전, 재시도 금지 목록, 승인) | stonk-update |
| `/var/lib/stonk-worker/` | 워커의 상태 폴더. `market-data/` 아래에 기록한 분봉이 쌓이고 ([market-data.md](market-data.md)), `toss/token.json`에 토스증권 접근 토큰을 둔다 (0600). `stonk:stonk` 0750 | 워커. 폴더는 systemd가 만든다 (유닛의 `StateDirectory=stonk-worker`). 워커가 쓸 수 있는 곳은 여기뿐이다 |
| `stonk-worker.service` | 워커. `stonk` 계정, 보호 옵션, 실패 시 재시작 (10분에 5번까지) | systemd |
| `stonk-update.timer` / `.service` | 15분마다 자동 업데이트 스크립트 한 번 실행 | systemd |
| `stonk-data-sync.timer` / `.service` | 하루 묶음을 rclone으로 구글 드라이브에 올림. `stonk-sync` 계정. 설정하기 전에는 꺼져 있다 ([data-sync.md](data-sync.md)) | systemd |
| `stonk-recipe-fetch.timer` / `.service` | 연구용 PC가 올린 레시피를 rclone으로 받아 워커의 검사를 거쳐 놓음. 매시. `stonk-sync` 계정. 설정하기 전에는 꺼져 있다 ([recipes.md](recipes.md#레시피가-서버로-오는-길)) | systemd |
| `/var/lib/stonk/recipes/` | 레시피 (`current.json`). `stonk-sync` 0755, 레시피는 0644 | 쓰기: `stonk-recipe-fetch`. 워커는 읽기만 |
| `stonk-bar-request-fetch.timer` / `.service` | 연구용 PC가 올린 빠진 분봉 목록을 rclone으로 받아 워커의 검사를 거쳐 놓음. 하루 세 번, 장 밖. `stonk-sync` 계정. **사람이 켜기 전에는 꺼져 있다** (`install.sh`는 켜지 않음, [bar-request-format.md](bar-request-format.md#서버가-받아-놓기-stonk-bar-request-fetch)) | systemd |
| `/var/lib/stonk/bar-requests/` | 빠진 분봉 목록 (`current.json`). `stonk-sync` 0755, 목록은 0644 | 쓰기: `stonk-bar-request-fetch`. 워커는 읽을 수만 있다 (아직 읽지 않음) |
| `/var/lib/stonk/sync-receipts/` | 업로드 영수증 (`uploaded.tsv`, 구글 드라이브에 올라간 것이 확인된 하루 묶음). `stonk-sync` 0755, 영수증은 0644 | 쓰기: `stonk-data-sync`. 워커는 읽기만 하고, 여기 적힌 날만 서버에서 비운다 ([market-data.md](market-data.md#서버에-두는-기간)) |
| `/etc/stonk-sync/sync.env`, `/var/lib/stonk-sync/` | 올리는 곳의 이름(비밀값 없음, root 0600)과 rclone 설정·구글 로그인(`stonk-sync` 0700) | 사람, rclone |

## 처음 설치 (Oracle Cloud, x64와 ARM 공통)

인스턴스 모양은 상관없다. AMD/Intel은 `linux-x64`, Ampere A1(ARM)은 `linux-arm64` 묶음을 자동 업데이트 스크립트가 `uname -m`으로 골라 받는다.

1. 패키지 설치

   ```bash
   # Oracle Linux 9
   sudo dnf install -y git curl tar gzip python3 util-linux tzdata libicu
   # Ubuntu 24.04
   sudo apt-get update && sudo apt-get install -y git curl tar gzip python3 util-linux tzdata libicu74
   ```

   .NET 런타임은 필요 없다 (묶음이 자체 포함). 서버의 시간대는 바꾸지 않아도 된다 (교체 금지 시간을 켜면 그 시각은 `STONK_TIMEZONE`, 기본 `Asia/Seoul`로 따로 계산한다).

2. 저장소의 설치 파일을 받아 설치

   ```bash
   git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
   sudo /tmp/stonk/deploy/linux/install.sh
   ```

   계정 `stonk`, 폴더, 유닛, 빈 `/etc/stonk/stonk.env`(0600)를 만들고 최신 정식 릴리스를 받아 둔다. **아무것도 켜거나 시작하지 않는다.** 정식 릴리스가 아직 없으면(프리릴리스뿐이면) "no release is available"로 끝난다. 그때는 정식 태그를 낸 뒤 `sudo stonk-update check`를 다시 실행한다.

3. 토스증권에서 준비할 것 (사람이 직접, 서버 밖에서)

   - 토스증권 WTS의 설정 > Open API에서 클라이언트를 등록해 `client_id`와 `client_secret`을 받는다.
   - 같은 화면의 **허용 IP 관리**에 **이 서버의 고정 공인 IP**를 등록한다. 등록하지 않은 IP에서의 호출은 모두 403으로 막힌다. 서버의 공인 IP가 재시작할 때마다 바뀌는 구성이면 고정 IP(Oracle Cloud의 예약된 공인 IP)를 먼저 붙인다.
   - 토스증권 앱에서 계좌의 **투자자지시 거래소가 통합(SOR)** 인지 확인한다. 아니면 국내 주식 주문이 거절된다. 조회는 이 설정과 상관없이 된다.

4. 비밀값 넣기 (사람이 직접)

   ```bash
   sudo nano /etc/stonk/stonk.env     # TOSS_CLIENT_ID, TOSS_CLIENT_SECRET
   ```

   | 값 | 뜻 |
   | --- | --- |
   | `TOSS_CLIENT_ID`, `TOSS_CLIENT_SECRET` | 위에서 받은 값. 화면의 복사 버튼으로 복사해 따옴표나 공백 없이 넣는다 |
   | `TOSS_ACCOUNT_SEQ` | 쓸 계좌의 `accountSeq`. **계좌가 하나뿐이면 넣지 않는다** (그 계좌를 쓴다). 계좌가 여럿인데 이 값이 없으면 워커는 잔고 조회와 주문을 모두 거절한다 |
   | `STONK_DRY_RUN` | 틀에 `true`로 들어 있다. **그대로 둔다.** 정확히 `false`일 때만 주문을 보내고, 토스증권에는 모의투자 서버가 없으므로 그 주문은 모두 실제 주문이다 |

   다른 설정(리스크 한도 등)도 이 파일에 `Risk__MaxDailyLoss=100000`처럼 넣는다. `appsettings.Local.json`은 쓰지 않는다 (자동 업데이트 스크립트가 새 버전 폴더에 만들지 않는다). 피드 경로는 틀에 이미 `MALPHITE_FEED_PATH=/var/lib/stonk/feeds/magic-formula/latest.json`으로 들어 있다 (아래 "말파이트 피드").

5. 워커 시작과 확인

   ```bash
   sudo systemctl enable --now stonk-worker
   journalctl -u stonk-worker -n 50 --no-pager
   ```

   `Stonk TradingHostedService started. Version=..., Commit=..., Mode=LIVE, DryRun=True` 줄과 그 바로 뒤의 `DryRun is ON (STONK_DRY_RUN=true): no order is sent to the broker.` 줄이 보여야 한다. `Mode=LIVE`는 모의투자 서버가 없다는 뜻이고, 주문이 켜졌다는 뜻이 아니다. 주문이 나가는지는 `DryRun`이 말한다. 키를 넣었으면 `Recording minute bars under /var/lib/stonk-worker/market-data ...` 줄도 한 번 보인다 (시세 기록, [market-data.md](market-data.md)). 이어서 아래 "토스증권 연결 확인"을 한다.

6. 자동 업데이트 켜기

   ```bash
   sudo systemctl enable --now stonk-update.timer
   systemctl list-timers stonk-update.timer
   ```

## 토스증권 연결 확인

토스증권 연동이 든 릴리스가 서버에 처음 올라간 날 하는 확인이다. **이 저장소의 시험과 개발 PC는 토스증권에 접속하지 않는다** (허용 IP가 아니다). 그래서 아래는 서버에서 처음 돌려 봐야 아는 것들이고, 명령과 로그의 예는 코드에서 옮긴 것이지 서버에서 본 것이 아니다. 아래 명령은 모두 조회만 하고, 토큰·키·계좌 번호·금액을 화면에 내지 않는다.

### 1. 새 릴리스가 올라갔는지, 워커가 도는지

```bash
sudo stonk-update status                         # installed: 줄의 버전, running: 줄의 Mode=LIVE DryRun=True
journalctl -u stonk-update -n 5 --no-pager       # result=switched ... (mode changed from PAPER (VTS); accepted because DryRun=True before and after)
systemctl is-active stonk-worker                 # active
```

`result=rolled-back ... expected Mode=PAPER (VTS)`가 보이면 자동 업데이트 스크립트가 예전 것이다. 아래 "브로커를 바꾸는 릴리스와 재설치의 순서"대로 푼다.

### 2. 시작 로그에서 DryRun이 켜져 있는지

```bash
journalctl -u stonk-worker -n 80 --no-pager | grep -E "TradingHostedService started|DryRun is|KIS_|credentials"
```

| 보이는 줄 | 뜻 |
| --- | --- |
| `... Mode=LIVE, DryRun=True, TradingEnabled=True, Strategy=..., Broker=Toss, ...` | 정상 |
| `DryRun is ON (STONK_DRY_RUN=true): no order is sent to the broker. ...` | 정상. 괄호 안은 무엇이 정했는지다. 환경 파일에 `STONK_DRY_RUN`이 없으면 `Trading:DryRun=true`(묶음의 기본값)로 나온다 |
| `KIS_DRY_RUN is set but no longer read. ... remove KIS_DRY_RUN from the environment file.` | 환경 파일에 예전 설정이 남아 있다. 주문에는 영향이 없다. `KIS_`로 시작하는 줄을 지우면 사라진다 |
| `STONK_DRY_RUN has a value that is neither true nor false. It is treated as true: no orders are sent.` | 값을 잘못 적었다. 주문은 막힌 채다 |
| `Toss credentials are not configured. The trading loop makes no broker call ...` | 환경 파일에 `TOSS_CLIENT_ID`, `TOSS_CLIENT_SECRET`이 없다. 워커는 돌지만 증권사를 부르지 않는다 |
| `DryRun is OFF (...): this program is set to send REAL orders ...` | **주문이 켜져 있다.** 의도한 것이 아니면 `STONK_DRY_RUN=true`로 고치고 재시작한다 |

### 3. 토스증권이 답하는지 (`broker check`)

워커와 같은 계정, 같은 환경 파일로 조회 몇 가지를 해 본다. 워커가 받아 둔 접근 토큰을 함께 쓰므로 워커의 토큰을 끊지 않는다.

```bash
sudo systemd-run --pty --wait --collect --uid=stonk --gid=stonk \
  -p EnvironmentFile=/etc/stonk/stonk.env \
  --working-directory=/opt/stonk/current \
  /opt/stonk/current/Stonk.Worker broker check
```

모두 되면 이렇게 보인다 (값은 예다).

```text
브로커: Toss (모드 LIVE: 실전 계좌용 API. 모의투자 서버는 없습니다)
주문 미전송(DryRun): 켜짐 (STONK_DRY_RUN=true). 주문을 보내지 않습니다.
이 명령은 조회만 합니다. 주문을 내거나 고치거나 취소하지 않습니다.

[ 확인 ] 키: 설정되어 있음 (값은 표시하지 않습니다)
[ 확인 ] 토큰: 워커가 받아 둔 것을 함께 씀, 만료까지 1310분, 공유 됨
[ 확인 ] 장 운영 정보: 오늘(2026-12-18)은 거래일, 정규장 09:00~15:30
[ 확인 ] 현재가 조회: 3종목을 물어 3종목의 가격을 받음 (005930, 000660, 035420)
[ 확인 ] 1분봉 조회: 005930: 가장 최근에 끝난 정규장 봉 3개, 마지막 봉은 2026-12-18 10:04 시작 (토스증권이 10:05로 찍은 봉), 거래량 15200
[ 확인 ] 계좌와 잔고 조회: 응답 받음, 국내 보유 종목 0개 (계좌 번호와 금액은 표시하지 않습니다)
[ 확인 ] 매매 수수료율 조회: 국내 주식 수수료율 0.00015 (= 0.015%). 검증 도구의 --commission-rate 에 이 값을 넣으십시오

확인하지 않은 것: 주문. ...
결과: 조회는 모두 됩니다.
```

안 될 때 보이는 것과 할 일:

| 보이는 것 | 뜻 | 할 일 |
| --- | --- | --- |
| `[실패] 키: TOSS_CLIENT_ID, TOSS_CLIENT_SECRET 가 설정되어 있지 않습니다` | 환경 파일에 값이 없거나, 명령에 환경 파일을 넘기지 않았다 | 위 명령 그대로(`-p EnvironmentFile=...`) 돌렸는지, 환경 파일에 값이 있는지 본다 |
| `[실패] 토큰: HTTP 401 invalid_client` | 키가 틀렸다 | WTS의 복사 버튼으로 다시 복사해 넣는다. 앞뒤 공백, 줄바꿈, 따옴표가 섞이지 않게 한다 |
| `[실패] 토큰: HTTP 403 access_denied` (설명: `IP address not allowed`) | 이 서버의 IP가 허용 IP 목록에 없다 | WTS의 허용 IP 관리에 서버의 고정 공인 IP를 등록한다. 서버가 밖에서 어떤 IP로 보이는지는 클라우드 콘솔의 인스턴스 정보에서 확인한다 |
| `[실패] ...: HTTP 403 ip-not-allowed` | 토큰은 있는데 호출한 IP가 목록에 없다 (토큰을 받은 뒤 서버의 IP가 바뀜) | 위와 같다 |
| `[실패] 토큰 공유: 접근 토큰을 워커와 나눠 쓸 수 없습니다` | 상태 폴더 `/var/lib/stonk-worker`가 없거나 명령을 워커의 계정으로 돌리지 않았다 | 아래 "이미 설치한 서버"의 재설치를 하고, 위 명령 그대로(`--uid=stonk`) 돌린다 |
| `HTTP 401 token-contention` 또는 `token-revoked`가 되풀이됨 | 같은 키로 토큰을 받는 다른 프로그램이 있다 (다른 PC의 시험, 손으로 돌린 curl) | 그것을 멈춘다. 토스증권은 키 하나에 유효한 토큰이 하나뿐이다 |
| `[실패] 계좌와 잔고 조회: The Toss client has 2 accounts and none is chosen. Set TOSS_ACCOUNT_SEQ ...` | 계좌가 여럿인데 고르지 않았다 | 환경 파일에 `TOSS_ACCOUNT_SEQ`를 넣는다. 이 명령은 계좌 번호와 `accountSeq`를 화면에 내지 않으므로, 값은 토스증권 쪽에서 확인해야 한다 |
| `[실패] 계좌와 잔고 조회: HTTP 404 account-not-found` | `TOSS_ACCOUNT_SEQ`가 가리키는 계좌가 없다 | 값을 지우거나 바로잡는다 |
| `HTTP 429 rate-limit-exceeded` | 호출 한도를 넘었다 | 잠시 뒤 다시 한다. 되풀이되면 같은 키를 쓰는 다른 프로그램이 있는지 본다 |

**통합(SOR) 계좌인지는 이 명령으로 알 수 없다.** 그 설정이 틀리면 주문만 `422 investor-exchange-not-integrated`로 거절되는데, DryRun에서는 주문을 보내지 않으므로 드러나지 않는다. 토스증권 앱에서 직접 확인한다.

### 4. 워커의 로그에 인증 오류가 없는지

```bash
journalctl -u stonk-worker --since today --no-pager | grep -E "Toss .* failed|token|Exchange calendar|rate limit"
```

| 보이는 줄 | 뜻 |
| --- | --- |
| `Issued a new Toss access token (valid for 1440 minutes). ...` | 워커가 토큰을 받았다. 하루에 한 번쯤 보인다 |
| `Using the Toss access token another process on this server issued ...` | 다른 프로세스(예: `broker check`)가 받은 토큰을 함께 쓴다. 정상 |
| `Exchange calendar for 2026-12-18: trading day, regular session 09:00-15:30.` | 장 시간에 들어서 한 번. 정상 |
| `Exchange calendar for ...: no regular session (holiday).` | 휴장일. 그날은 매매하지 않는다 |
| `Could not read the exchange calendar for ...: Toss ... failed: HTTP ... Until it is known the day counts as closed: no trading.` | 장 운영 정보를 받지 못했다. 그동안 매매하지 않고 1분 뒤 다시 묻는다 (계속 실패하면 간격을 15분까지 늘린다). `HTTP` 뒤의 코드가 위 표의 것과 같다 |
| `Balance query failed, so this minute's bars are not taken yet ...` | 잔고 조회가 실패했다. 그 분은 다시 시도한다. 계좌 설정 문제면 매분 되풀이된다 |
| `Fetching minute bars failed (N in a row): Toss candle query failed: HTTP ...` | 장 밖의 분봉 받기가 실패했다. 물러났다가 다시 한다 |
| `The Toss access token is NOT shared with other processes on this server ...` | 상태 폴더가 없다. 재설치가 필요하다 |

워커는 장 시간에만 장 운영 정보와 잔고와 분봉을 묻는다. 장 밖에 올린 릴리스라면 처음 보이는 것은 과거 분봉 받기의 토큰 발급과 `Backfill of past minute bars: ...` 줄이다.

### 5. DryRun에서 실제 주문이 나가지 않았는지

```bash
journalctl -u stonk-worker --since today --no-pager | grep -c "Sending an order to Toss"     # 0 이어야 한다
journalctl -u stonk-worker --since today --no-pager | grep -E "DRY-RUN|ORDER|refused the order"
```

- `Sending an order to Toss`는 주문 요청을 실제로 보내기 직전에만 남는 줄이다. DryRun에서는 하나도 없어야 한다.
- 규칙이 신호를 내면 `[DRY-RUN] Order not sent to the broker: Symbol=..., Side=..., ...` 줄이 남는다. 레시피를 놓지 않았으면 규칙(`RecipeStrategy`)이 신호를 내지 않으므로 이 줄도 없다 ([recipes.md](recipes.md#서버에서-레시피-쓰기-설정)).
- 토스증권 앱의 주문 내역에 새 주문이 없는지도 본다.

### 6. 첫 장중에 볼 것

분봉이 제때 오는지, 호출 한도에 걸리지 않는지는 [market-data.md의 "서버에서 처음 돌릴 때 볼 것"](market-data.md#서버에서-처음-돌릴-때-볼-것)에 있다. 장이 끝난 뒤 남는 `Bar timing ...` 한 줄과 16:10 뒤의 `Stored the day's final minute bars ...` 줄을 본다.

## 레시피

매매 규칙은 서버의 레시피 파일이 정한다. 놓는 곳, 환경 파일의 `Recipes__FilePath`, 확인 명령(`Stonk.Worker recipe check`)은 [recipes.md의 "서버에서 레시피 쓰기"](recipes.md#서버에서-레시피-쓰기-설정)에 있다. 레시피는 DryRun이 켜져 있을 때만 쓴다. 레시피를 놓지 않으면 워커는 지금처럼 매매하지 않는다. 연구용 PC가 올린 레시피를 받아 놓는 유닛(`stonk-recipe-fetch`)과 그 설정은 [recipes.md의 "레시피가 서버로 오는 길"](recipes.md#레시피가-서버로-오는-길)에 있다.

## 말파이트 피드

**피드는 서버가 스스로 만들 수 있다** ([magic-formula.md](magic-formula.md), 이슈 #28): `stonk-magic-formula.timer`를 켜면 평일 16:00에 세 곳에서 숫자를 모아 순위를 매기고 이 경로에 쓴다. 기본은 꺼져 있다. 켜기 전에는 (그리고 그 대신) 뮤즈가 서버의 피드 경로로 보낸다 (소유자 결정, 2026-12-17). 보내는 쪽은 이 저장소 밖이다. **두 쪽을 함께 켜지 않는다**: 같은 파일을 번갈아 덮게 된다. 피드를 쓰는 쪽이 지킬 조건은 다음과 같다.

| 조건 | 값 |
| --- | --- |
| 경로 | `/var/lib/stonk/feeds/magic-formula/latest.json` (`stonk.env`의 `MALPHITE_FEED_PATH`) |
| 형식 | UTF-8 JSON, [malphite-feed-spec.md](malphite-feed-spec.md)의 `v1.x`. 형식이 틀리면 워커는 그 파일을 쓰지 않고 폴백 종목으로 돌아간다 |
| 쓰는 계정 | `stonk-feed` 그룹의 계정 (`sudo usermod -aG stonk-feed <계정>`). 폴더는 `root:stonk-feed` 2775다 |
| 쓰는 법 | 같은 폴더에 임시 이름(예: `latest.json.tmp.<pid>`)으로 다 쓴 뒤 `mv`로 `latest.json`에 덮는다. 워커가 반쯤 쓴 파일을 읽지 않게 하려는 것이다 |
| 파일 권한 | 워커 계정(`stonk`, 그룹 밖)이 읽을 수 있게 다른 사용자 읽기를 둔다 (umask 022, 곧 0644) |
| 얼마나 자주 | 워커는 파일이 바뀌면 다시 읽는다. `asOfDate`가 5일보다 오래되면 경고만 한다 |

- **피드가 서버에 있어야 감시 종목 전체를 보고, 그 전체의 시세가 기록된다.** 없으면 워커는 폴백 종목(`Worker:WatchSymbols`, 기본 `005930` 한 종목)만 보고 그 한 종목의 시세만 기록한다 ([market-data.md](market-data.md)).
- 묶음의 `appsettings.json`에 든 기본 경로(`/home/hatch/shared/...`)는 다른 PC의 경로다. 서버에서는 `stonk.env`의 `MALPHITE_FEED_PATH=/var/lib/stonk/feeds/magic-formula/latest.json`이 그것을 덮는다.
- 폴더 권한: `/var/lib/stonk/feeds/magic-formula`는 `root:stonk-feed`, 2775다.
  - 피드를 가져다 놓을 계정을 `stonk-feed` 그룹에 넣으면 쓸 수 있다(`usermod -aG stonk-feed <계정>`).
  - 워커 계정 `stonk`은 그 그룹이 아니라 읽기만 한다. 워커 유닛도 파일 시스템 전체를 읽기 전용으로 본다. 피드는 비밀이 아니고, 워커가 자기 입력을 바꿀 수 없게 하려는 것이다.
  - 새 파일은 읽기 가능하게 둔다(umask 022). 같은 폴더에 임시 이름으로 쓴 뒤 `mv`로 바꾸면 워커가 반쯤 쓴 파일을 읽지 않는다.
- 피드 파일이 없거나 형식이 틀리면 워커는 죽지 않는다. 경고를 남기고(`feed file not found ... Falling back to Worker:WatchSymbols`) 감시 종목을 `Worker:WatchSymbols`(기본 `005930` 한 종목)로 돌린다. 파일이 생기거나 바뀌면 다시 읽는다. `asOfDate`가 5일(`MalphiteFeed:MaxStaleDays`)보다 오래되면 경고한다.
- 감시 종목을 바꾸려면 `stonk.env`에 `Worker__WatchSymbols__0=005930`, `Worker__WatchSymbols__1=...`처럼 넣는다.
- 피드가 서버에 처음 놓였는지는 워커 로그의 `Loaded Malphite Magic Formula watch universe: AsOfDate=..., SelectedCount=...` 줄로 확인한다.

## 자동 업데이트 스크립트가 하는 일 (15분마다)

1. 멈춤 표시가 있으면 아무것도 하지 않는다.
2. 최신 **정식** 릴리스를 확인한다 (프리릴리스는 `STONK_ALLOW_PRERELEASE=true`일 때만).
3. 판단:
   - 지금 버전과 같으면 아무것도 하지 않는다.
   - 낮으면 내리지 않는다.
   - 전에 되돌린 버전이면 다시 시도하지 않는다.
4. 묶음을 받아 확인하고 새 폴더에 푼다(받아 두기). 이 단계에서는 새 실행 파일을 **실행하지 않는다**. 하나라도 어긋나면 지금 버전을 그대로 둔다.
   - SHA-256 체크섬.
   - 출처 증명: `gh`가 있고 로그인되어 있을 때. `STONK_ATTESTATION=required`면 필수다.
   - 묶음 구조: 최상위 폴더 하나와 파일 3개만 있어야 한다.
   - `BUILD_INFO`가 태그, 대상과 맞아야 한다.
5. 승인이 필요한 설정이면(`STONK_APPROVAL`), 받아 둔 묶음의 SHA-256에 대한 승인을 기다린다.
6. 교체 금지 시간: **기본은 없다.** 장중이든 아니든 바로 다음 단계로 간다. 운영자가 `STONK_BLACKOUT_DAYS`를 정했을 때만, 그 요일의 `STONK_BLACKOUT_START`~`STONK_BLACKOUT_END`(기본 08:30~15:40, `STONK_TIMEZONE`)에는 받아 두기만 하고 그 시간이 끝난 뒤 실행에서 교체한다. 휴장일은 모른다.
7. 승인(설정한 경우)과 교체 금지 시간(설정한 경우)을 통과한 뒤에야 새 실행 파일의 `--version`을 처음 실행해 릴리스와 같은지 본다. 교체 금지 시간이 없으면 이 실행도 장중에 일어날 수 있다. 승인 전에는 실행하지 않는다는 규칙과 아래 샌드박스는 그대로다.
   - 이 실행은 워커 계정이 아니라 `systemd-run`으로 만든 일회용 샌드박스에서 돈다: 매번 새로 생기는 권한 없는 계정(DynamicUser), 네트워크 없음, 다른 사용자의 프로세스는 보이지도 않음, 읽기 전용 시스템.
   - 그래서 이 검사 중에는 워커의 환경변수(키)를 읽거나 워커에 신호를 보낼 수 없다. CI의 진짜 systemd 시험에서 확인했다.
   - 출력은 로그에 남기지 않는다. 다르면 받지 않고 "다시 시도하지 않음"으로 표시한다.
8. 교체:
   - `current` 링크를 원자적으로 바꾸고 워커를 재시작한다.
   - 재시작 뒤 시작 로그의 버전과 커밋이 새 버전인지, **DryRun이 교체 전과 같은지**, 20초 동안 살아 있는지 본다. 릴리스가 주문을 켜거나 끄는 일은 없어야 한다.
   - **Mode가 교체 전과 다르면, 교체 전과 후 모두 `DryRun=True`일 때만 받아들인다.** 주문이 나가지 않는 상태에서의 전환이기 때문이다 (예: 브로커가 바뀌어 시작 로그가 `Mode=PAPER (VTS)`에서 `Mode=LIVE`로 바뀌는 릴리스). 주문이 켜져 있을 때(`DryRun=False`)나 DryRun 값이 정확히 `True`가 아닐 때 Mode가 바뀌면 받아들이지 않는다. 받아들인 경우 결과 줄에 `mode changed from ...; accepted because DryRun=True before and after`가 남는다.
   - 하나라도 아니면 직전 버전으로 되돌리고 그 버전을 "다시 시도하지 않음"으로 표시한다.
   - 되돌린 버전도 확인에 실패하면 자동 업데이트를 멈춤 상태로 두고 사람을 기다린다.
   - 자동 되돌리기 전에는 워커의 재시작 횟수 제한을 풀어 둔다 (새 버전이 재시작을 반복해 제한에 걸려도 되돌리기는 시작되게).
9. 워커가 꺼져 있으면 링크만 바꾸고 시작하지 않는다.
10. 직전 몇 개 버전만 남기고 정리한다 (`STONK_KEEP_RELEASES`, 기본 3). 지금 버전과 직전 버전은 지우지 않는다.

매 실행은 journal에 `result=` 한 줄로 남는다.

| result | 뜻 |
| --- | --- |
| `noop` | 할 일 없음 (이유가 `reason=`에) |
| `installed` | 첫 설치 |
| `staged` | 받아 두었으나 교체하지 않음 (승인 대기, 교체 금지 시간 등) |
| `switched` | 교체함 |
| `refused` | 확인 실패로 받지 않음 |
| `rolled-back` | 교체 뒤 확인 실패로 되돌림 |
| `error` | 사람이 볼 것 |

## 평소 쓰는 명령

```bash
sudo stonk-update status                  # 설치·직전·대기 버전, 멈춤, 교체 금지 시간(설정과 지금 그 안인지), 실행 중인 Mode/DryRun
sudo stonk-update check                   # 지금 바로 확인 (타이머와 같은 일)
journalctl -u stonk-update -n 30 --no-pager   # 자동 업데이트 스크립트 기록
journalctl -u stonk-worker -f             # 워커 로그
sudo /opt/stonk/current/Stonk.Worker market-data status   # 기록된 시세: 날 수, 종목 수, 용량 (파일만 읽는다)
sudo /opt/stonk/current/Stonk.Worker market-data export --from 2026-12-01 --to 2026-12-17 --out /tmp/stonk-bars.tar.gz   # 시세를 묶음 파일 하나로 (market-data.md)
sudo stonk-update pause "사유"            # 자동 업데이트 멈춤 (타이머가 돌아도 아무것도 안 함)
sudo stonk-update resume                  # 다시 허용
sudo stonk-update rollback                # 직전 버전으로 되돌리기 (지금 버전은 재시도 금지로 표시)
sudo stonk-update forget-bad v1.2.3       # 재시도 금지 해제
sudo stonk-update approve v1.2.3 <sha256> # 승인 (STONK_APPROVAL이 live나 always일 때, 받아 둔 묶음의 SHA-256에 묶임)
sudo stonk-update check --i-accept-replacing-during-market-hours   # 교체 금지 시간 안에서 강제 교체 (교체 금지 시간을 켰을 때만 뜻이 있다)
```

## 장중 교체와 교체 금지 시간

- **기본은 장중에도 교체한다** (소유자 결정). 새 정식 릴리스를 찾으면 다음 확인(15분마다) 때 교체한다.
- 교체는 매매 프로그램(워커)의 재시작이다. `systemctl restart`로 멈추고 새 버전으로 다시 띄운다.
- 지금의 매매 프로그램은 재시작하면 다음을 잊는다.
  - 중복 주문 방지 기록: 리스크 가드가 종목·방향별 마지막 주문 시각을 메모리에만 둔다(`RiskGuard`). 재시작하면 비어 있으므로, 재시작 직전에 낸 주문과 같은 종목·방향의 주문을 `Risk:DuplicateOrderCooldown`(기본 10초) 안에 다시 낼 수 있다.
  - 낸 주문: 신호와 주문은 로그(`LoggingTradeJournal`)에만 남고, 재시작 뒤 다시 읽지 않는다. 매매 프로그램은 자기가 낸 주문 목록을 따로 들고 있지 않는다. 다만 주문에는 신호의 분·종목·방향으로 만든 식별값이 붙으므로, 재시작한 프로그램이 같은 봉에서 같은 주문을 또 내도 증권사가 새 주문을 만들지 않는다 (10분 안, 같은 내용일 때).
  - 그날 주문 경로를 닫아 둔 것: 주문의 결과를 끝내 알 수 없어 그날 주문을 멈춘 상태도 메모리에만 있다. 재시작하면 풀린다. 그 오류(`ORDER OUTCOME UNKNOWN`)를 봤다면 계좌의 미체결 주문을 확인하기 전에 재시작하지 않는다.
  - 연결된 전략(`RecipeStrategy`)은 DryRun이 꺼져 있으면 레시피를 쓰지 않고 신호를 내지 않으므로 지금은 주문이 나가지 않는다. 실제 주문에 레시피를 쓰게 되면 위의 것이 그대로 문제가 된다.
- **실전에서 교체 금지를 켜는 법과 승인.** `/etc/stonk-updater/updater.conf`에서 `STONK_BLACKOUT_DAYS=1,2,3,4,5`의 주석을 풀면 평일 08:30~15:40(한국 시간)에는 받아 두기만 하고 장이 끝난 뒤 교체한다. 시각은 `STONK_BLACKOUT_START`, `STONK_BLACKOUT_END`로 바꾼다. 빈 `STONK_BLACKOUT_DAYS=`는 줄이 없는 것과 같다 (교체 금지 없음). 주문이 켜진 상태에서 사람이 직접 교체를 허락하려면 `STONK_APPROVAL=live`를 함께 둔다: 워커가 `DryRun=True`로 돌 때(주문이 나가지 않을 때)는 자동으로 교체하고, 주문이 켜져 있거나(`DryRun=False`) 시작 로그를 읽을 수 없을 때는 받아 두기만 하고 `stonk-update approve`를 기다린다 (아래 "자동 교체 대신 승인"). 설정 파일은 실행할 때마다 읽으므로 재시작은 필요 없다. `sudo stonk-update status`의 `blackout:` 줄로 확인한다.

## 이미 설치한 서버

자동 업데이트 스크립트(`/usr/local/bin/stonk-update`)와 systemd 유닛은 릴리스 묶음에 들어 있지 않다. 릴리스를 받아 교체해도 이 스크립트와 유닛은 바뀌지 않고, 저장소의 `deploy/linux/install.sh`가 설치할 때만 바뀐다.

**재설치 한 번으로 반영되는 것은 넷이다.**

| 바뀐 것 | 어디에 있나 | 재설치하지 않으면 |
| --- | --- | --- |
| 자동 업데이트의 새 기본값 (교체 금지 시간 없음) | `/usr/local/bin/stonk-update` | 예전 스크립트가 평일 08:30~15:40에는 받아 두기만 한다 |
| Mode가 바뀌는 교체를 받아들이는 규칙 (전후 모두 `DryRun=True`일 때만), `STONK_APPROVAL=live`의 새 뜻 | `/usr/local/bin/stonk-update` | **브로커를 바꾸는 릴리스가 서버에 올라가지 못한다.** 아래 "브로커를 바꾸는 릴리스와 재설치의 순서" |
| 워커의 상태 폴더 (`StateDirectory=stonk-worker`) | `stonk-worker.service` | 워커가 쓸 수 있는 폴더가 없어 시세가 쌓이지 않고, 토스증권 접근 토큰을 다른 프로세스와 나눠 쓰지 못한다 (`broker check`와 `market-data fetch`가 돌지 않는다). 워커는 경고를 남기고 그대로 돈다 ([market-data.md](market-data.md#서버에서-한-번-해야-하는-일)) |
| 업로드 영수증 (영수증 폴더, 새 `stonk-data-sync`, 유닛의 `ReadWritePaths`, 2시간마다의 타이머) | `/usr/local/bin/stonk-data-sync`, `stonk-data-sync.service`/`.timer`, `/var/lib/stonk/sync-receipts` | 하루 묶음은 그대로 올라가지만 영수증이 없어 **워커가 어떤 날도 서버에서 비우지 않는다.** 분봉이 용량 한도에 닿으면 과거 분봉 받기가 멈추고 하루에 한 번 경고가 남는다. 매매에는 영향이 없다 ([data-sync.md](data-sync.md#서버-올리는-쪽-stonk-data-sync)) |

절차 (장 밖 시간에 하는 것이 좋다):

```bash
git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
sudo systemctl restart stonk-worker        # 유닛이 바뀐 것은 재시작해야 반영된다
```

확인:

```bash
systemctl cat stonk-worker | grep StateDirectory          # StateDirectory=stonk-worker
sudo ls -ld /var/lib/stonk-worker                         # drwxr-x--- ... stonk stonk
journalctl -u stonk-worker -n 50 --no-pager | grep -i "minute bars"   # Recording minute bars under /var/lib/stonk-worker/market-data ...
sudo stonk-update status                                  # blackout: 줄
```

- `install.sh`는 스크립트와 유닛을 덮어쓰고 `daemon-reload`를 하지만 `stonk.env`, `updater.conf`, 설치된 버전은 건드리지 않고, 아무것도 재시작하지 않는다. 그래서 워커의 재시작은 위처럼 따로 한다. 재시작은 교체와 마찬가지로 매매 프로그램이 메모리에 둔 것을 잊게 한다 (아래 "장중 교체와 교체 금지 시간").
- `--no-fetch`를 빼면 끝에 `stonk-update check`를 한 번 돌리므로, 새 릴리스가 있으면 그 자리에서 교체(재시작)한다.
- 재설치와 새 릴리스의 순서는 상관없다. 시세 기록이 든 릴리스가 먼저 올라가면 워커는 `Market data is NOT being recorded: the parent folder of '/var/lib/stonk-worker/market-data' does not exist. ...` 경고를 한 번 남기고 돌다가, 재설치와 재시작 뒤부터 기록한다. 재설치가 먼저면 폴더만 생기고, 새 릴리스가 올라온 뒤부터 기록한다.
- `/var/lib/stonk`과 피드 폴더의 소유자와 권한은 바뀌지 않는다. 시세 기록 폴더는 그것과 다른 `/var/lib/stonk-worker`다.

### 환경 파일을 토스증권 설정으로 바꾸기

`install.sh`는 이미 있는 `/etc/stonk/stonk.env`를 건드리지 않는다. 한국투자증권 설정으로 만든 환경 파일은 사람이 고쳐야 한다. **고치기 전에도 워커는 정상으로 뜬다**: 예전 `KIS_*` 줄은 읽지 않고, 토스증권 키가 없으므로 증권사를 부르지 않고, 주문은 막힌 채다 (`KIS_DRY_RUN=false`가 남아 있어도 그렇다).

```bash
sudo nano /etc/stonk/stonk.env
```

| 할 일 | 줄 |
| --- | --- |
| 지운다 | `KIS_IS_PAPER`, `KIS_DRY_RUN`, `KIS_APP_KEY`, `KIS_APP_SECRET`, `KIS_ACCOUNT_NO`, `KIS_ACCOUNT_PRODUCT_CODE` |
| 넣는다 | `STONK_DRY_RUN=true`, `TOSS_CLIENT_ID=...`, `TOSS_CLIENT_SECRET=...` (계좌가 여럿이면 `TOSS_ACCOUNT_SEQ=...`도) |
| 그대로 둔다 | `MALPHITE_FEED_PATH`와 나머지 |

```bash
sudo systemctl restart stonk-worker        # 환경 파일은 재시작해야 반영된다
```

그다음 위 "토스증권 연결 확인"을 한다. 새 틀은 저장소의 `deploy/linux/stonk.env.template`에 있다.

### 브로커를 바꾸는 릴리스와 재설치의 순서

브로커를 한국투자증권에서 토스증권으로 바꾸는 릴리스부터는 워커의 시작 로그가 `Mode=PAPER (VTS)`가 아니라 `Mode=LIVE`로 찍힌다 (토스증권에는 모의투자 서버가 없다. 주문이 나가지 않게 하는 것은 `DryRun=True`다). **이 릴리스보다 먼저 서버에 새 자동 업데이트 스크립트가 깔려 있어야 한다.** 곧, 위의 재설치를 먼저 하고 그다음에 릴리스를 낸다.

| 순서 | 일어나는 일 |
| --- | --- |
| 재설치가 먼저 (맞는 순서) | 새 스크립트가 릴리스를 받아 교체한다. 전후 모두 `DryRun=True`이므로 Mode가 바뀐 것을 받아들이고, 결과 줄에 `result=switched ... Mode=LIVE DryRun=True (mode changed from PAPER (VTS); accepted because DryRun=True before and after)`가 남는다 |
| 릴리스가 먼저 (어긋난 순서) | 예전 스크립트가 교체한 뒤 Mode가 달라졌다고 보고 **자동으로 직전 버전으로 되돌리고, 그 버전을 "다시 시도하지 않음"으로 표시한다.** 결과 줄은 `result=rolled-back ... reason="service reports Mode=LIVE DryRun=True, expected Mode=PAPER (VTS) DryRun=True"`다. 워커는 직전 버전으로 계속 돌고 주문 설정은 바뀌지 않는다 |

어긋난 순서로 되돌려졌을 때 푸는 법:

```bash
# 1. 새 스크립트와 유닛을 설치한다 (위의 절차)
git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
# 2. 되돌려진 버전의 "다시 시도하지 않음" 표시를 푼다 (v1.2.3 자리에 그 버전)
sudo stonk-update status                  # "do not retry:" 줄에서 되돌려진 버전을 확인
sudo stonk-update forget-bad v1.2.3
# 3. 다시 확인시킨다 (타이머를 기다려도 된다)
sudo stonk-update check
```

`DryRun`이 `False`인 서버(주문이 켜진 서버)에서는 새 스크립트도 Mode가 바뀌는 교체를 받아들이지 않는다. 그런 서버에서 브로커를 바꾸려면 먼저 `DryRun`을 켜고 워커를 재시작한 뒤에 교체한다.
- 기존 `updater.conf`는 그대로 남는다. 처음 설치한 틀 그대로(교체 금지 줄이 주석)라면 새 스크립트에서는 교체 금지가 없다. 틀의 주석 설명만 예전 것으로 남는다.
- 다시 설치하지 않고 예전 스크립트에서 설정만으로 교체 금지를 끄려면 `updater.conf`에 `STONK_BLACKOUT_START=00:00`과 `STONK_BLACKOUT_END=00:00`을 넣는다 (시작과 끝이 같으면 금지 시간이 비어 있다). 예전 스크립트에서는 `STONK_BLACKOUT_DAYS=`처럼 비워 두면 기본값(평일)으로 돌아가므로 쓰지 않는다. 이 두 줄은 새 스크립트에서도 같은 뜻(교체 금지 없음)이다.

## 되돌리는 법

- 보통: `sudo stonk-update rollback`. 직전 버전으로 링크를 바꾸고 재시작한 뒤 Mode와 DryRun을 교체 때와 같은 규칙으로 확인한다 (DryRun은 같아야 하고, Mode가 다른 것은 전후 모두 `DryRun=True`일 때만 통과). 장중에도 동작한다 (교체 금지 시간을 켰고 그 안이면 경고만 남긴다).
- 직전 버전이 없을 때: 원하는 버전을 고른다.
  1. `ls /opt/stonk/releases`로 남아 있는 버전을 본다.
  2. 링크를 바꾼다: `sudo ln -sfn releases/v1.2.3 /opt/stonk/current.new && sudo mv -Tf /opt/stonk/current.new /opt/stonk/current`
  3. `sudo systemctl restart stonk-worker`로 재시작한다.
  4. 이 경우는 `sudo stonk-update pause "수동 고정"`으로 자동 업데이트도 멈춘다.

## 자동 교체 대신 승인

`/etc/stonk-updater/updater.conf`에서 고른다.

- `STONK_APPROVAL=live`: 여기서 live는 "주문이 켜져 있음"을 뜻한다. 워커의 시작 로그가 정확히 `DryRun=True`일 때(주문이 나가지 않을 때)는 Mode가 무엇이든 자동으로 교체한다. `DryRun=False`이거나, 다른 값이거나, 시작 로그를 읽을 수 없을 때는 받아 두기만 하고 승인을 기다린다. (예전에는 Mode가 `PAPER (VTS)`인지로 갈랐다. 모의투자 서버가 없는 브로커에서는 Mode가 언제나 `LIVE`라, 주문이 실제로 나가는지를 말해 주는 DryRun으로 기준을 바꿨다.)
- `STONK_APPROVAL=always`: 항상 승인을 기다린다.

승인하는 법:
1. `sudo stonk-update status`(또는 자동 업데이트 스크립트 로그의 `staged=... sha256=...`)에서 받아 둔 묶음의 SHA-256을 본다.
2. GitHub 릴리스 페이지의 `SHA256SUMS`와 대조한다.
3. 같으면 `sudo stonk-update approve v1.2.3 <sha256>`으로 승인한다. SHA-256을 생략하면 지금 받아 둔 것을 그대로 승인한다.

승인은 태그 이름이 아니라 **그 SHA-256에** 묶인다. 같은 태그의 자산이 바뀌어 다시 받으면 승인이 풀리고, 다시 승인해야 한다.

승인 모드가 막는 것:
- 사람이 승인하기 전에는 새 실행 파일이 서버에서 한 번도 실행되지 않는다. 교체 금지 시간에 받아 두는 동안에도 실행되지 않는다.
- 승인한 뒤의 `--version` 검사도 워커와 다른 일회용 계정, 네트워크 없는 샌드박스에서 돈다.

승인 모드가 못 막는 것:
- 승인한 릴리스는 결국 워커로서 실계좌 키와 함께 실행된다. 사람이 승인 전에 무엇을 확인하느냐(누가 언제 왜 낸 릴리스인지, 커밋과 변경 내용)가 유일한 관문이다.
- 서버의 root 권한, `/etc/stonk/stonk.env` 자체의 유출, GitHub 밖에서의 공격.
- `STONK_ATTESTATION=required`: 이 저장소의 릴리스 워크플로가 만든 파일인지 `gh attestation verify`로 확인해야만 받는다. 서버에 `gh`를 설치하고 root로 `gh auth login`을 해야 한다 (읽기 권한만 있는 토큰이면 충분하다).

## 문제가 생겼을 때

- **`result=error ... updates paused`**: 자동 되돌리기마저 확인에 실패했다. 다음 순서로 본다.
  1. `journalctl -u stonk-worker -n 100`으로 워커 로그를 본다.
  2. 원인을 고친다.
  3. `sudo stonk-update resume`으로 자동 업데이트를 다시 허용한다.
- **워커가 `failed`로 멈춤**: 10분 안에 5번 넘게 재시작했다. 원인을 고친 뒤 `sudo systemctl reset-failed stonk-worker && sudo systemctl start stonk-worker`.
- **`staged ... cannot read the running mode`**: 워커의 시작 로그 줄이 journal에 없다. journal이 오래되어 지워진 경우 등이다. 워커를 장 밖 시간에 한 번 재시작하면 다음 실행에서 교체한다.
- **`refused`**: 이유가 `reason=`에 있다 (체크섬, 묶음 구조, `--version` 불일치, 다운로드 실패). 지금 버전은 그대로 돈다.
- **SELinux(Oracle Linux 기본 enforcing)**: 워커나 자동 업데이트 스크립트가 권한 오류로 실패하면 `sudo ausearch -m avc -ts recent`로 거부 기록을 본다.

## 진짜 서버에서 처음 확인할 것

CI에서 확인한 범위는 다음과 같다.
- 가짜 systemctl로 자동 업데이트 스크립트의 모든 경우를 돌렸다. 시험은 정해 둔 가짜 시각(`STONK_NOW`)으로 돌아 실행 시각과 상관없이 결과가 같다. 교체 금지 시간이 꺼진 경우(기본)와 켜진 경우를 따로 시험한다.
- Mode가 바뀌는 교체: 전후 모두 `DryRun=True`면 받아들이고 되돌리지 않는 것, `DryRun=False`끼리면 되돌리는 것, DryRun이 어느 쪽으로든 바뀌면 되돌리는 것, `STONK_APPROVAL=live`가 DryRun으로 갈리는 것(주문이 켜져 있거나 시작 로그를 읽을 수 없으면 승인 전에 새 실행 파일을 실행하지 않음)을 시험한다. 진짜 systemd 시험에서도 Mode가 바뀌는 릴리스 하나를 교체해 본다.
- 진짜 systemd(우분투 러너)에서 설치, 업데이트, 자동 되돌리기를 가짜 워커로 돌렸다.
- 실제 .NET 실행 파일의 `--version`을 워커 유닛의 보호 옵션 아래와, 자동 업데이트 스크립트의 검사용 샌드박스 아래에서 돌렸다.
- 가짜 워커가 `stonk.env`의 `MALPHITE_FEED_PATH`로 `/var/lib/stonk/feeds/...`의 피드를 읽고, 그 폴더에 쓰지 못하고, `/home`을 보지 못하는 것을 확인했다. `stonk-feed` 그룹의 계정은 피드를 쓸 수 있었다.
- 가짜 워커가 상태 폴더 `/var/lib/stonk-worker`(`stonk:stonk` 0750)에 쓸 수 있고, 거기 쓴 파일이 교체(재시작) 뒤에도 남으며, `/var/lib/stonk`과 `/opt/stonk`에는 쓰지 못하는 것을 확인한다.
- 워커의 환경값을 찾아 밖으로 보내려는 적대적 릴리스를 승인 모드로 받게 했다: 승인 전에는 실행되지 않았고, 승인 뒤 샌드박스 실행에서도 키를 읽지 못했다.

아래는 아직 확인하지 못했다.

1. Oracle Linux 9의 SELinux enforcing에서 워커와 자동 업데이트 스크립트가 도는지 (`ausearch -m avc`).
2. ARM(Ampere) 인스턴스에서 `linux-arm64` 묶음을 고르고 실행하는지.
3. **실제 워커**를 유닛 보호 옵션 아래에서 띄웠을 때 다음이 되는지 (CI에서는 `--version`만 돌렸다).
   - 토스증권 접속(HTTPS)과 상태 폴더의 토큰 파일 쓰기
   - 피드 파일 읽기
   - 시작 로그 줄이 journal에 그대로 남는지
4. 실제 GitHub(`api.github.com`, 릴리스 다운로드 리디렉션)에서 받기와 체크섬 확인.
5. 장 밖 시간에 일부러 버전을 올려 교체와 재시작 뒤 확인이 되는지. 첫 교체는 사람이 지켜본다.
6. **실제 워커**가 토스증권에 인증하고 조회하는지, 상태 폴더에 시세를 쌓는지, 분봉이 제때 오는지. 순서와 명령은 위 ["토스증권 연결 확인"](#토스증권-연결-확인)과 [market-data.md의 "서버에서 처음 돌릴 때 볼 것"](market-data.md#서버에서-처음-돌릴-때-볼-것)에 있다. `broker check`와 `market-data fetch`를 `systemd-run`으로 돌리는 명령은 서버에서 돌려 보지 않았다.
7. `gh attestation verify`를 쓸 경우 root의 `gh` 로그인과 검증.
