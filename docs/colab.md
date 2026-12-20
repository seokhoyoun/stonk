# Colab에서 규칙 탐색 돌리기

> **운영팀은 이제 이 노트북 방법을 쓰지 않는다 (#105).** 연구용 PC에서 Colab API로 런타임을 띄워 돌리는 명령 `stonk-research colab search`와 그 순서, 로그인, 체크포인트 위치, 보고할 것은 [colab-api.md](colab-api.md)에 있다. 아래는 노트북에서 손으로 돌리는 예전 방법이고, 런타임 안에서 무엇을 하는지 보는 참고로 남긴다.

연구용 PC 대신 Google Colab Pro의 **CPU + 고용량 RAM 런타임 하나**(`nproc` 8)에서 `stonk-research search`를 통째로 돌리는 법이다. 노트북에서 셀을 손으로 실행한다 (API로 돌리는 법은 [colab-api.md](colab-api.md)). 탐색 자체는 [rule-search.md](rule-search.md), 시세 묶음은 [data-sync.md](data-sync.md)에 있다.

- **런타임 하나, `--threads 8`.** 여러 런타임으로 나눠 돌리지 않는다 (무료 등급은 분산 워커를 금지하고, 나누지 않아도 시간이 된다: 아래 "걸리는 시간"). GPU 런타임은 쓰지 않는다: 탐색은 GPU를 쓰지 않고 단위만 더 든다.
- **비밀이 없다.** 릴리스는 공개 저장소에서 받고, 탐색은 증권사·DART·data.go.kr 키를 쓰지 않는다. Drive는 Colab 화면에서 로그인해 붙인다. `--risk-settings` 파일에는 서버의 `Risk` 값만 담는다 (키가 든 설정 파일을 Drive에 올리지 않는다).
- **도구의 판**: `--blocks`는 v0.14.1에 없다. 조립식 규칙 6~8단계가 들어간 뒤의 태그를 쓴다. 이어 하기는 도구의 판이 같아야 되므로, 한 탐색은 끝까지 같은 태그로 돌린다.

## 셀 1: Drive 붙이기

```python
from google.colab import drive
drive.mount('/content/drive')
```

## 셀 2: 기계 확인

```bash
%%bash
nproc; lscpu | grep -E 'Model name|Thread\(s\) per core|Core\(s\) per socket'; free -h
ldconfig -p | grep -E 'libicuuc|libssl\.so\.3' || echo "ICU 또는 OpenSSL이 없음"
```

`nproc`가 8이 아니면 런타임 유형(CPU, 고용량 RAM)을 다시 고른다. 실행 파일은 .NET 없이 돌지만 ICU와 OpenSSL은 시스템 것을 쓴다 (없으면 `apt-get install -y libicu-dev`).

## 셀 3: 도구 받기와 SHA-256 확인

```bash
%%bash
set -euo pipefail
V=0.15.0   # 쓸 태그 (v 빼고)
cd /content
base=https://github.com/seokhoyoun/stonk/releases/download/v$V
curl -fsSLO $base/stonk-research-v$V-linux-x64.tar.gz
curl -fsSLO $base/stonk-research-v$V-linux-x64.tar.gz.sha256
sha256sum -c stonk-research-v$V-linux-x64.tar.gz.sha256   # 실패하면 쓰지 않는다
tar -xzf stonk-research-v$V-linux-x64.tar.gz
STONK_RESEARCH_NO_UPDATE_CHECK=1 ./stonk-research-v$V-linux-x64/stonk-research --version
```

실행 파일은 런타임의 로컬 디스크(`/content`)에 둔다. 런타임이 끊기면 이 셀부터 다시 한다.

## 셀 4: 시세를 로컬 디스크로

Drive의 하루 묶음 폴더(`stonk-data/daily`, 약 258MB)를 **로컬 디스크에 한 번 복사해** 거기서 가져온다. 탐색은 로컬의 시세 폴더만 읽는다 (Drive를 직접 읽지 않는다).

```bash
%%bash
set -euo pipefail
T=/content/stonk-research-v0.15.0-linux-x64/stonk-research
mkdir -p /content/archives
cp -r /content/drive/MyDrive/stonk-data/daily/. /content/archives/
STONK_RESEARCH_NO_UPDATE_CHECK=1 $T import-days --archives /content/archives --data /content/data
```

연구용 PC와 **같은 시세**여야 같은 순위가 나오고 PC의 이어 하기 파일을 쓸 수 있다. PC가 `sync`로 더하는 묶음(`extra/`)까지 넣었다면 그 묶음과 data.go.kr 종가(`mfHistory` 폴더)도 Drive에서 복사해 `sync --no-download --archives /content/archives --data /content/data --mf-history <복사한 폴더>`로 가져온다 (rclone 없이 된다). 시세가 다르면 탐색이 "다른 설정이나 다른 시세"라고 알리고 처음부터 돈다.

## 셀 5: 탐색

`--out`은 **Drive 폴더**다. 세대마다 쓰는 이어 하기 파일(`search-checkpoint.json`)이 거기 남으므로, 런타임이 끊기면 셀 1, 3, 4를 다시 하고 **이 셀을 같은 명령으로 다시 돌리면** 끝낸 검증은 다시 돌지 않고 이어서 돈다 ([rule-search.md의 이어 하기](rule-search.md#이어-하기)). 탐색 시간 한도(`--time-limit`, 기본 6시간)도 이어 센다.

```bash
%%bash
T=/content/stonk-research-v0.15.0-linux-x64/stonk-research
OUT=/content/drive/MyDrive/stonk-search/2026-12-20   # 탐색마다 다른 폴더. 이어 할 때는 같은 폴더
mkdir -p "$OUT"
export STONK_RESEARCH_NO_UPDATE_CHECK=1
$T search --data /content/data --out "$OUT" --threads 8 \
  --cash <시작 금액> --risk-settings /content/drive/MyDrive/stonk-search/risk.json \
  --blocks on   # 그 밖의 옵션은 연구용 PC에서 쓰던 그대로
```

- 첫 줄에 "동시에 돌리는 검증 8개"가 찍혀야 한다.
- `--threads`는 결과를 바꾸지 않고 이어 하기의 확인값에도 들어가지 않는다. 같은 태그, 같은 시세, 같은 옵션이면 연구용 PC에서 시작한 탐색을 이 폴더에 그 PC의 `search-checkpoint.json`을 두고 이어 돌려도 되고, 그 반대도 된다.
- 시도 장부(`search-ledger.json`)도 `--out`에 있다. 같은 남겨 둔 기간을 다시 탐색할 때는 같은 폴더(또는 그 장부를 복사한 폴더)를 써야 시도 수 N이 바르게 쌓인다 ([rule-search.md의 시도 장부](rule-search.md#시도-장부)).

## 결과

결과는 셀 출력이 아니라 `--out` 폴더의 파일로 본다 (긴 셀 출력은 잘릴 수 있다).

| 파일 | 뜻 |
| --- | --- |
| `search-report.txt` | 사람이 읽는 보고서 (순위, 기준, 걸린 시간) |
| `search-ranking.json` | 순위 전체 |
| `recipe.json` | 1등 또는 `no-trade`. 서버로 보내는 법은 [recipes.md](recipes.md#연구용-pc-레시피-올리기) |
| `daily.csv` | 기간의 날마다 감시 종목 수와 그중 시세가 있는 수 |
| `search-checkpoint.json`, `search-ledger.json` | 이어 하기 상태와 시도 장부 (지우지 않는다) |

## 걸리는 시간

[rule-blocks.md 5.2](rule-blocks.md#52-새-탐색의-어림)의 잰 값에서 늘린 어림: 1년치(250거래일) × 30종목, 후보 6,000~12,000개를 8스레드로 **약 13~36분**. 지금 기본값(세대마다 40개 × 15세대 × 접기 3, 많아야 1,800개)은 더 짧다. Colab의 vCPU 하나의 속도와 8스레드의 효율은 아직 재지 않았다. 처음 한 번은 보고서의 걸린 시간을 보고 이 어림을 고친다.
