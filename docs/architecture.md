# 전체 흐름도

소스 코드가 서버에서 돌기까지, 말파이트의 결과가 매매 프로그램에 들어가기까지, 매매 프로그램이 한 주기에 하는 일을 그림으로 정리한다. 그림은 **지금 이 저장소의 코드가 실제로 하는 것**을 그린다.

범례 (두 그림 공통):

| 모양 | 뜻 |
| --- | --- |
| 실선 화살표 | 이 저장소의 코드나 워크플로가 실제로 하는 것 |
| 점선 화살표 | 이 저장소의 코드가 하지 않는 것: 저장소 밖에서 사람이나 다른 프로그램이 하는 것, 또는 아직 없는 것 (아래 "아직 없는 것 / 정해지지 않은 것") |
| 회색 상자 "저장소 밖" | 이 저장소 밖에서 일어나는 일. 이 저장소의 코드로는 확인할 수 없다 |

## 1. 전체 흐름

```mermaid
flowchart LR
    subgraph DEV["개발 PC"]
        code["소스 코드 수정"]
        backtest["검증 도구<br/>과거 분봉으로 매매 규칙을 돌려 봄<br/>(증권사 접속 없음)"]
    end

    subgraph GH["GitHub"]
        pr["풀 리퀘스트<br/>검사: CI, Deploy scripts, Release(묶기만)"]
        main["main 병합<br/>검사만 다시 돎<br/>병합만으로는 서버에 가지 않음"]
        tag["v* 태그 푸시<br/>(사람이 직접)"]
        wf["릴리스 워크플로<br/>빌드, 시험, 묶기"]
        rel["GitHub 릴리스<br/>linux-x64, linux-arm64 묶음, 체크섬"]
    end

    subgraph EXT["저장소 밖"]
        malphite["말파이트<br/>(뮤즈 PC)"]
        gdoc["문서<br/>(구글 드라이브)"]
    end

    subgraph SRV["서버 (Oracle Cloud, 리눅스)"]
        updater["자동 업데이트 스크립트 stonk-update<br/>15분마다 최신 릴리스 확인<br/>기본: 장중에도 바로 교체<br/>(교체 금지 시간은 서버 설정으로 켜는 선택 기능)<br/>재시작 뒤 확인, 실패하면 되돌림"]
        worker["매매 프로그램<br/>stonk-worker"]
        feed["피드 파일<br/>/var/lib/stonk/feeds/magic-formula/latest.json"]
        bars["시세 기록 (분봉)<br/>/var/lib/stonk-worker/market-data"]
    end

    muse["뮤즈<br/>서버 처음 설치, 관리"]
    kis["한국투자증권 API<br/>(기본: 모의투자 + DryRun)"]

    code --> pr --> main
    main --> tag --> wf --> rel
    updater -- "당겨 옴 (pull)" --> rel
    updater -- "교체, 재시작" --> worker
    malphite --> gdoc
    muse -. "JSON 피드를 서버로 보냄<br/>(저장소 밖)" .-> feed
    feed -- "읽기" --> worker
    worker <-- "시세, 잔고, 주문" --> kis
    worker -- "분봉 기록<br/>(장 마감 뒤와 장 밖에 정확한 분봉을 받음)" --> bars
    bars -. "명령 한 줄로 묶음 파일 하나를 만들고<br/>사람이 옮김 (옮기는 것은 저장소 밖)" .-> backtest
    muse -- "설치·관리" --> SRV

    classDef outside fill:#eeeeee,stroke:#999999,color:#333333
    class malphite,gdoc outside
```

- **병합만으로는 서버에 가지 않는다.** 릴리스는 태그를 찍을 때만 낸다. `main`에 병합하면 CI와 Deploy scripts 검사만 돈다. 사람이 `main`의 커밋에 `v*` 태그를 푸시해야 릴리스 워크플로(`.github/workflows/release.yml`)가 빌드, 시험, 묶기를 하고 GitHub 릴리스를 만든다. 프리릴리스(`v1.2.3-rc.1` 같은 태그)는 서버가 당겨 가지 않는다. 자세한 것은 [release.md](release.md).
- **서버 교체는 서버의 자동 업데이트 스크립트가 스스로 받아 온다 (pull).** GitHub도 뮤즈도 서버에 새 버전을 밀어 넣지 않는다. 뮤즈는 서버를 처음 설치하고(`deploy/linux/install.sh`) 관리한다. 서버의 `stonk-update.timer`가 15분마다 `stonk-update`를 실행하고, 이 스크립트가 최신 정식 릴리스를 받아 체크섬을 확인한 뒤 교체한다. 기본은 장중에도 바로 교체한다. 교체는 매매 프로그램의 재시작이고, 지금 매매 프로그램은 중복 주문 방지 기록을 메모리에만 두므로 재시작하면 잊는다. 교체 금지 시간은 서버 설정(`/etc/stonk-updater/updater.conf`의 `STONK_BLACKOUT_DAYS`, 예: 평일 08:30~15:40)으로 켜는 선택 기능이고, 켜면 그 시간에는 받아 두기만 하고 끝난 뒤 바꾼다. 재시작 뒤 워커가 시작 로그를 남기고 일정 시간 살아 있지 않으면 직전 버전으로 되돌린다. 기본값은 사람 승인 없이 자동 교체(`STONK_APPROVAL=none`)다. 설치와 운영은 [server-setup.md](server-setup.md).
- **피드는 뮤즈가 서버의 피드 경로로 보낸다** (소유자 결정, 2026-12-17). 보내는 쪽은 이 저장소 밖이라 여기에 코드가 없다. 서버가 받는 조건(경로, `stonk-feed` 그룹, 임시 이름으로 쓴 뒤 이름 바꾸기, 형식)은 [server-setup.md](server-setup.md#말파이트-피드)에 있다.
- **매매 프로그램은 서버의 로컬 피드 파일만 읽는다.** 경로는 `MalphiteFeed:FeedFilePath`(환경변수 `MALPHITE_FEED_PATH`)이고, 서버에서는 `stonk.env`가 `/var/lib/stonk/feeds/magic-formula/latest.json`으로 정한다. 구글 드라이브에서 읽는 코드는 없다. 파일이 없거나 형식이 틀리면 `Worker:WatchSymbols`(기본 `005930`)로 대신한다. 피드 형식은 [malphite-feed-spec.md](malphite-feed-spec.md).
- **시세 기록**: 매매 프로그램은 감시 종목의 분봉을 서버의 `/var/lib/stonk-worker/market-data`에 쌓는다. 기본으로 켜져 있고, 증권사 키가 없으면 아무것도 기록하지 않는다. 장중에는 이미 조회한 현재가로 만든 분봉을 적고(증권사 호출을 더하지 않음), 장이 끝난 뒤 그날의 정확한 분봉을, 장 밖 시간에 과거의 분봉을 증권사에서 받는다. 이 폴더는 유닛의 `StateDirectory`가 만들므로 이미 설치한 서버는 `install.sh`를 한 번 다시 돌려야 쌓이기 시작한다. 쌓인 시세는 서버에서 명령 한 줄로 묶음 파일 하나로 만들고, 그 파일을 사람이 검증하는 곳으로 옮긴다. 옮기는 방법은 이 저장소에 없다. 자세한 것은 [market-data.md](market-data.md).
- **증권사 API**: 기본값은 모의투자(`Kis:IsPaper=true`)와 `Kis:DryRun=true`다. DryRun이면 주문 요청을 보내지 않고 로컬에서 흉내 낸 결과만 돌려준다.

## 2. 매매 프로그램의 한 주기

`src/Stonk.Worker/Services/TradingHostedService.cs`의 루프다.

```mermaid
flowchart TD
    start(["주기 시작"]) --> open{"장 시간인가?<br/>평일 09:00~15:30 (Asia/Seoul)<br/>공휴일은 모름"}
    open -- "아니오" --> waitClosed["60초 기다림<br/>(Worker:ClosedMarketPollIntervalSeconds)"] --> start
    open -- "예" --> watch["감시 종목 읽기<br/>피드 상위 30개 (MalphiteFeed:TopN)<br/>피드가 없거나 틀리면 Worker:WatchSymbols"]
    watch --> cred{"증권사 키와<br/>계좌가 설정됐나?"}
    cred -- "아니오" --> waitOpen
    cred -- "예" --> balance["잔고 조회"]
    balance --> each["종목마다"]
    each --> quote["현재가 조회"]
    quote --> bar{"현재가를 그 종목의 분봉에 모음<br/>분봉 하나가 완성됐나?<br/>(다음 분의 현재가가 처음 들어옴)"}
    bar -- "아니오" --> next
    bar -- "예" --> record["완성된 분봉을 기록기에 넘김<br/>(줄에 넣기만 함. 파일은 다른 작업이 씀)"]
    record --> strategy["전략: 마법공식 상위 종목 안에서 장중 단타<br/>입력: 그날의 완성된 분봉들과 잔고<br/>(규칙 미정. 지금은 신호를 내지 않는<br/>자리 표시 전략 NoOpIntradayStrategy)"]
    strategy -- "신호 없음" --> next{"다음 종목?"}
    strategy -- "신호 있음" --> journalSignal["신호 기록"]
    journalSignal --> risk{"리스크 가드<br/>킬 스위치, 장 시간, 매수 마감 15:10,<br/>1회 주문 한도, 일일 손실 한도, 중복 주문"}
    risk -- "거부" --> journalReject["거부 기록"] --> next
    risk -- "허용" --> order["주문<br/>DryRun이면 보내지 않고 흉내만"]
    order --> journalOrder["주문 결과 기록"] --> next
    next -- "예" --> each
    next -- "아니오" --> waitOpen["5초 기다림<br/>(Worker:PollIntervalSeconds)"]
    waitOpen --> start
```

- 주기: 장중 5초(`Worker:PollIntervalSeconds`), 장 밖 60초(`Worker:ClosedMarketPollIntervalSeconds`). 기본값은 `src/Stonk.Worker/WorkerOptions.cs`와 `appsettings.json`에 있다. 한 주기에서 예외가 나면 기록하고 `max(5초, 장중 주기)`만큼 기다린 뒤 계속한다.
- 장 시간 판단(`RiskGuard.IsMarketOpen`)은 요일과 시각만 본다. 공휴일은 모른다.
- 감시 종목: 피드 파일이 바뀌거나 날짜가 바뀌면 다시 읽는다. `asOfDate`가 5일(`MalphiteFeed:MaxStaleDays`)보다 오래되면 경고한다.
- 증권사 키나 계좌가 비어 있으면 증권사 호출 없이 그 주기를 건너뛴다.
- 전략은 주기마다가 아니라 **그 종목의 분봉 하나가 완성될 때 한 번** 불린다. 5초마다 조회한 현재가를 메모리에서 분봉으로 모으고(`QuoteMinuteBarAggregator`), 다음 분의 현재가가 처음 들어오면 앞의 분봉이 완성된 것으로 본다. 전략이 받는 것은 그날의 완성된 분봉들, 당일 시가·고가·저가·거래량, 잔고와 보유다(`StrategyContext`). 검증 도구가 같은 입력을 같은 코드로 만들어 같은 규칙을 과거 시세에 돌린다. 이 분봉은 5초 표본으로 만든 근사이고, 프로그램이 장중에 다시 시작하면 그 전의 분봉은 모른다. 자세한 것은 [backtest.md](backtest.md).
- 기록: 완성된 분봉은 전략을 부르기 전에 기록기의 줄에 들어간다. 매매 루프는 디스크에 쓰지 않고 기다리지도 않는다. 파일을 쓰는 일, 장 마감 뒤와 장 밖에 증권사에서 분봉을 받는 일은 따로 도는 작업(`MarketDataHostedService`)이 하고, 거기서 나는 오류는 매매 루프에 닿지 않는다. 자세한 것은 [market-data.md](market-data.md).
- 전략: 방향은 "마법공식 상위 종목 안에서 장중 단타"이고 구체적인 규칙은 아직 정하지 않았다. 지금 연결된 전략은 자리 표시용 `NoOpIntradayStrategy`(`src/Stonk.Worker/Program.cs`)이고 언제나 "신호 없음"을 돌려준다. 그래서 지금은 주문이 나가지 않는다. 신호 기록, 리스크 가드, 주문, 주문 기록의 경로는 코드에 있다.
- 기록: `LoggingTradeJournal`이 로그로 남긴다 (서버에서는 `journalctl -u stonk-worker`).
- 리스크 가드의 항목과 기본값은 [README의 안전 기본값](../README.md#안전-기본값-safety-defaults).

## 아직 없는 것 / 정해지지 않은 것

- **피드를 서버로 보내기**: 방식은 정해졌다. 뮤즈가 JSON 피드를 서버의 피드 경로로 보낸다 (소유자 결정, 2026-12-17). 보내는 쪽 구현은 이 저장소 밖이라 여기서는 확인할 수 없다. 매매 프로그램은 서버의 로컬 파일만 읽는다. 피드가 서버에 오기 전까지 매매 프로그램은 기본 종목(`Worker:WatchSymbols`) 하나만 보고, 시세도 그 종목만 기록한다.
- **말파이트가 구글 드라이브에 올리는 문서**: 이 저장소 밖의 일이라 이 저장소의 코드로는 확인할 수 없다. 그 문서가 [malphite-feed-spec.md](malphite-feed-spec.md)의 JSON 피드와 같은 것인지도 이 저장소에는 적혀 있지 않다.
- **매매 규칙**: 방향은 "마법공식 상위 종목 안에서 장중 단타"다. 구체적인 매수·매도 규칙은 정하지 않았고 코드도 없다. 지금 연결된 전략(`NoOpIntradayStrategy`)은 신호를 내지 않는다. 규칙을 과거 분봉으로 재는 검증 틀([backtest.md](backtest.md))과 검증에 쓸 시세를 서버가 모으는 것([market-data.md](market-data.md))은 있다. 실제 시세가 쌓이려면 서버의 재설치가 한 번 필요하고, 증권사의 분봉 조회가 가정대로 답하는지는 서버에서 처음 돌려 봐야 안다.
- **쌓인 시세를 검증하는 곳으로 옮기기**: 서버에서 묶음 파일 하나를 만드는 것과 그것을 검증 도구가 확인하고 읽는 것까지가 이 저장소에 있다. 그 사이에 파일을 옮기는 것은 사람이 하고, 다른 방법은 나중에 더한다.
- **장 마감 전 정리와 미체결 주문 관리**: 매매 프로그램에는 장 마감 전에 보유를 파는 동작도, 체결되지 않은 주문을 조회하거나 취소하는 동작도 없다. 검증 틀에는 장 마감 전 정리가 있으므로, 그것을 켠 결과를 믿고 규칙을 올리려면 같은 동작을 매매 프로그램에 먼저 넣어야 한다.
- **공휴일**: 매매 프로그램의 장 시간 판단과 자동 업데이트 스크립트의 교체 금지 시간(켰을 때) 모두 공휴일을 모른다.
