# stonk

토스증권 Open API 기반 국내 주식 데이트레이딩(단타) 자동매매 시스템입니다 (C#, .NET 10). 매매 규칙은 레시피(규칙의 종류와 숫자를 적은 파일)로 정하고, 레시피는 지금 가상 체결(DryRun)에서만 씁니다. 기본 설정에서는 주문을 보내지 않습니다 (DryRun).

> **토스증권에는 모의투자 서버가 없습니다.** 모든 호출이 실전 계좌의 API로 갑니다. 주문이 나가지 않게 막는 것은 DryRun 하나이고 기본으로 켜져 있습니다. 실전에 필요한 기능(체결 확인, 주문 기록의 보존, 실현손익 계산, 장 마감 전 정리)이 아직 없으므로 **지금은 DryRun을 끄지 않습니다.** 자세한 것은 [docs/architecture.md](docs/architecture.md)의 "주문이 나가기까지"와 "아직 없는 것".

## 저장소 구조

전체 흐름(개발 PC에서 서버까지, 말파이트 피드, 매매 프로그램의 한 주기)은 [docs/architecture.md](docs/architecture.md)의 그림을 참고하세요.

```text
Stonk.sln
├── deploy/linux/            # 서버 쪽: systemd 유닛, 자동 업데이트 스크립트(stonk-update), 설치 스크립트
├── docs/
│   ├── architecture.md      # 전체 흐름도 (개발 PC → 릴리스 → 서버, 말파이트 피드, 매매 주기, 주문이 나가기까지)
│   ├── backtest.md          # 매매 규칙 검증 틀: 돌리는 법, 전략 인터페이스, 체결과 비용의 가정
│   ├── malphite-feed-spec.md # 말파이트 마법공식 JSON 피드 계약 명세 (v1.0)
│   ├── magic-formula.md     # 서버가 마법공식 피드를 스스로 만들기: 세 소스, 공식, 교차 보정, 나쁜 날, 성적표 업로드, 한 번 할 일
│   ├── market-data.md       # 서버의 시세 기록(분봉), 과거 분봉 받기, 묶음으로 내보내고 가져오기
│   ├── data-sync.md         # 가격 데이터를 서버에서 연구용 PC로 (하루 묶음, 구글 드라이브, rclone, import-days)
│   ├── dashboard.md         # 상태 페이지: 서버가 암호화한 상태 파일, 올리는 유닛, GitHub Pages의 페이지, 한 번 할 일
│   ├── minute-bar-format.md # 분 단위 시세 파일 형식 (v1)
│   ├── recipes.md           # 규칙의 종류와 숫자, 레시피 파일 형식, 서버가 레시피를 쓰는 법
│   ├── rule-search.md       # 규칙의 숫자 찾기: 탐색(유전 알고리즘), 앞뒤 기간 확인, 순위, 레시피 쓰기 (search)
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
│   └── Stonk.Backtest.Cli/  # 검증 도구의 실행 파일
├── tests/
│   ├── Stonk.Tests/         # xUnit 단위 테스트 (RiskGuard, 토스증권 어댑터, 매매 루프, 시세 기록, 검증 틀 등). 증권사에 접속하지 않습니다
│   └── deploy/              # 자동 업데이트 스크립트 시험 (가짜 릴리스 서버와 가짜/진짜 systemd, CI의 "Updater tests")
├── .env.example             # 환경변수 템플릿 (실제 키/계좌번호는 .env 또는 OS 환경변수에만 보관)
└── .gitignore               # 빌드 산출물 및 비밀정보(.env, Local appsettings, 키 파일 등) 차단
```

### 주요 컴포넌트

- **`Stonk.Core`**
  - 도메인 모델: `StockQuote`, `OrderRequest`, `OrderSide`, `OrderType`, `OrderResult`, `Position`, `AccountBalance`, `TradeSignal`, `MarketSessionConfig`, `RiskConfig`, `MinuteBar`, `StrategyContext`
  - 인터페이스: `IBrokerClient`, `IMinuteBarClient`, `IMarketCalendar`, `IBrokerInfo`, `ITradingStrategy`, `IRiskGuard`, `ITradeJournal` (`IMarketDataStream`은 계약만 있고 구현이 없습니다)
  - `RiskGuard`:
    - 전역 킬 스위치 (`TradingEnabled`)
    - 단일 주문 최대 금액 한도 (`MaxSingleOrderAmount`)
    - 일일 실현 + 평가 손실 한도 (`MaxDailyLoss`)
    - 동일 종목/방향 중복 주문 방지 쿨다운 (`DuplicateOrderCooldown`)
    - KRX 정규장 시간(09:00~15:30 KST)과 거래일(증권사의 장 운영 정보. 모르는 날은 닫힌 날), 신규 매수 컷오프(기본 15:10 KST) 가드 (`TimeProvider` 주입으로 결정적 테스트 지원)
  - `OrderSubmissionGate`, `DryRunBrokerClient`: 증권사와 무관한 DryRun. 켜져 있으면 주문이 증권사 어댑터에 닿지 않습니다
  - `LiveBarTracker`: 끝난 1분봉 가운데 규칙에 물을 봉을 고릅니다 (봉 하나에 한 번, 방금 끝난 봉만)
- **`Stonk.Broker.Toss`**
  - `TossTokenManager`, `TossTokenStore`: OAuth2 토큰 발급(`POST /oauth2/token`), 만료 전 갱신, 서버의 모든 프로세스가 파일 하나로 같은 토큰을 씀 (클라이언트당 유효한 토큰이 하나이기 때문)
  - `TossBrokerClient`: 현재가(여러 종목 한 번에), 잔고와 보유, 수수료율, 주문. 주문에는 언제나 식별값(`clientOrderId`)을 붙이고, 답을 받지 못한 주문은 같은 요청만 다시 보냅니다
  - `TossMinuteBarClient`: 1분봉 조회. 끝난 봉만, 정규장의 봉만, 수정주가 미적용으로 돌려줍니다
  - `TossMarketCalendar`: 장 운영 정보(거래일, 휴장일, 정규장 시간)
  - `TossRateLimiter`: 호출 한도 묶음별 간격, 429의 `Retry-After`
- **`Stonk.Worker`**
  - `TradingHostedService`: 장중 루프. 말파이트 마법공식 피드 기반 감시 종목 로드(미존재/검증 실패 시 `Worker:WatchSymbols`로 안전 폴백), 규칙은 레시피 파일이 정하는 `RecipeStrategy` (DryRun일 때만. 쓸 수 있는 레시피가 없으면 신호를 내지 않음, [docs/recipes.md](docs/recipes.md)). 전략은 감시 종목의 1분봉이 하나 끝날 때마다 한 번 불립니다
  - `MarketDataHostedService`: 감시 종목의 분봉을 서버에 쌓는 시세 기록 (기본 켜짐, 증권사 키가 없으면 기록하지 않음). 아래 "서버의 시세 기록" 참고
  - `Stonk.Worker recipe check`: 레시피를 워커와 같은 검사로 읽고 오늘 그것으로 가상 매매하는지 말하는 명령 (주문 없음)
  - `Stonk.Worker recipe verify`: 서버의 레시피 받기(`stonk-recipe-fetch`)가 받은 파일을 놓기 전에 쓰는 같은 검사 (설정 없음, 한 줄 출력)
  - `Stonk.Worker broker check`: 서버에서 토스증권 연결을 확인하는 명령 (조회만, 주문 없음). [docs/server-setup.md](docs/server-setup.md#토스증권-연결-확인)
- **`Stonk.Backtest`**, **`Stonk.Backtest.Cli`**
  - 분 단위 시세 파일로 매매 규칙을 돌려 세후 결과를 내는 검증 도구. 실전과 같은 전략 인터페이스와 같은 `RiskGuard`를 씁니다. 아래 "매매 규칙 검증" 참고

## 말파이트(Malphite) 마법공식 피드 연동

`stonk`는 마법공식 스크리닝 결과 JSON 피드를 읽어 상위 `TopN`(기본 `30`)개 종목을 감시 유니버스로 자동 로드합니다. 상세 스키마와 버전 호환 규칙은 [docs/malphite-feed-spec.md](docs/malphite-feed-spec.md)를 참고하세요. 피드는 말파이트 봇이 만들거나, 서버의 별도 유닛(`Stonk.Worker magic-formula run`, 기본 꺼짐, 증권사를 부르지 않음)이 평일 장 마감 뒤 네이버 금융·WiseReport, 다음 금융, Yahoo Finance에서 모아 직접 만듭니다 ([docs/magic-formula.md](docs/magic-formula.md)).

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
| `Risk:MaxDailyLoss` | `100,000` | 일일 실현+평가 손실 한도 (KRW) |
| `Risk:DuplicateOrderCooldown` | `00:00:10` | 동일 종목/매수·매도 방향 중복 주문 방지 시간 |

- 토스증권에는 모의투자 서버가 없으므로 워커의 시작 로그는 언제나 `Mode=LIVE`입니다. 주문이 나가는지는 같은 줄의 `DryRun=True/False`가 말합니다.
- 예전 한국투자증권 설정(`KIS_DRY_RUN`, `KIS_IS_PAPER` 등)은 더 읽지 않습니다. 남아 있어도 주문을 열지 못합니다.
- DryRun을 끄더라도, 오늘의 실현손익을 알 수 없는 지금의 빌드는 모든 주문을 거부합니다 (일일 손실 한도가 실현 손실을 볼 수 없기 때문입니다).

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

`main`의 커밋에 `v*` 태그(예: `v0.1.0`)를 푸시하면 `linux-x64`, `linux-arm64` 자체 포함 묶음과 체크섬이 GitHub Release로 올라갑니다. 서버는 릴리스를 당겨 가 교체합니다. 기본 설정에서는 장중에도 바로 교체합니다 (교체는 매매 프로그램의 재시작이고, 지금 매매 프로그램은 중복 주문 방지 기록을 메모리에만 두므로 재시작하면 잊습니다). 교체 금지 시간과 승인은 선택 기능입니다. 자세한 내용은 [docs/release.md](docs/release.md)를 참고하세요. 서버 설치와 자동 업데이트 스크립트(`deploy/linux/`)는 [docs/server-setup.md](docs/server-setup.md)를 참고하세요.
