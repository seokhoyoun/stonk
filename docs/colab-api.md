# Colab API로 규칙 탐색 돌리기 (운영팀용)

운영팀이 **연구용 PC에서 명령 하나로** Google Colab의 유료 **CPU + 고용량 RAM 런타임 하나**에 `stonk-research search`를 돌리는 법이다. 노트북 셀을 손으로 돌리지 않는다. 공식 Colab API(MCP, `https://colaboratory.googleapis.com/mcp`)를 `stonk-research colab` 명령이 대신 부른다. 윈도우와 리눅스에서 같은 명령이고, 브라우저 없이(headless) 돈다.

탐색 자체는 [rule-search.md](rule-search.md), 노트북으로 돌리던 예전 방법은 [colab.md](colab.md), API의 제약은 이슈 #77, 이 방식으로 바꾼 까닭은 #105에 있다.

## 한눈에

```text
연구용 PC (stonk-research colab search)                 Colab 런타임 하나 (CPU, 고용량 RAM, 8코어)
  1. 런타임 찾기 / 없으면 하나 만들기 (둘은 안 만듦)  ─▶  /content/stonk/
  2. 릴리스 받기 (런타임이 GitHub에서, SHA-256 확인) ─▶    tool/   stonk-research (리눅스용)
  3. 필요한 거래일만 묶어 24MB 조각으로 올리기       ─▶    input/  data/ risk/ feeds/ adjustments/
     + PC에 있는 체크포인트·시도 장부 올리기          ─▶    out/    search-checkpoint.json, search-ledger.json
  4. search 를 백그라운드로 띄우기 (nohup)            ─▶    run/    search.log, search.exit
  5. 60초마다 짧게 들여다보기, 5분마다 체크포인트 받기 ◀─
  6. 끝나면 결과 파일 받기 → 런타임 지우기             ◀─
```

- **런타임은 언제나 하나다.** 켜진 런타임이 없으면 하나 만들고, CPU 고용량 RAM 런타임이 하나 있으면 그것을 다시 쓴다. 둘 이상이거나 다른 종류(GPU 등)가 하나 있으면 **새로 만들지 않고 멈춘다** (`colab delete`로 정리한 뒤 다시).
- **탐색은 한 번의 API 호출 안에서 돌지 않는다.** 런타임에서 백그라운드로 띄우고, 상태 확인은 몇 초짜리 짧은 호출로 한다 (아래 "실행 단위").
- **결과는 출력 텍스트가 아니라 파일로** `--out` 폴더(연구용 PC)에 받는다.
- **끝나면 런타임을 지운다.** 실패해도, Ctrl+C로 멈춰도 지운다 (`--keep-runtime`을 줄 때만 남긴다). 켜 둔 만큼 컴퓨팅 유닛이 든다.

## 로그인 (운영팀 준비는 끝남)

Google Cloud 프로젝트의 Colab API 사용 설정, OAuth 클라이언트, 로그인 토큰은 운영팀이 이미 준비했다 (#105). 명령은 로그인을 아래 순서로 찾는다. **키와 토큰은 연구용 PC의 파일이나 환경 변수에만 둔다.** 명령줄 옵션으로 받지 않고, 저장소·이슈·로그에 남기지 않는다. 명령이 찍는 것은 "어디서 읽었는지"뿐이다.

| 순서 | 어디 | 형식 |
| --- | --- | --- |
| 1 | 환경 변수 `STONK_COLAB_ACCESS_TOKEN` | 액세스 토큰 그대로 (약 1시간짜리. 긴 탐색에는 2~4를 쓴다) |
| 2 | 환경 변수 `STONK_COLAB_CREDENTIALS` 가 가리키는 파일 | `authorized_user` JSON (`client_id`, `client_secret`, `refresh_token`, 있으면 `quota_project_id`) |
| 3 | 설정 파일 옆 `colab-credentials.json` (윈도우 `%APPDATA%\stonk-research\`, 리눅스 `~/.config/stonk-research/`) | 2와 같음. `colab login`이 여기에 쓴다 |
| 4 | gcloud의 `application_default_credentials.json` | `gcloud auth application-default login --client-id-file=<클라이언트 JSON> --scopes=https://www.googleapis.com/auth/colaboratory`이 쓰는 파일 |

`--credentials <파일>`을 주면 그 파일만 본다. 리눅스에서는 다른 사용자가 읽을 수 있는 로그인 파일을 읽지 않는다 (`chmod 600`).

이미 가진 토큰이 2~4의 어느 형식도 아니면, 받아 둔 OAuth 클라이언트 JSON(데스크톱 앱)으로 한 번 로그인한다:

```text
stonk-research colab login --client <OAuth 클라이언트 JSON 파일> --project <프로젝트 ID>
```

주소를 찍기만 한다. 그 주소를 아무 PC의 브라우저에서 열어 Colab Pro 계정으로 허용하고, 브라우저가 마지막에 열지 못한 주소(`http://127.0.0.1:…/?state=…&code=…`)를 통째로 복사해 콘솔에 붙인다 (연구용 PC의 브라우저면 저절로 끝난다). 권한 범위는 `https://www.googleapis.com/auth/colaboratory` 하나다. API가 권한 범위 부족(403)을 말하면 `--scope colaboratory,cloud-platform`으로 다시 로그인한다.

**프로젝트 ID**(할당량·과금이 붙는 Google Cloud 프로젝트, 비밀 아님)는 `--project`, 환경 변수 `STONK_COLAB_PROJECT`, 설정 파일 `config.json`의 `"colabProject"`, 로그인 파일의 `quota_project_id` 순서로 찾는다. 설정 파일에 한 번 적어 두면 편하다:

```json
{ "colabProject": "<프로젝트 ID>" }
```

## 실측 명령

릴리스의 `stonk-research`(이 기능이 든 태그 이상)로 돈다. 시세 폴더는 지금처럼 `stonk-research sync`로 맞춰 둔다.

**0. 확인** — 등급, 켜진 런타임, CPU 고용량 RAM을 쓸 수 있는지:

```text
stonk-research colab status
```

`CPU 고용량 RAM 런타임 (VARIANT_CPU/NONE/SHAPE_HIGHMEM): 쓸 수 있음`이 나와야 한다. 런타임이 0개여야 깨끗하다.

**1. 짧은 실측** — 3세대만, 같은 가짜 시세로 ([rule-search.md의 걸리는 시간](rule-search.md#걸리는-시간)과 같은 명령):

```text
stonk-research generate-synthetic --out fake --symbols 000001,000002,000003,000004,000005,000006,000007,000008,000009,000010,000011,000012,000013,000014,000015,000016,000017,000018,000019,000020,000021,000022,000023,000024,000025,000026,000027,000028,000029,000030 --from 2026-01-05 --days 60 --seed 42
stonk-research colab search -- --data fake --out colab-bench --cash 10000000 --symbols <위와 같은 30개> --population 40 --generations 3 --resume off --blocks on
```

**2. 실제 탐색** — 연구용 PC에서 쓰던 search 옵션을 `--` 뒤에 그대로 둔다:

```text
stonk-research colab search -- --data <시세 폴더> --out <결과 폴더> --cash <시작 금액> --risk-settings <Risk 값 파일> --blocks on
```

- `--` 앞은 이 명령의 옵션, 뒤는 `search`의 옵션이다. `--threads`를 주지 않으면 8을 붙인다.
- `--data`, `--risk-settings`, `--feed-history`, `--adjustments`는 연구용 PC의 경로를 준다. 명령이 그 파일을 런타임으로 옮기고 런타임의 경로로 바꿔 넘긴다. `--out`은 **연구용 PC의 폴더**이고 결과와 체크포인트가 여기로 온다.
- 이 명령의 옵션: `--poll 60s`(들여다보는 간격, 10m 이하), `--checkpoint-every 5m`(체크포인트를 받는 간격), `--max-replacements 2`(런타임이 사라졌을 때 새로 만들어 이어 갈 횟수), `--keep-runtime`(끝나도 지우지 않음. 다 보면 `colab delete`), `--tool-version <태그>`(런타임에 받을 릴리스. 기본은 이 명령의 판과 같다. 이어 하기는 같은 판끼리만 되므로 바꾸지 않는다).

**3. 정리가 필요할 때**:

```text
stonk-research colab delete --runtime runtimes/<이름>     # colab status 에 나온 이름
stonk-research colab delete --all
```

## 실행 단위 (API의 600초 제한)

`execute_code` 한 번은 600초에서 끊긴다. 그래서 **탐색은 호출 밖에서** 돈다.

- 런타임에 보내는 코드는 모두 몇 초 안에 끝나는 조각이다: 기계 확인과 릴리스 받기, 상태 보기, 입력 풀기, 탐색 띄우기(`nohup … &`, 따로 된 프로세스 묶음), 들여다보기, 멈추기, 결과 목록. 들여다보기는 `--poll` 간격(기본 60초)마다 한 번이고, 그때마다 새로 나온 탐색 출력(최대 40줄)을 콘솔에 `  | `를 붙여 보여 준다.
- **모든 호출에 새 executionId(UUID)를 넣는다.** 호출이 끊기면(DEADLINE_EXCEEDED, UNAVAILABLE) 같은 세션·같은 executionId로 다시 불러 붙기만 하므로 코드가 두 번 돌지 않는다. 한도 초과(RESOURCE_EXHAUSTED)나 연결 끊김은 2, 4, 8…초(최대 2분) 기다렸다 같은 호출을 다시 한다. 결과를 받은 executionId는 다시 쓰지 않는다.
- 런타임 만들기(`create_runtime`)도 같은 requestId로만 다시 불러, 끊겨도 런타임이 둘 생기지 않는다.
- 세션은 `runtimes/<이름>/sessions/stonk-research` 하나만 쓴다 (같은 세션의 호출은 차례로만 돈다).
- 연구용 PC의 명령이 죽어도(PC 재부팅 등) 런타임의 탐색은 계속 돈다. **같은 명령을 다시 돌리면** 같은 입력·옵션·판이면 같은 작업(job id)으로 알아보고 다시 띄우지 않고 붙는다. 다른 작업이 돌고 있으면 건드리지 않고 멈춘다.

## 데이터 전달

Drive를 거치지 않고 **연구용 PC의 시세 폴더에서 필요한 거래일만** 보낸다. 연구용 PC와 똑같은 시세라서 체크포인트를 PC와 Colab이 서로 이어 쓸 수 있다 (`sync`가 더한 `extra/` 묶음과 data.go.kr 종가까지 이미 들어 있다).

- 보내는 날: `--from`~`--to` 안의 거래일과 `--from` 바로 앞 거래일 하나(탐색이 전날 종가에 읽는다). `--from`/`--to`가 없으면 시세 폴더의 모든 날. 시세 폴더 맨 위의 파일들과 `--risk-settings`, `--adjustments`, `--feed-history` 폴더도 함께.
- 이것을 tar.gz 하나로 묶어(빠른 압축) **24MB 조각**(base64로 약 32MB, 요청당 50MB 미만)으로 런타임의 HTTP 경로(`get_runtime`의 connectionInfo, `PUT /api/contents/…`, `"chunk": 1, 2, …, -1`)에 올린다. 런타임이 SHA-256을 확인한 뒤 풀고, 다르면 처음부터 다시 올린다 (세 번까지).
- 다시 쓰는 런타임이 같은 묶음(같은 SHA-256)을 이미 가졌으면 올리지 않는다 (`upload-skipped`).
- 런타임 프록시 토큰(약 1시간)은 만료 5분 전이나 404를 받으면 `get_runtime`으로 새로 받는다.

## 체크포인트가 있는 곳

| 어디 | 무엇 |
| --- | --- |
| 런타임 `/content/stonk/out/search-checkpoint.json` | 탐색이 세대마다 쓰는 원본 |
| **연구용 PC `<--out>/search-checkpoint.json`** | `--checkpoint-every`(기본 5분)마다, 바뀌었을 때만 받아 둔 사본. 받은 뒤 JSON인지 확인하고 바꿔 놓는다. 끝날 때, 멈출 때도 받는다 |
| 연구용 PC `<--out>/search-ledger.json` | 시도 장부. 끝날 때와 멈출 때 받는다 |

- **새 런타임**에서는 탐색을 띄우기 전에 PC의 `search-checkpoint.json`과 `search-ledger.json`을 런타임의 `out/`에 올린다. 그래서 `--resume`(기본 켜짐)으로 끝낸 검증은 다시 돌지 않고, 시도 수 N도 이어 센다.
- 같은 작업이 돌던 런타임을 다시 쓰면 런타임의 체크포인트가 더 새것이므로 그것을 쓴다.
- 탐색 중에 런타임이 사라지면(NOT_FOUND) 새 런타임을 만들어 받아 둔 체크포인트로 이어 간다 (`--max-replacements`번까지). 그래도 안 되면 같은 명령을 나중에 다시 돌리면 된다.
- Ctrl+C: 런타임의 탐색에 SIGINT를 보내 체크포인트를 쓰게 하고(최대 90초 기다림), 그것과 장부, 로그를 받은 뒤 런타임을 지운다.

## 결과 회수

탐색이 끝나면 런타임에서 SHA-256을 함께 받아 확인하며 `--out`으로 파일을 받는다: `search-report.txt`, `search-ranking.json`, `recipe.json`, `daily.csv`, `search-checkpoint.json`, `search-ledger.json`, 그리고 탐색의 전체 출력 `colab-search.log`. 명령의 끝 코드는 탐색의 끝 코드와 같다 (0 성공, `no-trade`여도 0. 1 실패, 2 사용법 오류). `recipe.json`을 서버로 보내는 법은 [recipes.md](recipes.md#연구용-pc-레시피-올리기).

## 기록 (보고에 쓰는 줄)

명령은 자기 일을 `[colab <UTC 시각>] <일> 이름=값 …` 꼴로 콘솔과 `<--out>/colab-driver.log`에 남긴다. 토큰, 프록시 주소, 키는 남기지 않는다.

| 줄 | 값 |
| --- | --- |
| `pack` | 보낸 거래일 수(`days`), 첫날·끝날, 파일 수, 묶음 크기(`mb`), 묶는 데 걸린 초 |
| `runtime-created` / `runtime-reuse` | 런타임 이름, 종류, 만드는 데 걸린 초 |
| `install` | 릴리스 받기와 확인에 걸린 초, 런타임의 `nproc`, 쓸 수 있는 CPU(`affinity`), 메모리(`memGB`), 도구 판 |
| `upload` / `unpack` | 올린 크기, 요청 수, 걸린 초, 초당 MB / 푸는 데 걸린 초 |
| `resume-upload` | 올린 체크포인트·장부의 크기와 초 |
| `checkpoint-copied` | 받은 체크포인트의 크기와 초 |
| `fetched` | 받은 결과 파일마다 크기와 초 |
| `search-exit`, `runtime-deleted` | 탐색의 끝 코드, 런타임을 켜 둔 분(`minutes`, 유닛 어림) |

## 운영팀이 알려 줄 것

이슈에 아래를 적어 준다 (키, 토큰, 로그인 파일 내용, 프로젝트 밖의 개인 정보는 적지 않는다):

1. 쓴 태그(`stonk-research --version`)와 명령 줄(`--` 뒤 옵션 포함, 경로는 가려도 됨).
2. `colab-driver.log`의 `pack`, `runtime-created`, `install`, `upload`, `unpack`, `search-exit`, `runtime-deleted` 줄 그대로.
3. `search-report.txt`의 걸린 시간 줄과 "동시에 돌리는 검증 8개" 줄(`colab-search.log` 첫머리).
4. 짧은 실측이면 `search-ranking.json`의 SHA-256 (줄 끝 `\r`을 뺀 것. [rule-search.md](rule-search.md#걸리는-시간)의 값과 같아야 한다).
5. 문제가 났으면 콘솔의 마지막 20줄과 `[colab]` 실패 줄. 런타임이 남았는지(`colab status`)도.

## 이렇게 정한 까닭

- 유료 유닛이 있는 런타임 **하나**에서 `--threads 8`로 통째로 돈다 (#77에서 정함). 분산 워커가 아니다.
- 600초 제한, 같은 세션의 호출이 차례로만 도는 것, 출력이 잘리는 것 때문에 탐색은 백그라운드로 돌리고 결과는 파일로 받는다.
- `create_runtime`은 느리고 할당량이 있어서 다시 쓸 수 있으면 다시 쓰고, 끊겨도 같은 requestId로만 다시 부른다.
- 데이터는 Drive(약 258MB 전체) 대신 필요한 날만 PC에서 보낸다. PC와 같은 시세라 체크포인트를 주고받을 수 있고, 걸린 시간을 위 기록 줄로 잰다.
