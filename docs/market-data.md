# 서버의 시세 기록 (분봉)

매매 규칙을 검증하려면([docs/backtest.md](backtest.md)) 과거의 분 단위 시세가 있어야 합니다. 증권사 키는 서버에만 있으므로 시세는 서버의 매매 프로그램이 받아 서버에 쌓습니다. 이 문서는 무엇이 어떻게 쌓이는지, 그것을 어떻게 꺼내 검증에 쓰는지를 다룹니다.

- [한눈에](#한눈에)
- [서버에서 한 번 해야 하는 일](#서버에서-한-번-해야-하는-일)
- [기록 방법: 두 가지를 견주어 고른 것](#기록-방법)
- [하루 동안 일어나는 일](#하루-동안-일어나는-일)
- [감시 종목과 피드](#감시-종목과-피드)
- [폴더와 설정](#폴더와-설정)
- [매매를 막지 않는다는 것](#매매를-막지-않는다는-것)
- [사람이 돌리는 명령](#사람이-돌리는-명령)
- [묶음으로 내보내고 가져오기](#묶음으로-내보내고-가져오기)
- [증권사 공식 자료로 확인한 것과 못 한 것](#증권사-공식-자료로-확인한-것과-못-한-것)
- [서버에서 처음 돌릴 때 볼 것](#서버에서-처음-돌릴-때-볼-것)

## 한눈에

- 기록은 **기본으로 켜져 있습니다.** 새 릴리스가 서버에 올라가면 설정을 고치거나 명령을 돌리지 않아도 쌓이기 시작합니다. 단, 서버의 유닛에 기록 폴더가 있어야 하고 이것은 한 번의 재설치가 필요합니다 (바로 아래).
- **증권사 키가 없으면 아무것도 기록하지 않습니다.** 키가 없는 곳(개발 PC, CI)에서는 매매 루프가 증권사를 부르지 않는 것과 똑같이, 기록도 증권사를 부르지 않고 폴더도 만들지 않습니다.
- 기록 위치는 `/var/lib/stonk-worker/market-data`이고 형식은 [docs/minute-bar-format.md](minute-bar-format.md)입니다.
- 장중에는 매매 루프가 이미 조회한 현재가로 분봉을 만들어 적고(증권사 호출을 더하지 않음), 장이 끝나면 그날의 정확한 분봉을 증권사에서 받아 바꿔 놓습니다. 과거의 분봉은 장 밖 시간에 천천히 스스로 받습니다.
- 디스크가 차지 않게 보관 기간(기본 400일)과 용량 한도(기본 1,024MB)가 있습니다.
- 기록에 무슨 문제가 생겨도 매매 루프는 그대로 돕니다. 주문을 내는 코드는 기록 쪽에 없습니다.
- 쌓인 시세는 서버에서 명령 한 줄로 **묶음 파일 하나**로 만들고, 그 파일을 검증 도구가 받습니다. 파일을 어떻게 옮기는지는 이 저장소가 다루지 않습니다.

> **실제 시세는 이 저장소에 넣지 않습니다.** 공개 저장소이고, 증권사에서 받은 시세는 재배포할 수 있는 데이터가 아닙니다. 묶음 파일과 푼 폴더는 저장소 밖에 두십시오. `.gitignore`에 흔한 이름(`stonk-bars-*.tar.gz`, `market-data/` 등)을 막아 두었지만 그것만 믿지 마십시오. 저장소에는 가짜 시세 생성기와 시험 코드 안의 손으로 만든 작은 봉만 있습니다.

## 서버에서 한 번 해야 하는 일

매매 프로그램의 유닛(`stonk-worker.service`)은 파일 시스템 전체를 읽기 전용으로 봅니다. 기록을 하려면 쓸 수 있는 폴더가 하나 있어야 하고, 그것은 유닛 파일의 `StateDirectory=stonk-worker` 한 줄이 만듭니다 (`/var/lib/stonk-worker`, 매매 프로그램 계정 소유). 유닛 파일은 릴리스 묶음에 들어 있지 않고 `deploy/linux/install.sh`가 설치할 때만 바뀌므로, **이미 설치한 서버는 `install.sh`를 한 번 다시 돌리고 매매 프로그램을 재시작해야 합니다.** 절차는 [docs/server-setup.md의 "이미 설치한 서버"](server-setup.md#이미-설치한-서버)에 있습니다. 자동 업데이트의 새 기본값도 같은 재설치로 함께 반영됩니다.

순서는 상관없습니다. 새 릴리스가 재설치보다 먼저 올라가도 해가 없습니다.

| | 재설치 전 | 재설치하고 재시작한 뒤 |
| --- | --- | --- |
| `/var/lib/stonk-worker` | 없음 | 있음 (`stonk:stonk`, 0750). 그 아래 `market-data/minute/`, `market-data/state/` |
| 매매 프로그램 로그 (`journalctl -u stonk-worker`) | 경고 한 번: `Market data is NOT being recorded: the parent folder of '/var/lib/stonk-worker/market-data' does not exist. The trading loop is not affected. On the server this folder comes from StateDirectory=stonk-worker in stonk-worker.service: run deploy/linux/install.sh again and restart the worker (docs/server-setup.md).` | 정보 한 번: `Recording minute bars under /var/lib/stonk-worker/market-data (retention 400 days, cap 1024 MB, exact bars after close: True, backfill: True for 365 days).` |
| 매매 | 그대로 돕니다 | 그대로 돕니다 |
| 시세 | 쌓이지 않습니다 | 쌓입니다 |

경고는 같은 문제에 대해 한 번만 남깁니다 (주기마다 되풀이하지 않습니다). 키가 없으면 경고 대신 `Market data recording is idle: KIS credentials are not configured, so nothing is recorded.`가 한 번 남습니다.

## 기록 방법

분봉을 얻는 길은 둘입니다.

| | 5초마다 조회한 현재가를 모으기 | 증권사의 분봉 조회 |
| --- | --- | --- |
| 추가 호출 | 없음 (매매 루프가 이미 조회한 값) | 종목마다, 조회마다 |
| 시가·고가·저가·종가 | 근사. 조회 사이의 움직임을 놓쳐 고가와 저가가 좁아질 수 있음 | 증권사가 준 값 |
| 거래량 | 누적 거래량의 차이. 분의 경계가 조회 시각만큼 어긋남 | 증권사가 준 값 |
| 프로그램이 꺼져 있던 시간 | 비어 있음 | 나중에 받을 수 있음 |
| 과거의 날 | 받을 수 없음 | 받을 수 있음 (증권사가 보관하는 만큼) |
| 장중의 호출 한도 | 영향 없음 | 매매 루프와 나눠 씀 |

**둘을 때에 따라 나눠 씁니다.**

- **장중에는 모은 현재가로 적습니다.** 증권사 호출을 하나도 더하지 않으므로 매매 루프의 호출 한도를 건드리지 않습니다. 이 봉은 매매 규칙이 실전에서 받는 봉과 같은 것입니다. 파일의 출처는 `poll-aggregate`입니다.
- **장이 끝난 뒤 그날의 분봉을 증권사에서 받아 바꿔 놓습니다.** 검증에 쓸 시세는 정확해야 하고, 과거의 날을 받는 길과 같은 출처여야 하기 때문입니다. 파일의 출처는 `kis-minute-api`입니다. 바꾸면서 두 봉이 얼마나 다른지 로그 한 줄로 남깁니다 (아래 [서버에서 처음 돌릴 때 볼 것](#서버에서-처음-돌릴-때-볼-것)).
- 장이 끝난 뒤의 조회가 실패하면 그날은 `poll-aggregate` 파일이 남습니다. 다음 장 밖 시간에 과거 분봉 받기가 다시 시도합니다. 검증 도구는 어떤 출처의 파일을 읽었는지 결과에 적습니다.

증권사의 분봉 조회는 **장 시간에는 하지 않습니다.** 장 마감 뒤의 조회와 과거 분봉 받기 모두, 매매 루프가 장 시간이라고 보는 동안(`RiskGuard.IsMarketOpen`, 평일 09:00~15:30)에는 돌지 않습니다.

## 하루 동안 일어나는 일

| 때 | 하는 일 | 증권사 호출 |
| --- | --- | --- |
| 장중 (09:00~15:30) | 매매 루프가 분봉 하나를 완성할 때마다 기록기에 넘기고, 기록기가 그날의 파일을 다시 씁니다 (`poll-aggregate`). 거래가 없던 분은 적지 않습니다 | 더하지 않음 |
| 장 마감 10분 뒤부터 (15:40~) | 감시 종목과 그날 기록된 종목의 정확한 분봉을 받아 파일을 바꿉니다 (`kis-minute-api`). 종목 하나에 조회 13번쯤 | 종목당 13번쯤, 1초에 한 번 |
| 그 뒤의 장 밖 시간 | 감시 종목의 과거 분봉 가운데 아직 없는 날을 최근 날부터 받습니다. 기본은 365일 전까지 | 종목·날 하나에 4번쯤, 1초에 한 번 |
| 하루에 한 번 | 보관 기간이 지난 날과 용량 한도를 넘긴 가장 오래된 날을 지웁니다 | 없음 |

- **과거 분봉은 스스로, 이어서 받습니다.** 프로그램이 시작하면 없는 날의 목록을 만들고, 장 밖 시간에만 하나씩 받습니다. 받은 날은 파일이 곧 기록이고, 증권사가 봉을 주지 않은 날(휴장일, 보관 기간 밖)은 `state/backfill.json`에 적어 다시 묻지 않습니다. 중간에 프로그램이 교체되거나 꺼져도 다음에 남은 것부터 이어 갑니다.
- **천천히 받습니다.** 조회 사이의 간격은 `Kis:MinuteBarRequestInterval`(기본 1초)입니다. 감시 종목 30개의 1년 치는 조회 3만 번쯤이고, 장 밖 시간으로 8~9시간입니다. 첫날 밤에 대부분 끝나고, 그 뒤로는 새로 감시 종목에 들어온 종목의 과거만 받습니다.
- **실패하면 물러났다가 다시 합니다.** 1, 2, 4, …분으로 늘려 최대 60분을 쉬고 다시 시도합니다. 실패한 종목·날은 줄의 뒤로 가므로 한 건이 나머지를 막지 않습니다. 실패할 때마다 경고 한 줄이 남습니다: `Fetching minute bars failed (N in a row): … Trying again in M minutes. The trading loop is not affected.`
- 주말은 묻지 않고 건너뜁니다. 공휴일은 모르므로 한 번 물어보고, 봉이 없으면 적어 둡니다.
- 거래가 없던 분을 적지 않으므로, 가격이 움직이지 않는 공휴일에는 장중 파일이 생기지 않습니다.

## 감시 종목과 피드

기록하는 종목은 매매 루프가 보는 종목과 같습니다: 말파이트 피드의 상위 종목(`MalphiteFeed:TopN`, 기본 30), 피드가 없거나 틀리면 `Worker:WatchSymbols`(기본 `005930` 한 종목).

**피드가 서버에 있어야 감시 종목 전체의 시세가 기록됩니다.** 피드 파일이 서버의 피드 경로에 없으면 기본 종목 하나만 기록되고, 과거 분봉도 그 한 종목만 받습니다. 피드는 뮤즈가 서버의 피드 경로로 보냅니다 (보내는 쪽은 이 저장소 밖입니다. 받는 쪽의 조건은 [docs/server-setup.md의 "말파이트 피드"](server-setup.md#말파이트-피드)).

피드의 종목이 바뀌면 새로 들어온 종목은 그때부터 기록되고 과거 분봉도 받기 시작합니다. 빠진 종목은 더 기록하지 않지만 이미 쌓인 파일은 보관 기간까지 남습니다.

검증할 때의 주의: 오늘의 감시 종목으로 과거 분봉을 받아 돌리면, 그 종목들이 그때도 상위였는지는 알 수 없습니다. [docs/backtest.md의 "감시 종목"](backtest.md#감시-종목)을 보십시오. 날마다의 피드를 함께 모아 두면(`--feed-history`) 이 문제가 줄어듭니다.

## 폴더와 설정

```text
/var/lib/stonk-worker/               # systemd가 만드는 매매 프로그램의 상태 폴더 (StateDirectory)
└── market-data/                     # MarketData:DataDirectory
    ├── minute/                      # 분봉 파일. 묶음에는 이 안의 것만 들어갑니다
    │   ├── 2026-12-16/
    │   │   ├── 005930.csv
    │   │   └── 000660.csv
    │   └── 2026-12-17/
    │       └── 005930.csv
    └── state/
        └── backfill.json            # 과거 분봉을 물었는데 봉이 없던 종목·날
```

매매 프로그램은 `market-data`의 부모 폴더(`/var/lib/stonk-worker`)를 스스로 만들지 않습니다. 그 폴더가 없는 곳에서는 어디에도 아무것도 만들지 않고 경고만 남깁니다.

설정은 `appsettings.json`의 `MarketData` 항목이고, 서버에서는 `/etc/stonk/stonk.env`에 `MarketData__RetentionDays=200`처럼 넣어 바꿉니다. 기본값을 쓸 때는 아무것도 넣지 않아도 됩니다.

| 설정 | 기본값 | 뜻 |
| --- | --- | --- |
| `MarketData:Enabled` | `true` | 기록을 켭니다. 키가 없으면 켜져 있어도 기록하지 않습니다 |
| `MarketData:DataDirectory` | `/var/lib/stonk-worker/market-data` | 기록 위치 |
| `MarketData:RetentionDays` | `400` | 이보다 오래된 날을 지웁니다. `0`이면 지우지 않습니다 |
| `MarketData:MaxTotalMegabytes` | `1024` | 분봉 파일의 합이 이를 넘으면 가장 오래된 날부터 지웁니다. `0`이면 한도가 없습니다 |
| `MarketData:MinFreeMegabytes` | `200` | 디스크의 빈 공간이 이보다 적으면 쓰지 않습니다 (경고는 하루에 한 번) |
| `MarketData:ExactBarsAfterClose` | `true` | 장 마감 뒤 그날의 분봉을 증권사에서 받아 바꿉니다 |
| `MarketData:AfterCloseDelayMinutes` | `10` | 장 마감 뒤 몇 분을 기다렸다 받을지 |
| `MarketData:BackfillEnabled` | `true` | 과거 분봉을 스스로 받습니다 |
| `MarketData:BackfillDays` | `365` | 며칠 전까지 받을지 |
| `Kis:MinuteBarRequestInterval` | `00:00:01` | 분봉 조회 사이의 간격 |

용량의 어림: 파일 하나(종목 하나의 하루)가 15KB쯤입니다. 종목 30개면 하루 0.5MB, 1년 110MB쯤입니다. 기본 한도 1,024MB는 그 여러 배입니다.

- 오늘의 폴더는 한도를 넘어도 지우지 않습니다.
- 과거 분봉 받기는 보관 기간 밖의 날을 받지 않고, 용량 한도 때문에 지운 날을 다시 받지 않습니다 (받고 지우기를 되풀이하지 않게).
- 지우는 것은 분봉 폴더 바로 아래의 날짜 이름 폴더와, 쓰다 만 임시 파일(한 시간이 지난 것)뿐입니다.

## 매매를 막지 않는다는 것

- 매매 루프가 하는 일은 완성된 봉을 기록기의 줄에 넣는 것 하나입니다. 디스크에 쓰지 않고, 기다리지 않고, 예외를 내지 않습니다. 줄이 가득 차면(2만 개) 새 봉을 버리고 셉니다.
- 파일을 쓰고 증권사에서 분봉을 받는 일은 매매 루프와 다른 작업(`MarketDataHostedService`)이 합니다. 거기서 나는 오류는 모두 로그 한 줄로 끝나고 프로그램을 멈추지 않습니다.
- 기록 쪽이 증권사에 하는 호출은 시세 조회 둘(당일 분봉, 과거 분봉)뿐입니다. 계좌를 조회하거나 주문을 내는 코드가 없습니다.
- 파일은 임시 파일에 다 쓴 뒤 이름을 바꿔 놓으므로, 쓰다가 프로그램이 죽어도 파일이 반쯤 쓰인 채 남지 않습니다.
- 장중에 프로그램이 다시 시작해도(자동 업데이트의 교체 포함) 그날 아침에 적은 봉은 남습니다. 다시 시작한 뒤의 봉을 거기에 이어 적습니다. 꺼져 있던 동안의 분은 비고, 장 마감 뒤 정확한 분봉으로 바꿀 때 채워집니다.
- 안전 기본값(모의투자, DryRun, 킬 스위치, 한도)과 주문 경로는 건드리지 않았습니다.

## 사람이 돌리는 명령

매매 프로그램이 위의 일을 스스로 하므로 평소에는 돌릴 일이 없습니다. 확인하거나, 묶음을 만들거나, 어떤 날을 다시 받고 싶을 때 씁니다. 세 명령 모두 매매 루프를 시작하지 않고 주문을 내는 코드가 없습니다.

```bash
# 무엇이 쌓였는지 (파일만 읽습니다)
sudo /opt/stonk/current/Stonk.Worker market-data status

# 묶음 만들기 (파일만 읽습니다)
sudo /opt/stonk/current/Stonk.Worker market-data export \
  --from 2026-12-01 --to 2026-12-17 --out /tmp/stonk-bars-2026-12-01_2026-12-17.tar.gz

# 도움말
/opt/stonk/current/Stonk.Worker market-data --help
```

`status`가 보여 주는 것의 예:

```text
시세 기록 폴더: /var/lib/stonk-worker/market-data
기록 설정: 켜짐, 보관 400일, 용량 한도 1024MB, 장 마감 뒤 정확한 분봉 받음, 과거 분봉 365일 전까지 받음
증권사 키: 없음 (키가 없으면 아무것도 기록하지 않습니다)
기록된 날: 2일 (2026-12-15 ~ 2026-12-16), 파일 3개, 0.0MB
출처별 파일 수: kis-minute-api 2, poll-aggregate 1
가장 최근 날 2026-12-16: 종목 1개
과거 분봉을 물었는데 봉이 없던 종목-일: 0
```

위처럼 `sudo`로 직접 돌리면 "증권사 키: 없음"이 나옵니다. 키는 systemd가 매매 프로그램에만 넘기는 환경 파일에 있고, 직접 돌린 명령에는 넘어가지 않기 때문입니다. 매매 프로그램이 키를 받았는지는 그 로그로 확인하십시오.

분봉을 손으로 받기 (`fetch`)는 증권사 키가 필요하므로 매매 프로그램과 같은 계정과 환경 파일로 돌려야 합니다. 아래 명령은 **서버에서 돌려 보지 않았습니다.** 처음 돌릴 때 확인이 필요합니다.

```bash
sudo systemd-run --pty --wait --collect --uid=stonk --gid=stonk \
  -p EnvironmentFile=/etc/stonk/stonk.env \
  --working-directory=/opt/stonk/current \
  /opt/stonk/current/Stonk.Worker market-data fetch --from 2026-12-10 --to 2026-12-16
```

- 기본은 오늘까지 7일, 감시 종목 전체입니다. `--symbols 005930,000660`으로 종목을 고릅니다.
- 이미 정확한 분봉이 있는 날은 건너뜁니다. `--overwrite`로 다시 받습니다.
- 장 시간에는 돌지 않고 멈춥니다. `--allow-market-hours`로 풀 수 있지만, 매매 루프와 호출 한도를 나눠 쓰게 됩니다.
- 이 명령은 접근 토큰을 따로 받습니다. 증권사는 토큰을 1분에 한 번 발급한다고 적고 있으므로, 매매 프로그램이 막 시작한 직후에는 실패할 수 있습니다. 새 토큰을 받으면 매매 프로그램이 쓰던 토큰이 어떻게 되는지는 공식 자료에서 확인하지 못했습니다. 그래서 이 명령은 꼭 필요할 때만, 장 밖에서 쓰십시오.

## 묶음으로 내보내고 가져오기

서버와 검증하는 곳 사이의 경계는 **묶음 파일 하나**입니다. 파일을 옮기는 방법(복사, 올리기)은 이 저장소에 없고, 나중에 다른 방법이 더해져도 이 경계는 그대로입니다.

### 묶음에 든 것

gzip으로 압축한 tar 파일이고, 안에는 두 가지뿐입니다.

```text
bars/2026-12-16/005930.csv      # 분봉 파일 (docs/minute-bar-format.md), 서버의 것 그대로
bars/2026-12-16/000660.csv
...
manifest.json                   # 무엇이 들었는지의 목록
```

`manifest.json`에는 고른 날짜 범위, 실제로 든 첫날과 끝날, 날 수, 종목 수, 파일 수, 봉 수, 출처들, 그리고 파일마다의 경로·종목·날짜·출처·봉 수·크기·SHA-256이 들어 있습니다.

**키, 계좌, 주문 기록은 묶음에 들어갈 수 없습니다.** 내보내기는 분봉 폴더에서 날짜 이름 폴더 아래의 종목 코드 이름 파일만 읽고, 하나하나가 분봉 형식에 맞는지 확인한 뒤에 넣습니다. 그 밖의 파일은 그 폴더에 있어도 읽지 않습니다 (시험이 확인합니다). 가져오기는 반대로, 위 두 가지 꼴이 아닌 항목이 하나라도 있는 묶음을 거절합니다.

### 내보내기 (서버에서)

```bash
sudo /opt/stonk/current/Stonk.Worker market-data export --from 2026-12-01 --to 2026-12-17 --out /tmp/stonk-bars.tar.gz
```

```text
묶음: /tmp/stonk-bars.tar.gz
  날짜 13일 (2026-12-01 ~ 2026-12-17), 종목 30개, 파일 390개, 봉 148590개
  출처: kis-minute-api
  묶음에는 시세 파일과 그 목록(manifest.json)만 들어 있습니다. 키, 계좌, 주문 기록은 들어가지 않습니다.
```

(숫자는 예입니다.) `--out`을 빼면 지금 폴더에 `stonk-bars-<from>_<to>.tar.gz`로 씁니다. 묶음은 임시 이름으로 다 쓴 뒤 제 이름을 얻으므로, 그 이름의 파일이 있으면 온전한 것입니다. 형식에 맞지 않는 분봉 파일이 있으면 묶음을 만들지 않고 그 파일을 알리며 멈춥니다.

### 가져오기 (검증하는 곳에서)

검증 도구의 `--data`에 묶음 파일을 그대로 줍니다. 위치는 옵션으로만 받고 코드에 박혀 있지 않습니다.

```bash
# 먼저 온전한지만 확인
dotnet run --project src/Stonk.Backtest.Cli -- verify-bundle --bundle <받은 묶음 파일>

# 묶음으로 바로 돌리기
dotnet run --project src/Stonk.Backtest.Cli -- run \
  --data <받은 묶음 파일> --out <결과 폴더> --strategy <규칙 이름> --cash <시작 금액>
```

```text
묶음 확인: 날짜 13일 (2026-12-01 ~ 2026-12-17), 종목 30개, 파일 390개, 봉 148590개. 빠지거나 깨진 파일이 없고 해시가 모두 맞습니다.
```

`--data`가 받는 것은 셋입니다.

| 준 것 | 하는 일 |
| --- | --- |
| 묶음 파일 (`.tar.gz`) | 임시 폴더에 풀고, 목록과 견주어 확인하고, 돌린 뒤 임시 폴더를 지웁니다 |
| 묶음을 푼 폴더 (`manifest.json`이 있는 폴더) | 목록과 견주어 확인하고 그 안의 `bars/`로 돌립니다 |
| 그냥 시세 폴더 (`YYYY-MM-DD/<종목>.csv`) | 확인할 목록이 없으므로 그대로 돌립니다 |

확인하는 것: 목록의 파일이 모두 있는지, 크기와 SHA-256이 맞는지, 목록에 없는 파일이 없는지, 파일마다 형식이 맞고 종목과 날짜가 경로와 같은지, 합계(날 수, 종목 수, 파일 수, 봉 수)가 맞는지. 하나라도 어긋나면 돌리지 않고 멈춥니다 (끝 코드 1). 전송 중에 잘린 파일도 여기서 걸립니다.

여러 묶음을 한 폴더에 합쳐 쓰려면 각각을 풀어 `bars/` 아래의 날짜 폴더를 한 시세 폴더로 모으면 됩니다 (그러면 목록이 없는 "그냥 시세 폴더"가 됩니다).

## 증권사 공식 자료로 확인한 것과 못 한 것

출처는 한국투자증권의 공식 예제 저장소 <https://github.com/koreainvestment/open-trading-api> 입니다 (2026-12-17에 읽음). 읽은 파일: `examples_llm/domestic_stock/inquire_time_itemchartprice/`와 `inquire_time_dailychartprice/`의 예제와 그 `chk_*.py`, `examples_user/domestic_stock/domestic_stock_functions.py`, `examples_llm/kis_auth.py`, `README.md`. KIS Developers 포털의 API 문서 본문은 이 작업 환경에서 읽지 못했습니다.

확인한 것 (예제의 설명문과 코드에 적혀 있음):

| | 주식당일분봉조회 | 주식일별분봉조회 |
| --- | --- | --- |
| 경로 (GET) | `/uapi/domestic-stock/v1/quotations/inquire-time-itemchartprice` | `/uapi/domestic-stock/v1/quotations/inquire-time-dailychartprice` |
| TR ID | `FHKST03010200` ("실전/모의 동일") | `FHKST03010230` |
| 한 번에 | "실전계좌/모의계좌의 경우, 한 번의 호출에 최대 30건" | "실전계좌의 경우, 한 번의 호출에 최대 120건" |
| 범위 | "당일 분봉 데이터만 제공됩니다. (전일자 분봉 미제공)" | "당사 서버에서 보관하고 있는 만큼의 데이터만 … (최대 1년 분봉 보관)" |
| 요청 값 | `FID_COND_MRKT_DIV_CODE`(J), `FID_INPUT_ISCD`, `FID_INPUT_HOUR_1`, `FID_PW_DATA_INCU_YN`, `FID_ETC_CLS_CODE` | 위에 더해 `FID_INPUT_DATE_1`, `FID_FAKE_TICK_INCU_YN` |
| 응답의 봉 | `stck_bsop_date`(영업일자), `stck_cntg_hour`(체결시간), `stck_oprc`(시가), `stck_hgpr`(최고가), `stck_lwpr`(최저가), `stck_prpr`(현재가), `cntg_vol`(체결 거래량) | 같음 |

- 당일분봉조회는 시각에 미래를 넣으면 현재가로 조회된다고 적혀 있습니다. 그래서 이 코드는 장이 끝난 뒤에만 그날의 분봉을 받습니다.
- 당일분봉조회의 첫 줄(진행 중인 분)의 체결량은 그 분의 첫 체결 전까지 앞 분의 값이 보인다고 적혀 있습니다. 이 코드는 진행 중인 분의 봉을 버립니다.
- 접근 토큰은 "1분당 1회 발급"이라고 적혀 있습니다.
- 호출 한도: "모의투자 계좌는 REST API 호출 제한이 낮습니다"와 한도를 넘었을 때의 오류 코드(`EGW00201`)만 적혀 있습니다. **초당 몇 건인지는 읽은 자료에 없습니다.** 공식 예제는 호출 사이에 0.1초를 쉽니다 (실전 0.05초, 모의 0.5초를 뜻한 것으로 보이는 코드가 있습니다). 이 코드의 기본 간격 1초는 그보다 느립니다.

확인하지 못한 것 (**서버에서 처음 돌려 봐야 압니다**):

1. **모의투자 키로 과거 분봉(일별분봉조회)이 되는지.** 설명문은 실전계좌만 말하고, 된다는 말도 안 된다는 말도 없습니다. 안 되면 과거 분봉은 받지 못하고, 장 밖 시간에 길어야 한 시간에 한 번 시도했다가 물러나는 경고가 남습니다. 그 경우 `MarketData__BackfillEnabled=false`로 끄십시오. 장중 기록과 장 마감 뒤 그날의 분봉은 모의투자 키로도 됩니다 (당일분봉조회는 "실전/모의 동일"로 적혀 있습니다).
2. **더 오래된 쪽의 봉을 받는 방법.** 예제에는 이어 받는 법이 없습니다. 이 코드는 응답이 `FID_INPUT_HOUR_1` 이전의 봉을 최근 것부터 준다고 보고, 받은 것 가운데 가장 이른 봉의 1분 앞을 다음 시각으로 넣어 09:00까지 내려갑니다. 응답이 뒤로 가지 않으면 그 자리에서 멈춥니다 (같은 것을 끝없이 묻지 않습니다).
3. **봉의 시각이 그 분의 시작인지 끝인지.** `stck_cntg_hour`가 `090000`인 봉이 09:00:00~09:00:59인지 그 앞 1분인지 적혀 있지 않습니다. 이 코드는 시작으로 봅니다. 장 마감 뒤 바꿀 때 남기는 비교 로그로 확인할 수 있습니다 (아래).
4. **장 시작 직후와 마감 동시호가 구간(15:20~15:30)의 봉이 어떻게 오는지**, 거래가 없던 분에도 봉이 오는지.
5. **휴장일을 물으면 무엇이 오는지.** 이 코드는 응답 줄의 영업일자가 물은 날짜와 다르면 버리므로, 앞 영업일의 봉이 와도 그날의 봉으로 적지 않습니다.
6. `FID_PW_DATA_INCU_YN`의 정확한 뜻. 예제대로 당일은 `Y`, 과거는 `N`을 넣습니다.
7. 실제 호출 한도의 숫자와, 감시 종목 30개에서 매매 루프의 5초 주기 조회(주기마다 31번)가 모의투자의 한도 안에 드는지. 이것은 이번 변경과 무관하게 이미 있던 물음입니다.

## 서버에서 처음 돌릴 때 볼 것

이 저장소의 검사는 증권사에 접속하지 않습니다 (응답은 가짜로 시험합니다). 아래는 서버에서 뮤즈나 대표가 처음 확인할 것입니다.

1. **재설치와 재시작 뒤** (`journalctl -u stonk-worker -n 50 --no-pager`): `Recording minute bars under /var/lib/stonk-worker/market-data …` 줄이 한 번 보입니다. 경고(`Market data is NOT being recorded`)가 보이면 유닛이 아직 예전 것입니다.

   ```bash
   systemctl cat stonk-worker | grep StateDirectory      # StateDirectory=stonk-worker
   sudo ls -ld /var/lib/stonk-worker                     # drwxr-x--- stonk stonk
   ```

2. **장중, 몇 분 뒤**: 그날의 파일이 생깁니다.

   ```bash
   sudo ls /var/lib/stonk-worker/market-data/minute/$(TZ=Asia/Seoul date +%F)/
   sudo head -n 4 /var/lib/stonk-worker/market-data/minute/$(TZ=Asia/Seoul date +%F)/005930.csv
   ```

   첫 줄에 `source=poll-aggregate`가 있고, 분마다 한 줄씩 늘어납니다. 피드가 서버에 없으면 `005930` 하나만 있습니다.

3. **15:40 뒤** (`journalctl -u stonk-worker --since 15:35 | grep "exact minute bars"`): 종목마다 한 줄씩 보입니다.

   ```text
   Stored exact minute bars for 005930 on 12/16/2026: 381 bars (09:00-15:30). Against the poll-sampled bars: polled=379 exact=381 common=379 sameClose=371 sameHighLow=302 largestCloseGap=100 polledVolume=… exactVolume=… sameCloseIfExactOneMinuteEarlier=12 sameCloseIfExactOneMinuteLater=9
   ```

   (숫자는 지어낸 예입니다.) 여기서 볼 것:
   - 봉의 수와 첫 봉·끝 봉의 시각. 위 4번(동시호가 구간)의 답입니다.
   - `sameClose`가 `common`에 가까운지. 가깝다면 봉의 시각을 "분의 시작"으로 본 것이 맞습니다. `sameCloseIfExactOneMinuteEarlier`나 `…Later`가 훨씬 크면 증권사는 봉을 다르게 찍는 것이고, 코드를 고쳐야 합니다 (위 3번).
   - `sameHighLow`와 거래량의 차이. 실전에서 규칙이 받는 봉(5초 표본)이 정확한 봉과 얼마나 다른지입니다.
   - 파일의 첫 줄이 `source=kis-minute-api`로 바뀌었는지.

4. **그날 밤**: `Backfill of past minute bars: N symbol-day(s) to fetch …`가 보이고, 100건마다 진행 줄이, 끝나면 `Backfill of past minute bars is complete`가 보입니다. `Fetching minute bars failed`가 되풀이되면 그 메시지의 증권사 오류 코드를 보십시오 (위 1번과 7번).

5. **다음 날**: `sudo /opt/stonk/current/Stonk.Worker market-data status`로 날 수, 파일 수, 출처별 수를 봅니다.

6. **묶음**: `export`로 며칠 치를 묶어 검증하는 곳으로 가져가 `verify-bundle`을 돌립니다.
