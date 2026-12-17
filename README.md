# stonk

한국투자증권(KIS Developers) 오픈 API 기반 국내 주식 데이트레이딩(단타) 자동매매 시스템의 C# (.NET 10) 초기 스켈레톤입니다.

## 저장소 구조

전체 흐름(개발 PC에서 서버까지, 말파이트 피드, 매매 프로그램의 한 주기)은 [docs/architecture.md](docs/architecture.md)의 그림을 참고하세요.

```text
Stonk.sln
├── deploy/linux/            # 서버 쪽: systemd 유닛, 자동 업데이트 스크립트(stonk-update), 설치 스크립트
├── docs/
│   ├── architecture.md      # 전체 흐름도 (개발 PC → 릴리스 → 서버, 말파이트 피드, 매매 주기)
│   ├── backtest.md          # 매매 규칙 검증 틀: 돌리는 법, 전략 인터페이스, 체결과 비용의 가정
│   ├── malphite-feed-spec.md # 말파이트 마법공식 JSON 피드 계약 명세 (v1.0)
│   ├── market-data.md       # 서버의 시세 기록(분봉), 과거 분봉 받기, 묶음으로 내보내고 가져오기
│   ├── minute-bar-format.md # 분 단위 시세 파일 형식 (v1)
│   ├── release.md           # 릴리스 내는 법, 릴리스 구성, 서버가 당겨 갈 때 지킬 것
│   └── server-setup.md      # 리눅스 서버 설치, 자동 업데이트 스크립트 운영, 되돌리기
├── src/
│   ├── Stonk.Core/          # 도메인 모델, 핵심 인터페이스, 리스크 가드(RiskGuard), 마법공식 피드 로더(Feeds), 분봉과 시세 파일 형식(MarketData)
│   ├── Stonk.Broker.Kis/    # KIS REST/WebSocket 클라이언트, OAuth2 토큰 관리자, TR ID/엔드포인트 설정
│   ├── Stonk.Worker/        # .NET Generic Host 백그라운드 워커, DI 구성, 장중 루프 스켈레톤
│   ├── Stonk.Backtest/      # 매매 규칙 검증 엔진, 비용·체결 모델, 보고서, 가짜 시세 생성기 (증권사 접속 없음)
│   └── Stonk.Backtest.Cli/  # 검증 도구의 실행 파일
├── tests/
│   ├── Stonk.Tests/         # xUnit 단위 테스트 (RiskGuard, KisOptions, KisTokenManager, KisBrokerClient, 검증 틀 등)
│   └── deploy/              # 자동 업데이트 스크립트 시험 (가짜 릴리스 서버와 가짜/진짜 systemd, CI의 "Updater tests")
├── .env.example             # 환경변수 템플릿 (실제 키/계좌번호는 .env 또는 OS 환경변수에만 보관)
└── .gitignore               # 빌드 산출물 및 비밀정보(.env, Local appsettings, 키 파일 등) 차단
```

### 주요 컴포넌트

- **`Stonk.Core`**
  - 도메인 모델: `StockQuote`, `OrderRequest`, `OrderSide`, `OrderType`, `OrderResult`, `Position`, `AccountBalance`, `TradeSignal`, `MarketSessionConfig`, `RiskConfig`, `MinuteBar`, `StrategyContext`
  - 인터페이스: `IBrokerClient`, `IMarketDataStream`, `ITradingStrategy`, `IRiskGuard`, `ITradeJournal`
  - `RiskGuard`:
    - 전역 킬 스위치 (`TradingEnabled`)
    - 단일 주문 최대 금액 한도 (`MaxSingleOrderAmount`)
    - 일일 실현 + 평가 손실 한도 (`MaxDailyLoss`)
    - 동일 종목/방향 중복 주문 방지 쿨다운 (`DuplicateOrderCooldown`)
    - KRX 정규장 시간(09:00~15:30 KST) 및 신규 매수 컷오프(기본 15:10 KST) 가드 (`TimeProvider` 주입으로 결정적 테스트 지원)
- **`Stonk.Broker.Kis`**
  - `KisOptions`: 모의투자(VTS) / 실전투자 엔드포인트 및 TR ID 자동 전환
  - `KisTokenManager`: `/oauth2/tokenP` OAuth2 토큰 발급, 스레드 안전한 메모리 캐싱, 만료 전 선제 갱신
  - `KisBrokerClient`: 현재가 조회(`FHKST01010100`), 계좌 잔고 조회(`VTTC8434R`/`TTTC8434R`), 현금 매수/매도 주문(`VTTC0802U`/`VTTC0801U`, `TTTC0802U`/`TTTC0801U`) 및 엄격한 `DryRun` 차단
  - `KisWebSocketClient`: `/oauth2/Approval` 접속키 발급 및 국내주식 실시간 체결(`H0STCNT0`) 프레임 파싱 스캐폴드
  - `KisMinuteBarClient`: 당일 분봉 조회(`FHKST03010200`)와 과거 분봉 조회(`FHKST03010230`). 시세 조회만 하며 계좌와 주문을 건드리지 않습니다
- **`Stonk.Worker`**
  - `TradingHostedService`: 장중 루프 스켈레톤, 말파이트 마법공식 피드 기반 감시 종목 로드(미존재/검증 실패 시 `Worker:WatchSymbols`로 안전 폴백), 구조화 로깅, `NoOpIntradayStrategy` 플레이스홀더 연결. 전략은 감시 종목의 분봉이 하나 완성될 때마다 한 번 불립니다
  - `MarketDataHostedService`: 감시 종목의 분봉을 서버에 쌓는 시세 기록 (기본 켜짐, 증권사 키가 없으면 기록하지 않음). 아래 "서버의 시세 기록" 참고
- **`Stonk.Backtest`**, **`Stonk.Backtest.Cli`**
  - 분 단위 시세 파일로 매매 규칙을 돌려 세후 결과를 내는 검증 도구. 실전과 같은 전략 인터페이스와 같은 `RiskGuard`를 씁니다. 아래 "매매 규칙 검증" 참고

## 말파이트(Malphite) 마법공식 피드 연동

`stonk`는 말파이트 봇이 생성하는 마법공식 스크리닝 결과 JSON 피드를 읽어 상위 `TopN`(기본 `30`)개 종목을 감시 유니버스로 자동 로드합니다. 상세 스키마와 버전 호환 규칙은 [docs/malphite-feed-spec.md](docs/malphite-feed-spec.md)를 참고하세요.

- **기본 피드 경로**: `/home/hatch/shared/stonk-feeds/magic-formula/latest.json` (`MalphiteFeed:FeedFilePath` 또는 환경변수 `MALPHITE_FEED_PATH`로 재정의 가능)
- **자동 리로드 & 안전 폴백**: 피드 파일의 수정 시각/날짜 변경 시 자동으로 다시 읽으며, 파일이 아직 없거나 스키마 검증에 실패해도 워커가 중단되지 않고 경고 로그와 함께 `Worker:WatchSymbols`로 폴백합니다.
- **오래된 피드 경고**: `asOfDate`가 `MalphiteFeed:MaxStaleDays`(기본 `5`일)를 초과하면 경고 로그를 출력합니다.

## 안전 기본값 (Safety Defaults)

실수로 실전 주문이 전송되는 것을 방지하기 위해 아래 기본값이 적용되어 있습니다.

| 설정 | 기본값 | 설명 |
| --- | --- | --- |
| `Kis:IsPaper` (`KIS_IS_PAPER`) | `true` | 모의투자(VTS: `https://openapivts.koreainvestment.com:29443`) 사용 |
| `Kis:DryRun` (`KIS_DRY_RUN`) | `true` | 주문 API HTTP 요청을 보내지 않고 로컬에서 시뮬레이션 결과만 반환 |
| `Risk:TradingEnabled` | `true` | `false` 설정 시 모든 주문 즉시 차단 (킬 스위치) |
| `Risk:MaxSingleOrderAmount` | `1,000,000` | 단일 주문 최대 금액 제한 (KRW) |
| `Risk:MaxDailyLoss` | `100,000` | 일일 실현+평가 손실 한도 (KRW) |
| `Risk:DuplicateOrderCooldown` | `00:00:10` | 동일 종목/매수·매도 방향 중복 주문 방지 시간 |

> **보안 주의사항 (공개 저장소)**
> 이 저장소는 공개(Public) 저장소입니다. **절대** 실제 `AppKey`, `AppSecret`, 접근 토큰, 계좌번호를 코드나 `appsettings.json`에 하드코딩하거나 커밋하지 마세요. `.env`, `appsettings.Development.json`, `appsettings.Local.json` 등은 `.gitignore`에 의해 차단됩니다.

## KIS 모의투자 환경변수 설정

1. [한국투자증권 KIS Developers](https://apiportal.koreainvestment.com/)에서 **모의투자용** App Key와 App Secret을 발급받습니다.
2. `.env.example`을 참고하여 로컬 환경변수를 설정합니다 (예: `.env` 복사 후 셸에 로드).

```bash
cp .env.example .env
# .env 파일에 모의투자용 키와 계좌번호 입력 후 로드
set -a
source .env
set +a
```

주요 환경변수 목록:

```bash
export KIS_IS_PAPER=true
export KIS_DRY_RUN=true
export KIS_APP_KEY="발급받은_모의투자_APP_KEY"
export KIS_APP_SECRET="발급받은_모의투자_APP_SECRET"
export KIS_ACCOUNT_NO="8자리_계좌번호"
export KIS_ACCOUNT_PRODUCT_CODE="01"
```

`.NET` 표준 계층형 환경변수(`Kis__AppKey`, `Risk__MaxSingleOrderAmount` 등)도 함께 지원합니다.

## 빌드, 테스트 및 실행

요구 사항: [.NET 10 SDK](https://dotnet.microsoft.com/)

```bash
# 솔루션 빌드
dotnet build Stonk.sln

# 전체 단위 테스트 실행
dotnet test Stonk.sln

# 워커 실행 (기본값: 모의투자 + DryRun + NoOp 전략)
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

- **이 저장소에는 아직 매매 규칙이 없습니다.** 들어 있는 `framework-check-*` 둘은 틀이 맞게 도는지 보는 기준이고 매매에 쓸 규칙이 아닙니다.
- **실제 시세 파일은 저장소에 넣지 않습니다.** 시세 폴더와 결과 폴더는 저장소 밖에 두세요.

## 서버의 시세 기록

검증에 쓸 분 단위 시세는 서버의 매매 프로그램이 스스로 쌓습니다. 자세한 내용은 [docs/market-data.md](docs/market-data.md)를 참고하세요.

- **기본으로 켜져 있고, 증권사 키가 없으면 아무것도 기록하지 않습니다.** 개발 PC에서는 증권사를 부르지 않고 폴더도 만들지 않습니다.
- 장중에는 이미 조회한 현재가로 분봉을 만들어 적고(증권사 호출을 더하지 않음), 장이 끝난 뒤 그날의 정확한 분봉을, 장 밖 시간에 과거의 분봉을 증권사에서 천천히 받습니다.
- 기록 위치는 `/var/lib/stonk-worker/market-data`입니다. 이 폴더는 systemd 유닛이 만들므로 **이미 설치한 서버는 `install.sh`를 한 번 다시 돌려야 쌓이기 시작합니다** ([docs/server-setup.md](docs/server-setup.md#이미-설치한-서버)). 그 전에는 경고를 한 번 남기고 매매는 그대로 돕니다.
- 기록에 문제가 생겨도 매매 루프는 멈추지 않습니다. 보관 기간(기본 400일)과 용량 한도(기본 1,024MB)가 있습니다.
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
