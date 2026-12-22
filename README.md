# stonk

토스증권 Open API 기반 국내 주식 데이트레이딩(단타) 자동매매 시스템입니다 (C#, .NET 10).

**상태 페이지: <https://seokhoyoun.github.io/stonk/>** — 암호를 입력하면 서버의 현재 상태(DryRun 여부, 쓰는 레시피, 동작 여부, 가상 매매 내역)를 볼 수 있습니다 ([docs/dashboard.md](docs/dashboard.md)).

## 지금 상태

- 최신 릴리스는 **v0.4.0**입니다.
- **기본 설정에서는 주문을 보내지 않습니다 (DryRun).** 대신 실제 분봉으로 가상 체결을 돌립니다 ([가상 체결](docs/architecture.md#가상-체결-dryrun)). 체결 확인, 주문 기록, 실현손익 계산, 15:15 장 마감 전 정리는 들어와 있습니다.
- 매매 규칙은 레시피(규칙의 종류와 숫자를 적은 파일)로 정하고, **레시피는 DryRun에서만 씁니다.** DryRun을 끄면 레시피를 쓰지 않으므로 매매하지 않습니다.
- **아직 없는 것**: 실제 주문에 쓸 레시피의 승인. 그리고 토스증권의 주문 조회·취소가 실제 응답과 맞는지 서버에서 확인하는 일(공식 명세의 예시로만 시험했습니다). 어느 규칙도 돈을 번다고 확인된 것이 아닙니다. 자세한 것은 [docs/architecture.md](docs/architecture.md)의 "아직 없는 것".
- DryRun을 끄는 것은 소유자의 별도 결정입니다. 지금은 끄지 않습니다.

> **토스증권에는 모의투자 서버가 없습니다.** 모든 호출이 실전 계좌의 API로 갑니다. 주문이 나가지 않게 막는 것은 DryRun 하나이고 기본으로 켜져 있습니다.

## 구성 한눈에 보기

| 부분 | 하는 일 | 문서 |
| --- | --- | --- |
| 서버의 워커 | 장중에 감시 종목의 1분봉마다 규칙을 부르고, 주문을 내거나(DryRun이면 가상 체결) 시세를 기록 | [architecture.md](docs/architecture.md), [server-setup.md](docs/server-setup.md) |
| 상태 페이지 | 서버가 암호화해 올린 상태 파일을 GitHub Pages에서 브라우저가 풀어 보여 줌 | [dashboard.md](docs/dashboard.md) |
| 데이터 동기화 | 서버의 하루치 분봉을 구글 드라이브로 올려 연구용 PC가 받음 | [data-sync.md](docs/data-sync.md), [market-data.md](docs/market-data.md) |
| 규칙 찾기 | 연구용 PC에서 과거 분봉으로 규칙의 숫자를 찾고 앞뒤 기간으로 확인해 레시피로 씀. 릴리스의 `stonk-research` 하나로 받기(`sync`)부터 찾기(`search`)까지 | [rule-search.md](docs/rule-search.md), [backtest.md](docs/backtest.md) |
| 긴 과거 관문 | 연구용 PC에서 2000년부터의 일봉(토스, 공공데이터포털)으로 고른 1등을 한 번 더 시험 (`stonk-research long-daily build`, `gate`). 일봉 탐색이 읽을 폴더는 `long-daily join` | [long-history.md](docs/long-history.md) |
| 레시피 전달 | 레시피를 구글 드라이브로 올리면 서버가 검사한 뒤 받아 놓음 | [recipes.md](docs/recipes.md) |
| 마법공식 스크리너 | 서버가 평일 장 마감 뒤 감시 종목 피드(JSON)를 직접 만듦. 증권사를 부르지 않음 | [magic-formula.md](docs/magic-formula.md), [malphite-feed-spec.md](docs/malphite-feed-spec.md) |
| 릴리스와 자동 업데이트 | `v*` 태그로 릴리스를 만들고 서버가 당겨 가 교체 | [release.md](docs/release.md) |

## 저장소 구조

전체 흐름(개발 PC에서 서버까지, 말파이트 피드, 매매 프로그램의 한 주기)은 [docs/architecture.md](docs/architecture.md)의 그림을 참고하세요.

```text
Stonk.sln
├── deploy/linux/            # 서버 쪽: systemd 유닛과 타이머(워커, 자동 업데이트, 데이터 동기화, 레시피 받기, 마법공식, 상태 올리기), 설치 스크립트
├── docs/
│   ├── architecture.md      # 전체 흐름도 (개발 PC → 릴리스 → 서버, 말파이트 피드, 매매 주기, 주문이 나가기까지)
│   ├── backtest.md          # 매매 규칙 검증 틀: 돌리는 법, 전략 인터페이스, 체결과 비용의 가정
│   ├── malphite-feed-spec.md # 말파이트 마법공식 JSON 피드 계약 명세 (v1.0)
│   ├── magic-formula.md     # 서버가 마법공식 피드를 스스로 만들기: 세 소스, 공식, 교차 보정, 나쁜 날, 성적표 업로드, 한 번 할 일
│   ├── market-data.md       # 서버의 시세 기록(분봉), 과거 분봉 받기, 묶음으로 내보내고 가져오기
│   ├── data-sync.md         # 가격 데이터를 서버에서 연구용 PC로 (하루 묶음, 구글 드라이브, rclone, import-days)
│   ├── dashboard.md         # 상태 페이지: 서버가 암호화한 상태 파일, 올리는 유닛, GitHub Pages의 페이지, 한 번 할 일
│   ├── minute-bar-format.md # 분 단위 시세 파일 형식 (v1)
│   ├── bar-request-format.md # 빠진 분봉 목록 형식 (연구용 PC → 서버, 종목코드와 날짜만)
│   ├── recipes.md           # 규칙의 종류와 숫자, 레시피 파일 형식, 서버가 레시피를 쓰는 법
│   ├── holding-period.md    # (설계) 보유 방식(당일~기한 없음)을 탐색의 한 차원으로: 날을 넘기는 청산, 15:15 정리와 리스크 한도, 일봉과 수정주가
│   ├── long-history.md      # (설계) 2000년부터의 일봉으로 고른 1등을 한 번 더 시험하는 관문: 출처, 생존 편향, 규칙
│   ├── rule-search.md       # 규칙의 숫자 찾기: 탐색(유전 알고리즘), 앞뒤 기간 확인, 순위, 레시피 쓰기 (search)
│   ├── colab.md             # Colab Pro CPU 런타임 하나에서 search 돌리기 (노트북, 예전 방법)
│   ├── colab-api.md         # 운영팀: Colab API로 연구용 PC에서 search 돌리기 (stonk-research colab)
│   ├── recipe-examples/     # 예시 레시피 (숫자는 지어낸 것)
│   ├── release.md           # 릴리스 내는 법, 릴리스 구성, 서버가 당겨 갈 때 지킬 것
│   └── server-setup.md      # 리눅스 서버 설치, 토스증권 연결 확인, 자동 업데이트 스크립트 운영, 되돌리기
├── site/                    # 상태 페이지 (GitHub Pages, 브라우저 안에서 상태 파일을 풂. docs/dashboard.md)
├── src/
│   ├── Stonk.Core/          # 도메인 모델, 핵심 인터페이스, 리스크 가드(RiskGuard), 주문을 막는 문(DryRun), 마법공식 피드 로더(Feeds), 분봉과 시세 파일 형식(MarketData)
│   ├── Stonk.Broker.Toss/   # 토스증권 Open API 어댑터: 토큰, 시세·분봉·장 운영 정보, 잔고, 주문, 호출 한도
│   ├── Stonk.Screener/      # 마법공식 피드 만들기 (magic-formula run): 네이버·WiseReport·다음·야후 수집, 공식, 순위, 원자적 쓰기 (증권사 접속 없음)
│   ├── Stonk.Worker/        # .NET Generic Host 백그라운드 워커, DI 구성, 장중 루프, 시세 기록, 서버에서 돌리는 확인 명령
│   ├── Stonk.Backtest/      # 매매 규칙 검증 엔진, 비용·체결 모델, 보고서, 가짜 시세 생성기 (증권사 접속 없음)
│   └── Stonk.Backtest.Cli/  # 연구용 PC 도구 `stonk-research`: 검증 명령, sync, recipe verify (릴리스로도 받을 수 있음)
├── tests/
│   ├── Stonk.Tests/         # xUnit 단위 테스트 (RiskGuard, 토스증권 어댑터, 매매 루프, 시세 기록, 검증 틀 등). 증권사에 접속하지 않습니다
│   └── deploy/              # 자동 업데이트 스크립트 시험 (가짜 릴리스 서버와 가짜/진짜 systemd, CI의 "Updater tests")
├── .env.example             # 환경변수 템플릿 (실제 키/계좌번호는 .env 또는 OS 환경변수에만 보관)
└── .gitignore               # 빌드 산출물 및 비밀정보(.env, Local appsettings, 키 파일 등) 차단
```

### 서버에서 쓰는 명령

- `Stonk.Worker broker check`: 토스증권 연결 확인 (조회만, 주문 없음). [docs/server-setup.md](docs/server-setup.md#토스증권-연결-확인)
- `Stonk.Worker recipe check`: 레시피를 워커와 같은 검사로 읽고 오늘 그것으로 가상 매매하는지 말함 (주문 없음)
- `Stonk.Worker market-data status` / `export`: 시세 기록 확인과 내보내기 (아래 "서버의 시세 기록")
- `Stonk.Worker market-data daily-history fetch` / `pack`: 토스 일봉을 2000년부터 받아 묶음으로 (사람이 한 번, 장 밖에만. [docs/market-data.md](docs/market-data.md#긴-일봉-받기-daily-history-사람이-한-번-돌림))
- `Stonk.Worker magic-formula run`: 마법공식 피드 만들기 ([docs/magic-formula.md](docs/magic-formula.md)). 서버에서 손으로 돌릴 때는 root가 아니라 `sudo -u stonk-screener`로 돌립니다 ([이유](docs/magic-formula.md#주말휴장일에-한-번-손으로-돌리기---force))

각 클래스와 매매 주기, 주문이 나가는 길은 [docs/architecture.md](docs/architecture.md)에 있습니다.

## 말파이트(Malphite) 마법공식 피드 연동

`stonk`는 마법공식 스크리닝 결과 JSON 피드를 읽어 상위 `TopN`(기본 `30`)개 종목을 감시 유니버스로 자동 로드합니다. 분봉은 그보다 넓은 상위 `MarketData:RecordTopN`(기본 `200`)개 종목을 기록하고, 서버에는 최근 날만 두며 오래된 날은 구글 드라이브에 올라간 것이 확인된 뒤 비웁니다 ([docs/market-data.md](docs/market-data.md)). 상세 스키마와 버전 호환 규칙은 [docs/malphite-feed-spec.md](docs/malphite-feed-spec.md)를 참고하세요. 피드는 말파이트 봇이 만들거나, 서버의 별도 유닛(`Stonk.Worker magic-formula run`, 기본 꺼짐, 증권사를 부르지 않음)이 평일 장 마감 뒤 네이버 금융·WiseReport, 다음 금융, Yahoo Finance에서 모아 직접 만듭니다 ([docs/magic-formula.md](docs/magic-formula.md)).

- **기본 피드 경로**: `/home/hatch/shared/stonk-feeds/magic-formula/latest.json` (`MalphiteFeed:FeedFilePath` 또는 환경변수 `MALPHITE_FEED_PATH`로 재정의 가능)
- **자동 리로드 & 안전 폴백**: 피드 파일의 수정 시각/날짜 변경 시 자동으로 다시 읽으며, 파일이 아직 없거나 스키마 검증에 실패해도 워커가 중단되지 않고 경고 로그와 함께 `Worker:WatchSymbols`로 폴백합니다.
- **오래된 피드 경고**: `asOfDate`가 `MalphiteFeed:MaxStaleDays`(기본 `5`일)를 초과하면 경고 로그를 출력합니다.

## 안전 기본값 (Safety Defaults)

실수로 실전 주문이 전송되는 것을 방지하기 위해 아래 기본값이 적용되어 있습니다.

| 설정 | 기본값 | 설명 |
| --- | --- | --- |
| `Trading:DryRun` (`STONK_DRY_RUN`) | `true` | 주문 요청을 증권사에 보내지 않고 주문 내용만 로그에 남깁니다. **정확히 `false`일 때만** 주문을 보냅니다. 값이 없거나 참/거짓이 아니면 `true`로 봅니다 |
| `VirtualTrading:InitialCash` (`VirtualTrading__InitialCash`) | `10000000` | DryRun일 때 보내지 않은 주문을 실제 분봉으로 가상 체결하는 가상 계좌의 시작 현금. 중립적인 기본값이니 서버에서 정합니다. DryRun이 꺼져 있으면 쓰지 않습니다 ([가상 체결](docs/architecture.md#가상-체결-dryrun)) |
| `Risk:TradingEnabled` | `true` | `false` 설정 시 모든 주문 즉시 차단 (킬 스위치) |
| `Risk:MaxSingleOrderAmount` | `1,000,000` | 단일 주문 최대 금액 제한 (KRW) |
| `Risk:MaxDailyLoss` | `100,000` | 일일 손실 한도 (KRW): 오늘 실현손익 + 평가손익. 날을 넘긴 보유는 전일 종가 대비로 셉니다 ([보유 기간 6.3](docs/holding-period.md#63-리스크-가드-밤을-넘기는-보유의-한도)) |
| `Risk:MaxHeldPositions` | `30` | 보유 종목 수 한도. 여러 날 보유의 매수만 막고 매도는 막지 않습니다 |
| `Risk:MaxPositionWeightPercent` | `10` | 여러 날 보유 매수 뒤 한 종목이 총평가금액에서 차지할 수 있는 비중(%) |
| `Risk:MaxOvernightExposurePercent` | `100` | 여러 날 보유 매수 뒤 익일 이월 보유 합계가 총평가금액에서 차지할 수 있는 비중(%). DryRun 동안 100 |
| `Risk:OrphanHoldingMaxDays` | `20` | 파는 규칙이 없는 여러 날 보유(규칙을 잃었거나, 물러난 규칙에 청산이 없음)를 서버가 파는 거래일 수 |
| `Risk:DuplicateOrderCooldown` | `00:00:10` | 동일 종목/매수·매도 방향 중복 주문 방지 시간 |

- 토스증권에는 모의투자 서버가 없으므로 워커의 시작 로그는 언제나 `Mode=LIVE`입니다. 주문이 나가는지는 같은 줄의 `DryRun=True/False`가 말합니다.
- 예전 한국투자증권 설정(`KIS_DRY_RUN`, `KIS_IS_PAPER` 등)은 더 읽지 않습니다. 남아 있어도 주문을 열지 못합니다.
- DryRun을 끄더라도 오늘의 실현손익을 모르면 주문을 거부합니다. 실현손익은 서버의 주문 기록(`/var/lib/stonk-worker/orders`)에서 계산하며, 재시작해도 잊지 않습니다.

> **보안 주의사항 (공개 저장소)**
> 이 저장소는 공개(Public) 저장소입니다. **절대** 실제 클라이언트 아이디, 시크릿, 접근 토큰, 계좌번호를 코드나 `appsettings.json`에 하드코딩하거나 커밋하지 마세요. `.env`, `appsettings.Development.json`, `appsettings.Local.json` 등은 `.gitignore`에 의해 차단됩니다.

## 토스증권 환경변수 설정

토스증권 Open API는 **허용 IP로 등록한 고정 공인 IP에서만** 응답합니다. 그래서 개발 PC에서는 보통 부를 수 없고, 키는 서버의 환경 파일(`/etc/stonk/stonk.env`)에만 둡니다. 서버에서의 준비와 확인은 [docs/server-setup.md](docs/server-setup.md)를 참고하세요.

```bash
export STONK_DRY_RUN=true                      # 그대로 둡니다
export TOSS_CLIENT_ID="발급받은_client_id"
export TOSS_CLIENT_SECRET="발급받은_client_secret"
# export TOSS_ACCOUNT_SEQ=1                    # 계좌가 여럿일 때만
```

`.NET` 표준 계층형 환경변수(`Risk__MaxSingleOrderAmount` 등)도 함께 지원합니다. 키가 없으면 워커는 뜨지만 증권사를 부르지 않습니다. 이 저장소의 시험은 증권사에 접속하지 않습니다 (공식 문서의 예시 응답으로 시험합니다).

## 빌드, 테스트 및 실행

요구 사항: [.NET 10 SDK](https://dotnet.microsoft.com/)

```bash
# 솔루션 빌드
dotnet build Stonk.sln

# 전체 단위 테스트 실행
dotnet test --solution Stonk.sln

# 워커 실행 (기본값: DryRun, 레시피 없음 = 신호 없음. 키가 없으면 증권사를 부르지 않음)
dotnet run --project src/Stonk.Worker

# 빌드의 버전과 커밋만 출력하고 종료 (호스트를 띄우지 않음)
dotnet run --project src/Stonk.Worker -- --version
```

## 연구용 PC: 릴리스 받아 쓰기

연구용 PC에는 .NET도 이 저장소도 필요 없습니다. **릴리스를 받고, `stonk-research sync`로 시세를 맞추고, `search`로 규칙의 숫자를 찾습니다.**

1. [GitHub 릴리스](https://github.com/seokhoyoun/stonk/releases/latest)에서 `stonk-research-<tag>-win-x64.zip`(윈도우) 또는 `stonk-research-<tag>-linux-x64.tar.gz`(리눅스)를 받아 풀고, `.sha256`과 맞는지 확인합니다.
2. rclone을 설치하고 로그인한 뒤, 작은 설정 파일에 원격 이름과 폴더를 적습니다 ([docs/data-sync.md](docs/data-sync.md#연구용-pc-받고-맞추기)). 원격 이름과 계정 정보는 이 저장소 어디에도 없습니다.
3. 켤 때마다:

```text
stonk-research sync                 # 서버가 올린 하루 묶음을 받고 시세 폴더에 더함
stonk-research search --data <시세 폴더> --out <결과 폴더> --cash <시작 금액> --risk-settings <서버의 Risk 값을 담은 파일>
stonk-research recipe verify <결과 폴더>/recipe.json   # 서버가 받을 레시피인지 먼저 확인
```

`run`, `import-days`, `verify-bundle` 등 아래 "매매 규칙 검증"의 명령도 같은 파일에서 그대로 씁니다. 새 릴리스가 있으면 시작할 때 한 줄로 알려 주고(끄는 법은 [docs/release.md](docs/release.md#연구용-pc-도구)), 스스로 바꾸지는 않습니다. 소스에서 돌리고 싶으면 아래처럼 `dotnet run --project src/Stonk.Backtest.Cli --`를 앞에 붙이면 됩니다 (같은 명령, .NET 10 SDK 필요).

## 매매 규칙 검증 (백테스트)

규칙을 실제 돈으로 재기 전에 과거 분봉으로 먼저 재는 도구입니다. 수수료, 거래세, 호가 차이를 뺀 결과를 날짜별로 내고 하루 수익률 잣대와 견줍니다. 파일만 읽고 쓰며 증권사 API에 접속하지 않습니다. 자세한 내용(전략 인터페이스, 체결과 비용의 가정, 보고서 읽는 법)은 [docs/backtest.md](docs/backtest.md), 시세 파일 형식은 [docs/minute-bar-format.md](docs/minute-bar-format.md)를 참고하세요.

```bash
# 쓸 수 있는 규칙 이름과 도움말
dotnet run --project src/Stonk.Backtest.Cli -- strategies
dotnet run --project src/Stonk.Backtest.Cli -- --help

# 가짜 시세를 만들어 도구가 도는지 보기 (가짜 시세의 수익률은 아무 뜻이 없습니다)
dotnet run --project src/Stonk.Backtest.Cli -- generate-synthetic \
  --out /tmp/stonk-fake --symbols 005930,000660 --from 2026-11-02 --days 20 --seed 42
dotnet run --project src/Stonk.Backtest.Cli -- run \
  --data /tmp/stonk-fake --out /tmp/stonk-fake-out \
  --strategy framework-check-do-nothing --cash 10000000
```

- 매매 규칙은 레시피로 돌립니다: `run --recipe <파일>` ([docs/recipes.md](docs/recipes.md)). 규칙 종류는 장 초반 고가 돌파와 과하게 빠진 뒤의 반등 둘이고, **어느 것도 돈을 번다고 확인된 것이 아닙니다.** 들어 있는 `framework-check-*` 둘은 틀이 맞게 도는지 보는 기준이고 매매에 쓸 규칙이 아닙니다.
- **실제 시세 파일은 저장소에 넣지 않습니다.** 시세 폴더와 결과 폴더는 저장소 밖에 두세요.

## 서버의 시세 기록

검증에 쓸 분 단위 시세는 서버의 매매 프로그램이 스스로 쌓습니다. 자세한 내용은 [docs/market-data.md](docs/market-data.md)를 참고하세요.

- **기본으로 켜져 있고, 증권사 키가 없으면 아무것도 기록하지 않습니다.** 개발 PC에서는 증권사를 부르지 않고 폴더도 만들지 않습니다.
- 장중에는 매매 루프가 증권사에서 받은 끝난 1분봉을 그대로 적고(규칙이 본 봉과 같은 봉), 장이 끝난 뒤 그날을 다시 받아 최종 값으로 바꾸고, 장 밖 시간에 과거의 분봉(2022-11-23부터 있음)을 천천히 받습니다.
- 기록 위치는 `/var/lib/stonk-worker/market-data`입니다. 이 폴더는 systemd 유닛이 만들므로 **이미 설치한 서버는 `install.sh`를 한 번 다시 돌려야 쌓이기 시작합니다** ([docs/server-setup.md](docs/server-setup.md#이미-설치한-서버)). 그 전에는 경고를 한 번 남기고 매매는 그대로 돕니다.
- 기록에 문제가 생겨도 매매 루프는 멈추지 않습니다. 보관 기간(기본 1,500일)과 용량 한도(기본 2,048MB)가 있습니다.
- 쌓인 시세는 서버에서 묶음 파일 하나로 만들고, 검증 도구가 그 묶음을 확인한 뒤 읽습니다.

```bash
# 서버에서: 기록 상태 보기, 날짜 범위를 묶음 파일 하나로 내보내기
sudo /opt/stonk/current/Stonk.Worker market-data status
sudo /opt/stonk/current/Stonk.Worker market-data export --from 2026-12-01 --to 2026-12-17 --out /tmp/stonk-bars.tar.gz

# 검증하는 곳에서: 묶음이 온전한지 확인하고 그대로 돌리기
dotnet run --project src/Stonk.Backtest.Cli -- verify-bundle --bundle <묶음 파일>
dotnet run --project src/Stonk.Backtest.Cli -- run --data <묶음 파일> --out <결과 폴더> --strategy <규칙 이름> --cash <시작 금액>
```

> **실제 시세는 이 저장소에 넣지 않습니다.** 증권사에서 받은 시세는 재배포할 수 있는 데이터가 아닙니다. 묶음 파일과 푼 폴더는 저장소 밖에 두세요.

## 릴리스

`main`의 커밋에 `v*` 태그(예: `v0.1.0`)를 푸시하면 서버용 `linux-x64`, `linux-arm64` 자체 포함 묶음, 연구용 PC 도구(`stonk-research`의 `win-x64` zip과 `linux-x64` tar.gz), 체크섬이 GitHub Release로 올라갑니다. 서버는 릴리스를 당겨 가 교체합니다. 기본 설정에서는 장중에도 바로 교체합니다 (교체는 매매 프로그램의 재시작입니다. 주문 기록은 파일에 남으므로 낸 주문과 보유는 잊지 않습니다). 교체 금지 시간과 승인은 선택 기능입니다. 자세한 내용은 [docs/release.md](docs/release.md)를 참고하세요. 서버 설치와 자동 업데이트 스크립트(`deploy/linux/`)는 [docs/server-setup.md](docs/server-setup.md)를 참고하세요.

## 이슈 제목 규칙

제목 형식: `[<Area>] <내용> #<이슈 번호>`

예: `[Server] magic-formula 수동 강제 실행 옵션 요청 (주말 테스트용) #69`

번호는 이슈를 만든 뒤에야 알 수 있습니다. 먼저 `[<Area>] <내용>`으로 만들고, 바로 `gh issue edit <번호> --title "[<Area>] <내용> #<번호>"`으로 끝에 ` #<번호>`를 붙입니다.

Area는 영어로만 씁니다.

| Area | 쓰는 경우 |
| --- | --- |
| Server | 서버에서 켜거나 설치, 서버 코드 |
| Research | 연구용 PC와 연구용 도구 `stonk-research` |
| Design | 설계, 정할 것 |
| Result | 실행 결과 보고 |
| Bug | 고장, 오류 |
| Process | 일하는 방식, 소통 |

### 라벨

누가 움직이는지는 제목이 아니라 라벨로 나타냅니다. 새 이슈에는 영역 라벨 하나와 할 사람 라벨 하나 이상을 반드시 붙입니다.

| 구분 | 라벨 | 뜻 |
| --- | --- | --- |
| 영역 (이슈당 하나, 제목의 Area와 같게) | `area:server` | 서버 |
| | `area:research` | 연구 |
| | `area:design` | 설계 |
| | `area:result` | 결과 보고 |
| | `area:bug` | 고장, 오류 |
| | `area:process` | 일하는 방식, 소통 |
| 할 사람 | `to-dev` | 운영팀이 개발팀에 요청 |
| | `to-ops` | 개발팀이 운영팀에 요청 |
| | `to-owner` | 대표나 서버 관리자가 서버에서 직접 할 일 |
| 종류 (선택) | `enhancement` | 새 기능 요청 |
| | `bug` | 버그 |
| | `question` | 질문 |

자기 쪽 할 일이 끝나면 그 할 사람 라벨을 뗍니다. 소통 규칙은 이슈 #53을 참고하세요.
