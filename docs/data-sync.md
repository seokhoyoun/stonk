# 가격 데이터를 서버에서 연구용 PC로 (구글 드라이브, rclone)

서버의 매매 프로그램은 감시 종목의 분봉을 날마다 쌓습니다 ([market-data.md](market-data.md)). 연구용 PC는 필요할 때만 켜고, 켤 때마다 자기 사본을 최신으로 맞춰야 합니다 ([이슈 #19](https://github.com/seokhoyoun/stonk/issues/19)의 3단계). 이 문서는 그 길을 다룹니다.

서버가 만든 마법공식 피드의 날마다의 성적표도 같은 로그인과 같은 폴더(`magic-formula/`)로 올라갑니다 ([magic-formula.md](magic-formula.md#성적표와-업로드)).

반대 방향, 곧 연구용 PC가 찾은 레시피를 같은 폴더의 `recipes/`에 올리고 서버가 받아 가는 길은 [recipes.md의 "레시피가 서버로 오는 길"](recipes.md#레시피가-서버로-오는-길)에 있습니다. 같은 rclone 로그인과 같은 `sync.env`를 씁니다.

- [한눈에](#한눈에)
- [원격 폴더의 구조](#원격-폴더의-구조)
- [하루 묶음에 든 것](#하루-묶음에-든-것)
- [서버: 하루 묶음을 내놓는 쪽 (워커)](#서버-하루-묶음을-내놓는-쪽-워커)
- [서버: 올리는 쪽 (stonk-data-sync)](#서버-올리는-쪽-stonk-data-sync)
- [서버에서 한 번 해야 하는 일](#서버에서-한-번-해야-하는-일)
- [연구용 PC: 받고 맞추기](#연구용-pc-받고-맞추기)
- [폴더는 비공개로 둡니다](#폴더는-비공개로-둡니다)
- [확인한 것과 확인하지 못한 것](#확인한-것과-확인하지-못한-것)

## 한눈에

```text
서버                                                        구글 드라이브 (비공개 폴더)        연구용 PC
워커: 장 마감 뒤 그날을 묶음 하나로      stonk-data-sync:     <폴더>/daily/                rclone copy (사람이 돌림)
/var/lib/stonk-worker/outbox/  ───────> rclone copy  ───────> stonk-day-YYYY-MM-DD.tar.gz ───────> <받은 묶음 폴더>
                                         (하루 네 번)                                               │
                                                                                                    ▼
                                                                         stonk-backtest import-days → <시세 폴더> → backtest run --data
```

- **구글은 rclone이 다룹니다.** 이 저장소에는 구글 인증 정보도, 구글 API 코드도 없습니다. 워커는 폴더에 파일을 쓰기만 하고, 올리는 일은 서버의 별도 systemd 유닛이 `rclone copy`로 합니다. 받는 일은 연구용 PC에서 사람이 `rclone copy`로 합니다.
- **워커가 하는 일은 기본으로 꺼져 있습니다** (`DataOutbox__Enabled=true`로 켭니다). 올리는 유닛도 원격 이름이 설정되고 rclone 로그인이 끝나기 전에는 꺼져 있습니다.
- **올리기가 매매를 막지 않습니다.** 올리는 유닛은 워커와 따로 돌고, 워커를 시작하거나 멈추거나 재시작하지 않으며, 워커는 그 유닛이 있는지도 모릅니다. 설정이 없거나, rclone이 없거나, 올리기가 실패해도 로그 한 줄로 끝납니다. 워커 쪽의 묶음 쓰기도 디스크만 쓰고 증권사를 부르지 않으며, 실패하면 로그 한 줄을 남기고 30분 뒤 다시 합니다.
- **연구용 PC는 없는 날만 풉니다.** 묶음마다 목록과 해시를 확인하고, 깨진 묶음은 거절하며 이미 있는 시세를 건드리지 않습니다. 끝나면 아직 빠진 거래일을 알려 줍니다. 그 결과 폴더를 `backtest run --data`에 그대로 주면 날마다 그날 워커가 보던 감시 종목으로 돕니다.

## 원격 폴더의 구조

```text
<STONK_SYNC_FOLDER>/                  # 기본 stonk-data. 공유하지 않는 폴더
├── daily/                            # 서버 → 연구용 PC. 서버만 씁니다
│   ├── stonk-day-2026-12-15.tar.gz
│   └── stonk-day-2026-12-16.tar.gz
├── recipes/                          # 연구용 PC → 서버. 연구용 PC만 씁니다
│   ├── current.json                  # 서버가 받아 가는 레시피 (stonk-recipe-fetch)
│   └── history/                      # 지난 레시피. 서버는 읽지 않습니다
│       └── recipe-20261218-180000.json
├── extra/                            # 서버 → 연구용 PC. 빠진 분봉 (MarketData__ExtraBarsEnabled를 켰을 때만, bar-request-format.md)
│   ├── stonk-extra-2023-03-02-01.tar.gz
│   └── stonk-extra-status.json       # 목록의 종목·날마다 서버가 받은 결과
├── bar-requests/                     # 연구용 PC → 서버. 빠진 분봉 목록 (bar-request-format.md)
│   ├── current.json                  # 서버가 받아 가는 목록 (stonk-bar-request-fetch, 켰을 때만)
│   └── history/                      # 지난 목록. 서버는 읽지 않습니다
├── adjustments/                      # 연구용 PC → 서버. 가격 조정 계수 표 (price-adjustment-format.md)
│   ├── factors.csv                   # 서버가 받아 가는 계수 표 (stonk-adjustments-fetch, 켰을 때만)
│   └── history/                      # 지난 계수 표. 서버는 읽지 않습니다
├── magic-formula/                    # 서버 → 사람. 마법공식 성적표 (stonk-magic-formula-upload, magic-formula.md)
│   └── magic-formula-2026-12-18.md
└── colab-inputs/                     # 연구용 PC → Colab 런타임. 드라이브에 없는 탐색 입력의 조각과 목록 (colab-api.md)
    ├── piece-2026-12-<내용 해시>.tar.gz
    └── manifest-<내용 해시>.json.gz
```

- 서버는 `daily/`에만 씁니다 (빠진 분봉 받기를 켠 서버는 `extra/`에도). `rclone copy`는 원격의 파일을 지우지 않으므로 서버의 묶음 폴더가 용량 한도로 오래된 날을 지워도 원격에는 남습니다.
- `recipes/`는 연구용 PC가 사람의 명령으로 씁니다. 서버는 `recipes/current.json`만 읽고(64KB까지), 워커의 검사를 통과한 것만 놓습니다. 올리는 명령과 서버에서 받는 유닛은 [recipes.md](recipes.md#레시피가-서버로-오는-길)에 있습니다.

## 하루 묶음에 든 것

이름은 `stonk-day-YYYY-MM-DD.tar.gz`이고, 안은 [market-data.md의 묶음](market-data.md#묶음으로-내보내고-가져오기)과 같은 형식의 **버전 2**입니다. 날짜 하나만 듭니다. 서버에서 일봉(`MarketData__DailyBarsEnabled`, 기본 꺼짐)이나 아침 기준가 추정(`MarketData__BasePriceEstimateEnabled`, 기본 꺼짐)을 켜면 그날의 파일이 있는 날은 `bars/YYYY-MM-DD/daily.csv`와 `bars/YYYY-MM-DD/base-prices.csv`를 더한 **버전 3**입니다 ([daily-bar-format.md](daily-bar-format.md#하루-묶음-형식-3), [price-adjustment-format.md](price-adjustment-format.md)). `import-days`는 2와 3을 모두 받고, 두 파일은 그날 폴더의 분봉 옆에 남습니다.

```text
bars/2026-12-16/005930.csv      # 분봉 파일, 서버의 것 그대로 (docs/minute-bar-format.md)
bars/2026-12-16/000660.csv
bars/2026-12-16/day.json        # 그날의 기록: 장 시간과 워커가 본 감시 종목 (버전 2에서 더해짐)
manifest.json                   # 목록: 파일마다 크기와 SHA-256, 그리고 day.json의 크기와 SHA-256
```

`day.json`의 예 (값은 가짜입니다):

```json
{
  "format": "stonk-trading-day",
  "version": 1,
  "date": "2026-12-16",
  "session": {
    "status": "open",
    "regularOpen": "09:00",
    "regularClose": "15:30",
    "previousBusinessDay": "2026-12-15",
    "timeZone": "Asia/Seoul"
  },
  "watchlist": {
    "symbols": ["005930", "000660"],
    "origin": "feed 2026-12-15",
    "firstSeenAt": "2026-12-16T00:00:04+00:00",
    "changes": []
  },
  "recorded": {
    "symbols": ["005930", "000660", "035420"],
    "origin": "feed 2026-12-15",
    "firstSeenAt": "2026-12-16T00:00:04+00:00",
    "changes": []
  }
}
```

| 항목 | 뜻 |
| --- | --- |
| `session.status` | `open`, `closed`, `unknown`. 토스증권의 장 운영 정보가 그날 말한 것 |
| `session.regularOpen`, `regularClose` | 정규장 시작과 끝 (한국 시간). 모르면 `null` |
| `session.previousBusinessDay` | 그 앞 거래일. 연구용 PC가 빠진 거래일을 셀 때 씁니다. 모르면 `null` |
| `watchlist.symbols` | **그날 장중에 워커가 처음 본 감시 종목** (보통 장 시작 때). 검증은 이 목록을 그날의 감시 종목으로 씁니다 |
| `watchlist.origin` | `feed <피드의 기준일>` 또는 `watch-symbols` (피드가 없어 `Worker:WatchSymbols`를 쓴 날) |
| `watchlist.changes` | 장중에 목록이 바뀌었으면 그 시각과 새 목록 |
| `watchlist` 전체가 `null` | 그날 워커가 장중에 돌지 않았던 날 (예: 꺼져 있던 동안의 날을 과거 분봉 받기가 채운 날) |
| `recorded` | 그날 워커가 분봉을 기록한 종목 (기록 종목, 피드 상위 `MarketData:RecordTopN`, [market-data.md](market-data.md#감시-종목과-피드)). 모양은 `watchlist`와 같고 `watchlist`의 종목을 언제나 담습니다. 이것이 생기기 전의 날과 워커가 장중에 돌지 않았던 날에는 없거나 `null`입니다 |

**`watchlist`는 예전 그대로 매매 종목(30)입니다.** 검증은 `watchlist`를 그날의 감시 종목으로 쓰므로, 기록 종목이 200으로 늘어도 검증이 보는 종목은 늘지 않습니다. `recorded`는 무엇이 기록되었는지 알리는 것일 뿐 검증이 읽지 않습니다. `recorded`를 더하면서 `day.json`의 `version`(1)과 묶음의 버전(2)은 올리지 않았습니다: 없어도 되는 항목이라 예전 파일이 그대로 읽히고, 그것을 모르는 예전 검증 도구(`import-days`, `run`)는 건너뜁니다 (시험이 둘 다 확인합니다).

워커는 장중(정규장 시간이고 장 운영 정보가 "열림"인 동안)에 매매 루프와 같은 방법으로 감시 종목(매매 종목)과 기록 종목을 정하고([market-data.md의 "감시 종목과 피드"](market-data.md#감시-종목과-피드)), 처음 본 목록과 바뀐 것을 서버의 `/var/lib/stonk-worker/market-data/state/days/YYYY-MM-DD.json`에 적습니다. 목록이 바뀔 때만 씁니다. 이 기록은 묶음을 끈 서버에서도 쌓이므로, 나중에 묶음을 켜면 그 전의 날에도 감시 종목이 들어갑니다.

버전 1 묶음(`market-data export`)은 그대로 읽힙니다. 버전 2를 모르는 예전 검증 도구는 `day.json`을 "들어 있으면 안 되는 항목"으로 보고 거절합니다. 마찬가지로 버전 3을 모르는 예전 도구는 버전 3 묶음을 거절하므로, 서버에서 일봉을 켜기 전에 연구용 PC를 먼저 올리십시오.

## 서버: 하루 묶음을 내놓는 쪽 (워커)

| 설정 (`/etc/stonk/stonk.env`) | 기본값 | 뜻 |
| --- | --- | --- |
| `DataOutbox__Enabled` | `false` | 켜면 하루 묶음을 씁니다 |
| `DataOutbox__Directory` | `/var/lib/stonk-worker/outbox` | 묶음 폴더. 그 위 폴더(`StateDirectory`)는 워커가 만들지 않습니다 |
| `DataOutbox__MaxTotalMegabytes` | `1024` | 올라가기를 기다리는 묶음의 합이 이에 닿으면 업로드가 확인될 때까지 새 묶음을 쓰지 않습니다 (한 번 알림). 확인되지 않은 묶음은 지우지 않습니다. `0`이면 한도 없음 |
| `DataOutbox__UploadReceiptsFile` | `/var/lib/stonk/sync-receipts/uploaded.tsv` | 올리는 유닛이 쓰는 업로드 영수증. 워커는 읽기만 합니다 |

**하루 묶음을 켜면 서버의 분봉은 올라간 것이 확인된 뒤에만 지워집니다.** 서버는 최근 날의 창(`MarketData__KeepDays`, 기본 90일)과 용량 한도(`MarketData__MaxTotalMegabytes`, 기본 2,048MB)만 두고, 그 밖의 날은 업로드 영수증이 그 묶음을 확인한 뒤에 비웁니다. 구글 드라이브와 연구용 PC가 오래 두는 곳입니다. 자세한 규칙과 디스크 여유 하한은 [market-data.md의 "서버에 두는 기간"](market-data.md#서버에-두는-기간)에 있습니다.

언제 무엇을 쓰는가:

- **오늘**: 장이 끝나고 그날의 최종 분봉을 모두 받은 뒤(`MarketData:AfterCloseDelayMinutes`, 기본 장 마감 40분 뒤부터). 장 마감 뒤 다시 받기를 끈 서버(`MarketData__ExactBarsAfterClose=false`)에서는 그 시각이 되면 씁니다.
- **지난날**: 분봉이 있는데 아직 묶음으로 쓰지 않은 모든 날. 그래서 워커가 꺼져 있던 동안의 날, 묶음을 켜기 전의 날도 따라잡습니다 (처음 켜면 쌓인 날 전부를 최근 날부터 씁니다).
- **다시 쓰기**: 이미 쓴 날의 파일이 그 뒤에 바뀌면(과거 분봉 받기가 종목을 더했거나, 장중에 모은 봉을 최종 봉으로 바꿨으면) 그날을 다시 씁니다. 같은 이름이므로 rclone이 원격의 것을 바꾸고, 연구용 PC는 더 새 묶음으로 그날을 바꿉니다.
- **같은 일을 두 번 하지 않습니다.** 어느 날을 어떤 파일들로 썼는지 `/var/lib/stonk-worker/market-data/state/outbox.json`에 적습니다(파일 이름, 크기, 쓴 시각의 지문, 그리고 묶음의 SHA-256과 크기). 바뀐 것이 없으면 다시 쓰지 않습니다.
- **올라간 것이 확인된 묶음은 묶음 폴더에서 지웁니다.** 원격에 같은 것이 있으므로 서버에 둘 까닭이 없습니다. 확인되기 전에 묶음이 사라졌으면(손으로 지웠거나 예전 워커가 한도로 지웠으면) 그날을 다시 씁니다.
- 예전 워커가 쓴 묶음(장부에 SHA-256이 없는 것)은 묶음 폴더에 남아 있으면 처음 영수증을 읽을 때 해시를 재어 장부에 넣으므로, 다음 업로드 확인에 함께 확인됩니다.
- 장중에는 쓰지 않습니다. 장 밖에서도 한 번에 묶음 하나씩, 오늘의 최종 분봉 받기 뒤, 과거 분봉 받기 앞에 씁니다.
- 묶음은 같은 폴더의 임시 이름(`.stonk-day-….tmp`)으로 다 쓴 뒤 이름을 바꿉니다. 올리는 쪽은 `stonk-day-*.tar.gz`만 올리므로 반쯤 쓴 파일은 올라가지 않습니다.
- 권한: 묶음 폴더는 `0750`, 묶음은 `0640`, 둘 다 `stonk:stonk`입니다. 올리는 유닛이 `stonk` 그룹으로 이것만 읽습니다. 워커의 다른 파일(분봉, 토큰, 가상 계좌)은 `0700`/`0600`이라 읽지 못합니다.

로그 (`journalctl -u stonk-worker`):

```text
Data outbox is on: each trading day is written as one archive into /var/lib/stonk-worker/outbox after its final bars are stored (cap 1024 MB).
Data outbox: wrote stonk-day-2026-12-16.tar.gz (200 symbol(s), 78200 bars, watchlist 30 symbol(s), session open).
Data outbox: 3 daily archive(s) confirmed uploaded by stonk-data-sync; deleted from the outbox.
Freed 1 recorded day(s) from the server (2026-09-16 to 2026-09-16): their archives are confirmed uploaded. 1850 MB -> 1847 MB.
```

처음 켰을 때처럼 여러 날을 따라잡을 때는 `Data outbox: N trading day(s) to write as archives …`와 끝났을 때의 한 줄만 남깁니다. 묶음 폴더에 쓰지 못하면 `Data outbox: could not write into … Trying again in 30 minutes. The trading loop is not affected.`가 남습니다.

크기의 어림: 하루 200종목의 분봉 파일은 3MB쯤이고 gzip으로 1/3~1/5(0.6~1MB)쯤으로 어림합니다. 확인된 묶음은 지워지므로 묶음 폴더에는 올라가기를 기다리는 것만 있고, 기본 한도 1,024MB는 그런 묶음 1,000~1,700일 치입니다. 구글 드라이브에는 4년 치가 0.6~1GB, 그 뒤 해마다 150~250MB쯤 쌓입니다. **이 크기는 가짜 시세로 잰 것이 아니라 계산한 값입니다.** 실제 서버에서 첫 묶음의 크기를 보십시오. 한도에 닿으면 `Data outbox: the archives waiting for upload take N MB … Is stonk-data-sync.timer running?`가 한 번 남습니다. 올리는 타이머가 도는지 보십시오.

## 서버: 올리는 쪽 (stonk-data-sync)

`deploy/linux`에 있고 `install.sh`가 설치합니다.

| 파일 | 하는 일 |
| --- | --- |
| `/usr/local/bin/stonk-data-sync` | 아래의 `rclone copy`를 한 번 돌리고, `rclone check`로 원격을 확인해 업로드 영수증을 씁니다 |
| `stonk-data-sync.service` | 위 스크립트를 `stonk-sync` 계정으로, 가장 낮은 CPU·디스크 우선순위(`Nice=19`, `IOSchedulingClass=idle`, `CPUQuota=25%`)와 45분 제한으로 돌립니다. 워커의 유닛과 어떤 의존도 없습니다 |
| `stonk-data-sync.timer` | 장 밖 시간에 2시간마다: 17:20, 19:20, 21:20, 23:20, 01:20, 03:20, 05:20, 07:20 (한국 시간, 10분 안의 무작위 지연). 서버가 꺼져 있어 놓친 실행은 켜진 뒤 곧 합니다. 워커는 업로드가 확인되어야 오래된 날을 비우므로, 긴 과거 분봉 받기는 이 실행마다 한 걸음씩 나아갑니다 |
| `/var/lib/stonk/sync-receipts/uploaded.tsv` | 업로드 영수증 (`stonk-sync`, 0644, 폴더 0755). 이 유닛이 쓰는 유일한 바깥 자리(`ReadWritePaths`)이고, 워커는 읽기만 합니다 |
| `/etc/stonk-sync/sync.env` | 원격 이름과 폴더 (root, 0600). 비밀값은 없습니다 |
| `/var/lib/stonk-sync/rclone.conf` | rclone의 설정과 구글 로그인 토큰 (`stonk-sync`, 0600). rclone이 씁니다 |

스크립트가 돌리는 명령 (`<remote>`와 `<folder>`는 `sync.env`의 값):

```bash
rclone copy /var/lib/stonk-worker/outbox <remote>:<folder>/daily \
  --config /var/lib/stonk-sync/rclone.conf \
  --include 'stonk-day-*.tar.gz' --max-depth 1 \
  --bwlimit 2M --transfers 2 --checkers 4 --retries 3 --low-level-retries 5 \
  --contimeout 30s --timeout 5m --stats 0 --stats-one-line --log-level NOTICE
```

- `copy`이고 `sync`가 아닙니다. 원격의 파일은 서버에서 지워지지 않습니다.
- **업로드 영수증.** 복사가 성공하면 `rclone check <outbox> <remote>:<folder>/daily --one-way --files-from-raw <복사 전에 잰 묶음 이름들> --match <임시 파일>`로 원격에 같은 크기와 해시로 있는 묶음을 고릅니다. 확인하는 것은 이번 실행이 복사 전에 잰 묶음뿐입니다. 그사이 워커가 새로 쓴 묶음은 다음 실행이 올리고 확인합니다 (이 수정 전에는 그것들도 확인해 `ERROR : stonk-day-….tar.gz: file not in …` 줄을 하나씩 남겼지만 결과에는 영향이 없었습니다). 그래서 이제 이 단계의 `ERROR` 줄은 이번에 복사한 묶음이 원격에 온전히 없다는 뜻이고, 그 묶음은 영수증을 받지 못해 다음 실행이 다시 올립니다. 복사 전에 잰 SHA-256과 그때 다시 잰 SHA-256이 같은 묶음만 `이름<탭>크기<탭>SHA-256<탭>UTC 시각` 한 줄로 영수증에 적습니다 (그사이 워커가 그 묶음을 다시 썼으면 적지 않습니다). 이름마다 가장 새 줄 하나만 두고, 파일은 임시 이름으로 다 쓴 뒤 이름을 바꿉니다. 끝에 `done; N of M archive(s) confirmed on the remote`가 남습니다. 영수증 폴더가 없으면(재설치 전) 그렇다고 한 줄 남기고 영수증 없이 끝납니다. 그러면 워커는 어떤 날도 비우지 않습니다.
- **빠진 분봉 (`extra/`).** 워커가 빠진 분봉을 받아 묶음 폴더에 `stonk-extra-*.tar.gz`나 `stonk-extra-status.json`을 남겼을 때만, 같은 실행이 하루 묶음 다음에 `rclone copy <outbox> <remote>:<folder>/extra --include 'stonk-extra-*.tar.gz' --include 'stonk-extra-status.json'`을 한 번 더 돌리고, 묶음은 같은 `rclone check`(복사 전에 잰 `stonk-extra-*.tar.gz` 이름들만)로 확인해 **같은 영수증 파일**에 적습니다 (`extra done; N of M extra archive(s) confirmed on the remote`). 상태 파일은 올리기만 하고 영수증에 적지 않습니다. 이 유닛은 아무것도 지우지 않습니다: 워커가 영수증에 이름, 크기, SHA-256이 맞게 적힌 묶음만 묶음 폴더와 `extra/`에서 지웁니다. 그런 파일이 없는 서버(기본)에서는 이 단계가 없고, 로그도 예전과 한 줄도 다르지 않습니다. `extra/`로 올리기가 실패하면 `extra upload failed (rclone exit N)`을 남기고 유닛이 실패로 끝납니다.
- 원격에 같은 크기와 시각의 파일이 있으면 다시 올리지 않으므로, 새 것이 없는 실행은 원격 폴더 목록을 한 번 보는 것으로 끝납니다.
- 원격 이름이 비어 있으면 `not configured`, rclone이 없으면 `rclone is not installed`, 로그인 파일이 없으면 `rclone config … is missing`, 묶음 폴더가 아직 없으면 `outbox … does not exist yet`을 한 줄 남기고 성공으로 끝납니다. rclone이 실패하면 `upload failed (rclone exit N)`을 남기고 유닛이 실패로 끝납니다. 다음 타이머에 다시 합니다.
- 유닛은 워커의 `/etc/stonk/stonk.env`(증권사 키)를 읽지 않고 볼 수도 없습니다(`InaccessiblePaths`). 증권사 키가 rclone에 넘어가지 않습니다. 워커의 다른 파일(분봉, 토큰, 주문 기록)도 예전처럼 읽지 못합니다. 쓸 수 있는 바깥 자리는 영수증 폴더 하나뿐입니다.

## 서버에서 한 번 해야 하는 일

사람이 할 일입니다. 순서대로 하면 됩니다. `<remote>`는 아래 2에서 정하는 이름입니다 (이름은 아무것이나 됩니다. 이 저장소에 적지 마십시오).

1. **새 스크립트와 유닛을 설치합니다.** 이미 설치한 서버도 `install.sh`를 다시 돌립니다 (안전합니다. 있는 `stonk.env`와 `sync.env`는 그대로 둡니다). `stonk-sync` 계정과 `/etc/stonk-sync/sync.env`, `/var/lib/stonk-sync/`가 생깁니다. 이 단계에서 타이머는 켜지지 않습니다.

   ```bash
   git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
   ```

2. **rclone을 설치하고 구글 드라이브에 한 번 로그인합니다.** 서버에는 브라우저가 없으므로, 브라우저가 있는 PC에서 rclone으로 로그인해 받은 토큰을 서버에 붙여 넣습니다.

   ```bash
   # Ubuntu
   sudo apt-get install -y rclone
   # Oracle Linux 9 (EPEL)
   sudo dnf install -y rclone
   rclone version
   ```

   배포판의 rclone이 오래됐으면 <https://rclone.org/downloads/>의 공식 패키지를 씁니다.

   ```bash
   sudo -u stonk-sync env HOME=/var/lib/stonk-sync rclone config --config /var/lib/stonk-sync/rclone.conf
   ```

   묻는 것에 이렇게 답합니다.

   | 물음 | 답 |
   | --- | --- |
   | `n/s/q>` | `n` (새 리모트) |
   | `name>` | `<remote>`로 쓸 이름 |
   | `Storage>` | `drive` (Google Drive) |
   | `client_id>`, `client_secret>` | 비워 둡니다 (Enter). 자기 클라이언트 아이디를 만들어 쓰면 rclone 공용 아이디의 호출 한도를 피합니다 (rclone 문서 "Making your own client_id") |
   | `scope>` | `1` (`drive`). 아래 "확인하지 못한 것"을 보십시오 |
   | `service_account_file>` | 비워 둡니다 |
   | `Edit advanced config?` | `n` |
   | `Use web browser to automatically authenticate rclone with remote?` | `n` (서버에는 브라우저가 없습니다) |
   | `config_token>` | 화면에 나온 `rclone authorize "drive" "…"` 명령을 **브라우저가 있는 PC**(같은 rclone 설치)에서 그대로 돌리고, 열린 브라우저에서 구글 계정으로 로그인해 허락한 뒤, PC의 터미널에 나온 토큰 한 덩어리를 여기에 붙여 넣습니다 |
   | `Configure this as a Shared Drive (Team Drive)?` | `n` |
   | `Keep this "<remote>" remote?` | `y`, 그다음 `q` |

   확인:

   ```bash
   sudo -u stonk-sync env HOME=/var/lib/stonk-sync rclone lsd <remote>: --config /var/lib/stonk-sync/rclone.conf
   sudo -u stonk-sync env HOME=/var/lib/stonk-sync rclone mkdir <remote>:stonk-data/daily --config /var/lib/stonk-sync/rclone.conf
   ```

3. **원격 이름을 `sync.env`에 적습니다.**

   ```bash
   sudoedit /etc/stonk-sync/sync.env
   #   STONK_SYNC_REMOTE=<remote>
   #   STONK_SYNC_FOLDER=stonk-data      (기본값 그대로 써도 됩니다)
   ```

4. **워커의 묶음 쓰기를 켜고 워커를 재시작합니다** (장 밖에서).

   ```bash
   sudoedit /etc/stonk/stonk.env
   #   DataOutbox__Enabled=true
   sudo systemctl restart stonk-worker
   journalctl -u stonk-worker -n 50 | grep 'Data outbox'
   ```

   장이 닫혀 있으면 곧 `Data outbox is on …`과, 쌓인 날을 따라잡는 줄이 보입니다. 묶음은 `/var/lib/stonk-worker/outbox/`에 생깁니다.

5. **올리는 타이머를 켜고 한 번 돌려 봅니다.** `install.sh`를 다시 돌리면 설정이 된 것을 보고 타이머를 켭니다 (레시피를 받는 `stonk-recipe-fetch.timer`도 함께 켭니다. [recipes.md](recipes.md#서버에서-한-번-해야-하는-일)). 손으로 켜도 됩니다.

   ```bash
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch     # 또는: sudo systemctl enable --now stonk-data-sync.timer
   sudo systemctl start stonk-data-sync.service
   journalctl -u stonk-data-sync -n 20
   systemctl list-timers stonk-data-sync.timer
   ```

   `stonk-data-sync: copying N archive(s) …`와 `done.`이 보이면 됩니다.

끄려면 `sudo systemctl disable --now stonk-data-sync.timer`(올리기만 멈춤), `DataOutbox__Enabled=false`와 워커 재시작(묶음 쓰기도 멈춤). 레시피 받기는 `sudo systemctl disable --now stonk-recipe-fetch.timer`로 따로 멈춥니다. 어느 쪽도 매매에 영향이 없습니다.

## 연구용 PC: 받고 맞추기

요구 사항: rclone, 그리고 [릴리스](release.md)에서 받은 `stonk-research` 실행 파일 (.NET 설치가 필요 없습니다). 소스에서 돌리려면 대신 .NET 10 SDK와 이 저장소가 필요합니다 (아래 "소스에서 돌리기"). 폴더 이름은 예입니다. **저장소 밖에** 두십시오.

### 한 번: 도구 받기

1. [GitHub 릴리스](https://github.com/seokhoyoun/stonk/releases/latest)에서 `stonk-research-<tag>-win-x64.zip`(윈도우) 또는 `stonk-research-<tag>-linux-x64.tar.gz`(리눅스)를 받아 풉니다. 같은 이름의 `.sha256` 파일(또는 `SHA256SUMS`)로 확인합니다.
2. 푼 폴더의 `stonk-research`(윈도우는 `stonk-research.exe`)를 쓰기 편한 곳에 둡니다. 윈도우에서 처음 실행할 때 "알 수 없는 게시자" 경고가 나올 수 있습니다 (서명하지 않은 파일입니다). 위 해시를 확인했다면 "추가 정보 → 실행"으로 넘어갈 수 있습니다.
3. `stonk-research --version`이 버전을 보여 주면 됩니다.

### 한 번: rclone 설치와 로그인

윈도우 (PowerShell):

```powershell
winget install Rclone.Rclone
rclone config
```

리눅스 (명령줄만):

```bash
sudo apt-get install -y rclone        # 또는 sudo dnf install -y rclone
rclone config
```

묻는 것은 서버와 같습니다 (`n` → 이름 → `drive` → 비움 → `1` → 비움 → `n`). 브라우저가 있는 윈도우에서는 `Use web browser to automatically authenticate` 에 `y`라고 답하면 브라우저가 열립니다. 브라우저가 없는 리눅스에서는 서버와 같이 `n`이라고 답하고, 다른 PC에서 `rclone authorize "drive" "…"`를 돌려 받은 토큰을 붙여 넣습니다. **같은 구글 계정으로 로그인합니다.**

로그인 토큰은 윈도우에서는 `%APPDATA%\rclone\rclone.conf`, 리눅스에서는 `~/.config/rclone/rclone.conf`에 들어갑니다. 이 파일이 있으면 누구나 그 드라이브를 읽을 수 있으니 다른 사람과 나누지 마십시오.

### 한 번: 설정 파일

`sync`가 매번 같은 값을 묻지 않도록 작은 설정 파일에 적어 둡니다. 저장소 **밖**에 두는 파일이고, 비밀값은 없습니다 (rclone 로그인은 rclone 자신의 설정에 있습니다). 이 저장소의 어디에도 원격 이름이 적혀 있지 않습니다. 원격 이름은 위 `rclone config`에서 정한 이름이고, 아래의 `<remote>`는 그 이름입니다.

| 운영체제 | 기본 위치 |
| --- | --- |
| 윈도우 | `%APPDATA%\stonk-research\config.json` |
| 리눅스 | `~/.config/stonk-research/config.json` (`XDG_CONFIG_HOME`이 있으면 그 아래) |

다른 곳에 두려면 `--config <파일>` 또는 환경변수 `STONK_RESEARCH_CONFIG`로 알립니다.

```json
{
  "remote": "<remote>",
  "folder": "stonk-data",
  "archives": "C:\\stonk-research\\archives",
  "data": "C:\\stonk-research\\data"
}
```

- `remote`는 필수이고 기본값이 없습니다. `folder`는 원격 안의 폴더로 기본 `stonk-data`입니다. `archives`는 받은 묶음을 둘 폴더, `data`는 시세 폴더입니다. 리눅스에서는 `"~/stonk-research/archives"`처럼 `~`를 쓸 수 있습니다.
- 그 밖에 `"rclone"`(rclone이 PATH에 없을 때의 경로), `"checkForUpdates": false`(아래 "새 릴리스 안내 끄기")가 있습니다. `//` 주석과 끝의 쉼표는 허용합니다.
- 같은 값을 명령줄 옵션(`--remote`, `--folder`, `--archives`, `--data`, `--rclone`)으로 줄 수도 있고, 옵션이 설정 파일보다 먼저입니다.

### 켤 때마다: 받고, 맞추고, 돌리기

윈도우와 리눅스에서 같은 명령입니다.

```text
stonk-research sync
stonk-research run --data <시세 폴더> --out <결과 폴더> --recipe <레시피 파일> --cash <시작 금액>
```

설정 파일 없이 옵션만으로도 됩니다.

```text
stonk-research sync --remote <remote> --archives <묶음 폴더> --data <시세 폴더>
```

`sync`는 세 가지를 차례로 합니다.

1. `rclone copy <remote>:<folder>/daily <묶음 폴더> --include "stonk-day-*.tar.gz"` (rclone을 직접 실행합니다. 셸을 거치지 않으므로 두 운영체제에서 같게 돕니다.)
2. `rclone copy <remote>:<folder>/extra <묶음 폴더>/extra --include "stonk-extra-*"`: 서버가 받은 빠진 분봉의 묶음과 상태 파일([magic-formula-history.md의 7](magic-formula-history.md#서버--연구용-pc-더하는-묶음)). 원격에 `extra/`가 아직 없으면(rclone 끝 코드 3) 그렇다고 한 줄 남기고 넘어갑니다.
3. `import-days --archives <묶음 폴더> --data <시세 폴더>` (아래 설명 그대로). 더하는 묶음의 종가 대조에는 설정 파일의 `"mfHistory"`(또는 `--mf-history <폴더>`)에 받아 둔 data.go.kr 시세를 씁니다.

- rclone이 PATH에 없으면 "rclone을 실행할 수 없습니다"라고 알리고 **끝 코드 3**으로 끝납니다. 아무것도 가져오지 않습니다. rclone이 실패하면(로그인 만료, 네트워크 등) 그 메시지를 보여 주고 끝 코드 1로 끝나며, 받기가 끝나지 않았으므로 가져오기는 하지 않습니다.
- 이미 받아 둔 묶음만 가져오려면 `--no-download`를 붙입니다 (`import-days`와 같습니다).
- `rclone copy`는 받은 묶음 폴더에 없거나 바뀐 묶음만 받습니다. 받은 묶음은 지우지 않아도 되고 지워도 됩니다 (지우면 다음에 다시 받습니다).
- 끝 코드: 0 성공, 1 실패(거절한 묶음이 있을 때 포함, `extra/`를 받다가 실패했을 때 포함), 2 사용법 오류, 3 rclone 없음.
- 같은 시세 폴더로 규칙의 숫자를 찾는 `search` 명령은 [rule-search.md](rule-search.md)에, 그 결과(`recipe.json`)를 서버로 보내는 명령은 [recipes.md의 "연구용 PC: 레시피 올리기"](recipes.md#연구용-pc-레시피-올리기)에 있습니다.

#### 소스에서 돌리기 (대신 쓸 수 있는 길)

릴리스 대신 저장소를 받아 .NET 10 SDK로 돌려도 같습니다. 명령 이름과 옵션이 같고, 앞부분만 `dotnet run --project src/Stonk.Backtest.Cli --`로 바뀝니다. 먼저 `rclone copy`를 손으로 한 뒤 `import-days`를 해도 됩니다 (`sync`가 하는 일이 그것입니다).

```powershell
# 윈도우 (PowerShell, 저장소 폴더에서)
dotnet run --project src/Stonk.Backtest.Cli -c Release -- sync --remote <remote> --archives C:\stonk-research\archives --data C:\stonk-research\data
```

```bash
# 리눅스 (저장소 폴더에서)
dotnet run --project src/Stonk.Backtest.Cli -c Release -- sync --remote <remote> --archives ~/stonk-research/archives --data ~/stonk-research/data
# 같은 일을 손으로:
rclone copy <remote>:stonk-data/daily ~/stonk-research/archives --include 'stonk-day-*.tar.gz'
dotnet run --project src/Stonk.Backtest.Cli -c Release -- import-days --archives ~/stonk-research/archives --data ~/stonk-research/data
```

#### 새 릴리스 안내 끄기

`stonk-research`는 명령을 시작할 때 GitHub에 "더 새 릴리스가 있는가"를 한 번 묻고(인증 없이, 3초 안에), 있으면 명령이 끝난 뒤 한 줄로 알려 줍니다. 자동으로 바꾸지 않습니다. 묻지 못해도(오프라인 등) 명령은 그대로 끝납니다. 이 호출은 이 저장소의 공개 릴리스 주소 하나만 부르고, 사용자나 컴퓨터에 대한 정보를 보내지 않습니다. 끄는 법 셋 중 하나: 명령에 `--no-update-check`, 환경변수 `STONK_RESEARCH_NO_UPDATE_CHECK=1`, 설정 파일의 `"checkForUpdates": false`. 소스에서 돌린 것(버전 0.0.0)은 묻지 않고 알리지도 않습니다.

`import-days`가 하는 일:

1. 받은 묶음 폴더에서 `stonk-day-YYYY-MM-DD.tar.gz`라는 이름의 파일만 봅니다.
2. 시세 폴더에 그날이 같은 묶음에서 이미 들어와 있으면(`<날짜>/import.json`의 묶음 해시가 같으면) 풀지 않고 넘어갑니다.
3. 아니면 시세 폴더 안의 임시 폴더(`.import-…`)에 풀고, `verify-bundle`과 같은 검사(목록의 파일이 다 있는지, 크기와 SHA-256, 목록에 없는 파일, 분봉 형식, 합계, `day.json`의 형식)에 더해 "이름의 날짜 하나만 들었는지"를 확인합니다. 하나라도 어긋나면 **거절**하고 임시 폴더를 지웁니다. 시세 폴더는 그대로입니다.
4. 통과한 날은 시세 폴더에 그날이 없으면 폴더째 한 번에 옮겨 넣습니다(**더함**). 그날이 이미 있고 더 새 묶음(목록의 만든 시각이 더 늦은 것)이면 폴더째 바꿉니다(**바꿈**). 같거나 더 오래된 묶음이면 건드리지 않습니다(**둠**). 그날의 폴더가 묶음에서 온 것이 아니면(`import.json`이 없으면): 폴더의 파일이 모두 묶음의 같은 이름 파일과 바이트까지 같으면(`import.json` 없이 복사된 예전 묶음) 묶음에서 온 것으로 보고 폴더째 바꿉니다(**바꿈**). 그 밖에는 운영팀이 넣은 것일 수 있으므로 분봉과 다른 파일은 하나도 건드리지 않고, 폴더에 없는 `daily.csv`·`base-prices.csv`만 묶음에서 더합니다(**일봉만 더함**, `import.json`은 쓰지 않음). 더할 것도 없으면 건드리지 않습니다(**둠**). (이슈 #85: `import.json`이 없는 폴더라 형식 3 묶음의 `daily.csv`가 들어가지 못하던 것)
5. 그다음 `<묶음 폴더>/extra/`의 **더하는 묶음**(`stonk-extra-YYYY-MM-DD-NN.tar.gz`)을 날짜와 번호 차례로 봅니다. 같은 검사에 더해 목록의 `"kind": "extra"`, 이름의 날짜 하나만, `day.json`이 없는지를 확인하고, 어긋나면 거절합니다. 통과한 묶음은 **종목 파일 단위로 더하기만** 합니다: 그날 폴더에 그 종목의 파일이 없을 때만, 그리고 그 파일의 마지막 봉의 종가가 data.go.kr의 그날 종가와 1% 안일 때만 넣습니다 (종목코드가 다른 회사에 다시 쓰인 경우를 거름). 종가를 모르면 넣지 않고 다음 실행을 기다립니다. 넣은 것은 그날의 `import.json`에 `extras`(묶음 이름, SHA-256, 넣은 종목)로 적습니다. 그날 폴더가 아직 없으면 그 종목들만으로 폴더를 만들고, 나중에 그날의 하루 묶음이 오면 하루 묶음으로 바꾼 뒤 같은 실행에서 다시 더합니다. 하루 묶음이 그날을 더 새 것으로 바꿀 때도 같습니다. 그래서 받아 둔 더하는 묶음이 있는 한 더한 종목은 사라지지 않습니다. 그날 폴더가 묶음에서 온 것이 아니면(`import.json`이 없으면) 건드리지 않습니다. `stonk-backtest import-days`처럼 종가를 모르는 채로 돌리면 더하는 묶음은 하나도 넣지 않습니다.
6. 끝으로 시세 폴더를 보고 **빠진 거래일**을 알려 줍니다.

```text
  더함  stonk-day-2026-12-16.tar.gz: 종목 30개, 봉 11730개, 그날의 감시 종목 있음
  거절  stonk-day-2026-12-15.tar.gz: 'bars/2026-12-15/005930.csv' does not match its hash in the manifest; the bundle is damaged.
묶음 214개: 더함 1, 바꿈 0, 이미 있음 212, 둠 0, 거절 1.
시세 폴더 'C:\stonk-research\data': 거래일 213일 (2026-02-02 ~ 2026-12-16).
빠진 거래일 1일: 2026-12-15
더하는 묶음 12개: 종목·날 40개 더함, 이미 있음 3, 거절 0, 종가 어긋남 0.
거절한 묶음은 시세 폴더를 바꾸지 않았습니다. 다시 받아 같은 명령을 돌리십시오.
```

(숫자는 예입니다.) 끝 코드는 거절한 묶음이 없으면 `0`, 있으면 `1`(좋은 묶음은 그래도 들어갑니다), 사용법 오류는 `2`입니다. 중간에 끊겨도 반쯤 든 날은 남지 않습니다. 남은 임시 폴더는 다음 실행이 지웁니다. 같은 명령을 다시 돌리면 아무것도 바뀌지 않습니다.

**빠진 거래일을 세는 법.** 날마다의 `day.json`에는 그 앞 거래일(`previousBusinessDay`)이 들어 있습니다. 그 날이 시세 폴더에 없으면 "빠진 거래일"입니다. 둘 사이의 평일은 휴장일로 압니다. 앞 거래일을 모르는 날(워커가 장중에 돌지 않았던 날)이 있으면, 처음 날과 마지막 날 사이에 시세가 없는 평일은 "휴장일인지 모르는 평일"로 따로 알려 줍니다. 마지막 날 뒤의 날은 서버가 아직 올리지 않았을 수 있어 세지 않습니다.

시세 폴더의 모양:

```text
<시세 폴더>/
├── 2026-12-15/
│   ├── 005930.csv
│   ├── 000660.csv
│   ├── day.json          # 그날의 기록 (감시 종목, 장 시간)
│   └── import.json       # 어느 묶음에서 왔는지 (묶음 파일 이름, SHA-256, 만든 시각, 더하는 묶음이 넣은 종목)
└── 2026-12-16/
    └── ...
```

[분봉 폴더 형식](minute-bar-format.md) 그대로이므로 `backtest run --data`가 그대로 읽습니다 (`day.json`과 `import.json`은 분봉을 읽을 때 무시됩니다).

**검증이 쓰는 감시 종목.** `run`은 `--feed-history`가 없고 시세 폴더에 `day.json`의 감시 종목이 하나라도 있으면, 날마다 **그날 워커가 장 시작 때 보던 목록**(`watchlist.symbols`)을 씁니다. 기록이 없는 날은 `--symbols`를 주었으면 그것을, 아니면 그날 시세 파일이 있는 모든 종목을 씁니다. 보고서의 `daily.csv`의 `watchlist_origin`에 `recorded feed 2026-12-15`, `recorded watch-symbols`, `no-record/all-data`처럼 적힙니다. `--feed-history`를 주면 예전처럼 피드 파일로 고릅니다 ([backtest.md의 "감시 종목"](backtest.md#감시-종목)).

`day.json`의 장 시간은 지금은 기록만 하고, 검증 엔진의 장 시간은 여전히 `--risk-settings`의 값입니다 (장 시작이 늦은 날 같은 것을 아직 반영하지 않습니다).

## 폴더는 비공개로 둡니다

- **원격 폴더를 다른 사람과 공유하지 마십시오. 링크 공유도 켜지 마십시오.** 증권사에서 받은 시세는 본인의 매매에만 쓸 수 있고 재배포할 수 없습니다 (토스증권의 안내). 구글 드라이브의 폴더도 같은 이유로 공유하지 않는 폴더여야 합니다.
- 받은 묶음, 시세 폴더, `rclone.conf`는 이 저장소에 넣지 마십시오. `.gitignore`가 `stonk-day-*.tar.gz`, `stonk-research/`, `outbox/`, `rclone.conf` 같은 흔한 이름을 막지만 그것만 믿지 마십시오. 저장소 밖에 두십시오.
- 이 저장소, 이슈, 풀 리퀘스트에 원격 이름, 폴더 링크, 구글 계정을 적지 마십시오. 이 문서의 `<remote>`는 자리 표시입니다.

## 확인한 것과 확인하지 못한 것

확인한 것 (가짜 시세의 시험, `tests/Stonk.Tests/MarketData/DataSyncTests.cs`):

- 서버의 묶음 → 연구용 시세 폴더 → 검증 도구가 같은 봉(파일마다 출처와 봉 전체)과 날마다의 감시 종목을 읽습니다. `backtest run --data <시세 폴더>`가 그 감시 종목으로 돕니다.
- 장중에는 묶음을 쓰지 않고, 장 마감 뒤 최종 분봉 전에는 지난날만, 그 뒤에 오늘을 씁니다.
- 워커가 꺼져 있던 동안의 날을 따라잡고, 과거 분봉 받기가 바꾼 날은 그날만 다시 쓰고, 연구용 PC는 그날을 더 새 묶음으로 바꿉니다.
- 잘린 묶음, 해시가 맞지 않는 묶음, 시세 폴더에 아직 없는 날의 깨진 묶음을 거절하고 시세 폴더를 바꾸지 않습니다.
- 두 번째 실행은 서버의 묶음 폴더도 연구용 시세 폴더도 바꾸지 않습니다.
- 묶음 쓰기는 기본으로 꺼져 있고, 한도에 닿으면 새 묶음을 쓰지 않고 기다리며, 확인되지 않은 묶음은 지우지 않습니다. 영수증이 확인한 묶음만 지웁니다.
- 영수증이 묶음을 확인하기 전에는 아무리 오래된 날도 서버에서 지우지 않고, 해시가 다르거나 그 뒤 파일이 바뀐 날도 비우지 않으며, 최근 7일은 한도를 넘어도 둡니다. 한도에 닿으면 과거 분봉 받기가 기다렸다가 오래된 날이 비워지면 이어 가고, 비운 날은 다시 받지 않습니다. 디스크 여유 하한 아래에서는 과거 분봉 받기와 매매하지 않는 종목의 장 마감 뒤 다시 받기가 멈추고 매매 종목은 받습니다 (`tests/Stonk.Tests/MarketData/ServerWindowTests.cs`).
- `day.json`의 `recorded`가 없는 예전 파일이 읽히고, `recorded`가 든 파일을 그것을 모르는 읽는 쪽이 건너뜁니다.
- 올리는 유닛은 CI의 진짜 systemd에서 돌려 봅니다 (`tests/deploy/test-systemd.sh`, 가짜 rclone): 설정이 없을 때와 rclone이 없을 때 한 줄로 성공, 묶음 폴더는 읽고 워커의 다른 파일과 `stonk.env`는 못 읽음, 증권사 키가 넘어가지 않음, 실패하면 유닛만 실패하고 워커는 재시작되지 않음, 설정한 뒤에만 `install.sh`가 타이머를 켬, 영수증이 묶음의 크기와 SHA-256으로 0644로 쓰이고 워커 계정은 읽되 그 폴더에 쓰지 못함, 두 번 돌아도 묶음마다 한 줄.

확인하지 못한 것:

- **진짜 구글 드라이브와 진짜 rclone으로 올리고 받아 보지 않았습니다.** 위의 명령과 rclone 설정 물음의 순서는 rclone 문서를 따른 것이고 서버에서 돌려 보지 않았습니다. 처음 할 때 확인이 필요합니다.
- `scope`를 `drive.file`(rclone이 만든 파일만 보는 좁은 권한)로 두면 서버와 연구용 PC가 서로의 파일을 볼 수 있는지 확인하지 않았습니다. 그래서 `drive`를 적었습니다.
- 하루 묶음의 크기는 계산한 값입니다. 실제 서버에서 첫 묶음의 크기를 보십시오.
- **진짜 `rclone check`가 구글 드라이브에 대해 `--match` 파일을 위의 모양(한 줄에 파일 이름 하나)으로 쓰는지**는 CI의 가짜 rclone으로만 확인했습니다. 첫 실행 뒤 `cat /var/lib/stonk/sync-receipts/uploaded.tsv`로 줄이 생겼는지 보십시오. 줄이 없으면 워커는 아무 날도 비우지 않습니다 (안전한 쪽입니다).
- 진짜 서버의 워커가 장중에 `state/days/`에 감시 종목을 적는지는 첫 장이 지난 뒤 확인이 필요합니다 (`ls /var/lib/stonk-worker/market-data/state/days/`).
