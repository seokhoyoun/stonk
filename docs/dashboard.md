# 상태 페이지 (암호화, GitHub Pages)

서버는 밖에서 접속할 수 없습니다. 그래서 서버가 지금 어떤지(DryRun인지, 어느 레시피로 매매하는지, 살아 있는지, 무엇을 샀는지)를 한 페이지에서 보려고, **서버가 암호화한 상태 파일을 공개 저장소에 올리고, 페이지가 브라우저 안에서 그것을 풉니다.** 암호는 소유자가 페이지에 직접 넣습니다 (소유자 결정).

- [한눈에](#한눈에)
- [페이지에 보이는 것](#페이지에-보이는-것)
- [어디에도 보이지 않는 것](#어디에도-보이지-않는-것)
- [암호화](#암호화)
- [서버: 상태 파일을 쓰는 쪽 (워커)](#서버-상태-파일을-쓰는-쪽-워커)
- [서버: 올리는 쪽 (stonk-status-publish)](#서버-올리는-쪽-stonk-status-publish)
- [페이지 (site/)](#페이지-site)
- [한 번 해야 하는 일](#한-번-해야-하는-일)
- [미리 보기 (지어낸 데이터)](#미리-보기-지어낸-데이터)
- [확인한 것과 확인하지 못한 것](#확인한-것과-확인하지-못한-것)

## 한눈에

```text
서버                                                                   GitHub
워커 (stonk)                         stonk-status-publish (stonk-status)  seokhoyoun/stonk-status (공개)        GitHub Pages (이 저장소의 site/)
5분마다, 장 시작·마감 때            5분마다, 바뀐 것만                    status.enc.json  ─── 브라우저가 받음 ──> 암호를 넣으면
/var/lib/stonk-worker/status/  ───> GitHub API (curl)  ───────────────>  (커밋 하나만 남김)                    브라우저 안에서 풀어 보임
status.enc.json (암호화됨)           자기 토큰 (그 저장소만 씀)
```

- **워커는 GitHub와 말하지 않습니다.** 워커는 자기 상태 폴더에 암호화된 파일을 쓰기만 합니다 (디스크만). 증권사도 부르지 않습니다. 기본으로 꺼져 있습니다 (`StatusSnapshot__Enabled=true`로 켭니다).
- **올리는 일은 따로 된 유닛**(`stonk-status-publish`)이 자기 계정(`stonk-status`)과 자기 환경 파일(`/etc/stonk-status/status.env`)의 토큰으로 합니다. 그 토큰은 상태 저장소 하나만 쓸 수 있습니다. 이 유닛은 워커의 `stonk.env`(증권사 키, 상태 암호)를 볼 수 없고, 워커를 시작하거나 멈추거나 재시작하지 않으며, 워커는 이 유닛이 있는지도 모릅니다. 실패는 로그 한 줄입니다.
- **페이지는 데이터를 갖지 않습니다.** 암호화된 파일을 받아 브라우저 안에서 풉니다. 암호는 어디로도 보내지 않습니다. 다른 곳의 스크립트, 글꼴, 추적기가 없습니다.

## 페이지에 보이는 것

위에서부터 차례로 (소유자가 먼저 보는 순서: 매매 방식, 서버가 살아 있는지, 오늘의 돈, 지난 날들, 그리고 자주 바뀌지 않는 참고 표):

| 무엇 | 뜻 |
| --- | --- |
| **매매 방식** (가장 크게) | `가상 체결 (DryRun)` (검은 글자) 또는 `실제 주문` (빨간 글자). 킬 스위치(`Risk:TradingEnabled=false`)가 켜져 있으면 `매매 중지` 줄이 더 붙습니다 |
| **서버 상태** | 한 줄: 맨 앞에 굵게 `서버 정상`, 그 옆에 `최근 업데이트: N분 전`과 시각(한국 시간). **업데이트 간격 2번 + 10분**(기본 20분)이 넘으면 갈색 굵은 글자로 `서버 응답 없음: N분째 업데이트 없음`이라고 쓰고, 다음 줄에 기준과 이유(서버나 프로그램이 멈췄거나 업로드가 실패했을 수 있음)를 씁니다. 프로그램이 종료하면서 남긴 마지막 업데이트는 `프로그램 종료`와 그 설명 줄입니다. 버전, 커밋, 프로그램 시작 시각도 여기 있습니다. 상태를 쓴 계기(시작, 정기, 장 상태 변화 등)는 보이지 않습니다 |
| 보유 종목 | 표: 계좌 구분(**가상** 계좌 또는 **실제** 계좌: 이 프로그램의 주문 기록 기준, 증권사 잔고 아님), **당일 실현손익**(수수료·세금 차감 후, 이 표에서 한 단계 큰 굵은 글자), 기준일, 예수금, 최근 시세 수신 시각. 그 아래 종목별 표: 종목, 보유수량, 평균단가, 현재가, 평가금액, 평가손익, 수익률(%). 휴대전화에서는 평가손익·수익률·평가금액이 종목 바로 옆에 옵니다(증권사 앱의 잔고 화면처럼, 옆으로 밀지 않아도 보이게). 평가금액·평가손익·수익률은 페이지가 수량, 평균단가, 현재가로 계산합니다(수수료·세금 전). 현재가를 모르면 `-` |
| 당일 주문 내역 | 시각, 구분(가상/실제), 종목(이름과 코드), 매매 구분, 주문수량, 주문가, 주문 사유(전략 신호 / 장 마감 전 청산), 상태(체결, 미체결 (취소), 거부 등). 주문 사유 상세는 접어 둡니다 |
| 당일 체결 내역 | 가상 체결의 시각, 구분, 종목(이름과 코드), 매매 구분, 체결수량, 체결가, 체결금액, 수수료·세금, 실현손익 |
| 일별 손익 | 최근 최대 60일(`StatusSnapshot__RecentDays`)의 **가상** 하루 결과. 위에 차트 두 개(아래), 그 아래 표: 날짜, 실현손익(수수료·세금 차감 후), 평가금액, 주문 수, 체결 수, 그날 매매한 레시피. DryRun이 꺼져 있으면 비어 있고 그 이유를 씁니다 (가상 기록을 읽지 않고, 실제 주문의 일별 결과는 아직 따로 기록하지 않습니다) |
| 시장 정보 | 참고 표: 날짜, 장 상태(장 시작 전, 장중, 장 마감, 휴장, 확인 불가), 개장 여부(개장일 / 휴장일), 정규장 시간, 신규 매수 마감, 장 마감 전 일괄 청산 시각 |
| 레시피 | 참고 표: 적용 여부(`적용 중` / `미적용`과 미적용 사유), 레시피 ID, 전략 유형(한국어 이름 옆에 원래 이름, 예: `장 초반 고가 돌파 opening-range-breakout`), 설정값(한 줄에 하나, 예: `구간(분): 15 rangeMinutes`, `청산 시각(장 시작 후 분): 300 (14:00) exitByMinute`), 유효 기간, 생성 일시, 파일 해시(SHA-256), 백테스트 결과(`evidence`, 참고용, 접어 둠). 보유 종목 청산 전까지 앞의 레시피로 매매하는 동안에는 `현재 매매 중인 레시피`도 씁니다 |

`새로고침`과 `암호 삭제`는 맨 위 줄 오른쪽에 있습니다(긴 페이지의 끝까지 내려가지 않아도 되게). 다시 받는 동안에는 그 옆에 작게 `불러오는 중…`이라고 쓰므로 페이지가 한 줄씩 밀려 내려가지 않습니다. 다시 받아 그려도 읽던 자리가 남습니다: 옆으로 민 표는 그 자리에, 키보드로 고른 차트와 그날은 그대로.

가상인지 실제인지는 글자로 씁니다: 주문과 체결 표의 `구분` 칸(`가상` / 빨간 `실제`), 보유 종목의 `계좌 구분` 줄, 일별 손익 위의 한 줄. 페이지는 1분마다(페이지를 보고 있을 때만) 다시 받습니다. 용어는 증권사 앱과 거래 내역서에서 흔히 쓰는 말(예수금, 평균단가, 현재가, 평가손익, 미체결, 신규 매수 등)로 씁니다.

**차트**: 일별 손익 위에 `평가금액 추이`(하루 한 점의 꺾은선, 마지막 값을 차트에 씀)와 `일별 실현손익`(하루 한 막대, 이익 빨강·손실 파랑, 0 선). 페이지가 직접 그리는 SVG입니다(라이브러리 없음, CSP 그대로, 인라인 스타일 없음). 얇은 선, 선 아래 채움·그라데이션·애니메이션 없음, 회색 축 글자, y축은 눈금 몇 개(값이 10만 원 이상이면 `만원` 단위, 아니면 `원`), x축은 처음·가운데·마지막 날. 하루를 가리키거나 누르면 차트 아래 줄에 그날 값이 나오고(기본은 마지막 날), 다른 차트도 같은 날로 따라갑니다. 차트에 Tab으로 들어가면 ←, →, Home, End로 날을 옮깁니다. 값 줄은 높이가 정해져 있어 값이 바뀌어도 아래가 움직이지 않습니다. 가리키는 날은 바로 바뀝니다(움직임 없음). 차트는 상태 칸의 실제 폭으로 그리므로 휴대전화에서도 글자 크기가 그대로이고, 화면 폭이 바뀌면 다시 그립니다. 이틀보다 적으면 빈 차트 대신 `데이터가 쌓이면 표시됩니다`라고 씁니다. 상태 파일의 일별 목록은 기본 60일로 늘렸습니다(`StatusSnapshot__RecentDays`, 0~60. 칸은 그대로, 목록만 길어짐. 하루가 약 300바이트라 60일도 20KB 안쪽).

**종목 이름**: 보유 종목, 주문, 체결의 종목은 `이름 코드`로 보입니다(예: 지어낸 `예시전자 000001`). 이름은 **워커가 이미 읽는 감시 종목 피드(Malphite, `MalphiteFeed:FeedFilePath`)의 `name`** 에서만 옵니다. 증권사를 새로 부르지 않습니다. 피드 파일은 바뀌었을 때만 다시 읽고, 워커가 도는 동안 한 번 본 이름은 기억합니다(오늘 피드에서 빠진 보유 종목도 이름이 남도록). 피드에 없던 종목, 피드가 꺼져 있을 때(`MalphiteFeed:Enabled=false`), 피드 파일이 없거나 깨졌을 때는 이름이 `null`이고 페이지는 코드만 씁니다. 이름은 40자에서 자릅니다.

**모양**: 흰 바탕, 검은 글자, 밝은 화면만. 증권사 거래 내역서처럼: 칸은 굵은 제목 하나, **모든 표는 칸마다 1px 회색 테두리**와 표 위의 진한 2px 선(라벨 칸과 머리글 칸은 아주 옅은 회색 바탕), 각진 모서리, 숫자는 오른쪽 정렬과 같은 폭의 숫자. 넓은 화면에서는 라벨|값 표(계좌, 시장 정보)가 한 줄에 두 쌍씩, 휴대전화에서는 한 쌍씩입니다. 카드, 둥근 모서리, 그림자, 배지, 아이콘, 그라데이션은 없습니다. 글꼴은 `"Malgun Gothic", "맑은 고딕"`, 없으면 기기의 기본 고딕 (밖에서 글꼴을 받지 않습니다). 글자 크기는 28(매매 방식, 휴대전화 24), 16(칸 제목, 당일 실현손익), 14(본문, 표, 차트 제목), 12(라벨과 메모) 네 가지. 칸 사이는 넓게(44px, 휴대전화 36px), 제목과 그 표 사이는 좁게(10px). 색은 뜻이 있을 때만: 실제 주문(빨강), 서버 응답 없음(갈색), 매수·오름·이익(빨강), 매도·내림·손실(파랑). 휴대전화에서는 넓은 표를 옆으로 밀고, 첫 칸(종목, 시각, 날짜)은 제자리에 남습니다.

**누르고 가리킬 때**: 단추는 누르는 순간 살짝 작아지고(0.12초), 마우스가 있는 기기에서만 가리키면 옅은 회색이 됩니다(터치에서는 눌린 색이 남지 않게). 키보드로 옮기면 모든 단추, 입력 칸, 차트, 접은 글에 2px 검은 테두리가 보입니다(마우스로 누를 때는 안 보임). 표의 줄은 가리키면 아주 옅은 회색. 그 밖의 움직임(나타나기, 펼치기, 숫자 세기)은 없습니다. 기기에서 "동작 줄이기"를 켜면 단추의 움직임과 색 바뀜도 없앱니다.

틀린 암호, 없는 파일, 받지 못함은 그대로 씁니다: "암호가 올바르지 않습니다", "상태 파일이 없습니다", "상태 파일을 받지 못했습니다 (네트워크 오류)".

## 어디에도 보이지 않는 것

상태에는 **정해진 칸만** 들어갑니다. 로그 줄을 옮기지 않습니다. 다음은 상태 파일에도, 페이지에도, 올리는 유닛의 로그에도 없습니다:

- 증권사 키와 시크릿(`TOSS_CLIENT_ID`, `TOSS_CLIENT_SECRET`), 접근 토큰, 계좌 식별값(`TOSS_ACCOUNT_SEQ`)과 계좌 번호
- 상태 암호, GitHub 토큰
- 서버의 주소(IP, 호스트 이름), 서버의 폴더 경로
- 증권사 주문 번호, 증권사의 오류 메시지

시험 `StatusSnapshotTests`가 지킵니다: 키, 시크릿, 계좌, 암호, 주소 같은 이름의 설정 값이 상태 JSON에 나오면 실패하고, 상태의 칸 이름이 허락된 목록 밖이면 실패합니다(새 칸은 그 목록에 일부러 더해야 합니다). 레시피의 `numbers`와 `evidence`는 레시피 파일에 있는 그대로입니다. 보유, 주문, 체결의 `name`(종목 이름)은 일부러 더한 칸입니다: 감시 종목 피드의 공개된 회사 이름일 뿐 비밀이 아닙니다.

금액(가상 현금, 보유, 손익)은 **암호화된 안쪽에만** 있습니다. 암호화된 파일의 바깥(누구나 보는 부분)에는 형식 이름, 반복 횟수, salt, nonce, 암호문뿐입니다. 파일의 크기는 보이므로 주문이 많은 날 파일이 조금 커지는 것은 누구나 알 수 있습니다.

## 암호화

브라우저의 WebCrypto가 그대로 풀 수 있는 방식입니다.

| 단계 | 방식 |
| --- | --- |
| 암호 → 키 | PBKDF2-HMAC-SHA256, **600,000번**, 16바이트 salt (매번 새로), 256비트 키. 암호는 유니코드 NFC로 맞춘 뒤 UTF-8 (기기마다 한글 입력이 달라도 같은 키) |
| 암호화 | AES-256-GCM, 12바이트 nonce (매번 새로), 128비트 태그, 덧붙인 데이터(additional data) `stonk-status/v1` |
| 파일 | 아래 JSON. `data`는 암호문 뒤에 태그를 붙인 것의 base64 |

```json
{
  "format": "stonk-status-encrypted",
  "version": 1,
  "kdf": "PBKDF2-SHA256",
  "iterations": 600000,
  "salt": "<base64, 16바이트>",
  "cipher": "AES-256-GCM",
  "nonce": "<base64, 12바이트>",
  "data": "<base64, 암호문 + 태그>"
}
```

- 쓰는 쪽: `src/Stonk.Worker/Status/StatusEncryption.cs`. 푸는 쪽: `site/status-crypto.js` (페이지가 쓰는 바로 그 파일).
- 틀린 암호와 바뀐 파일은 GCM 태그에서 똑같이 실패합니다. 페이지는 "암호가 올바르지 않습니다 (또는 파일이 변조되었습니다)"라고 씁니다. 반쯤 풀린 내용을 보이는 일은 없습니다.
- 페이지는 반복 횟수를 100,000 ~ 10,000,000 밖이면 받지 않습니다.

**암호는 길고 무작위여야 합니다.** 암호화된 파일은 공개 저장소에 있으므로 누구나 내려받아 집에서 암호를 맞춰 볼 수 있습니다(오프라인 대입). 그것을 막는 것은 암호의 길이뿐입니다. PBKDF2 600,000번은 한 번 맞춰 보는 값을 비싸게 할 뿐, 짧거나 사람이 지은 암호를 지켜 주지 못합니다.

- **`openssl rand -base64 32`로 만든 44자 같은 무작위 암호**를 씁니다. 워커는 20자보다 짧은 암호를 받지 않습니다 (상태를 쓰지 않고 경고 한 줄).
- 다른 곳에서 쓰는 암호를 쓰지 않습니다.
- 암호는 서버의 `/etc/stonk/stonk.env`(root, 0600)와 소유자의 비밀번호 관리자에만 둡니다. 이 저장소, 이슈, 풀 리퀘스트, 채팅에 적지 않습니다.
- 암호가 새었다고 생각되면 `stonk.env`의 암호를 바꾸고 워커를 재시작합니다. 다음 상태부터 새 암호로 암호화됩니다. 상태 저장소는 커밋을 하나만 남기므로 옛 암호의 파일은 브랜치에서 곧 사라집니다(GitHub가 지우기 전까지 옛 커밋을 아는 사람은 받을 수 있습니다).
- 페이지의 "이 브라우저에 암호 저장"은 암호를 그 브라우저의 `localStorage`에 그대로 둡니다. 혼자 쓰는 기기에서만 켭니다. "암호 삭제"가 지웁니다.

## 서버: 상태 파일을 쓰는 쪽 (워커)

| 설정 (`/etc/stonk/stonk.env`) | 기본값 | 뜻 |
| --- | --- | --- |
| `StatusSnapshot__Enabled` | `false` | 켜면 상태 파일을 씁니다 |
| `StatusSnapshot__Passphrase` | (없음) | 암호. 20자 이상. 로그에 쓰지 않습니다 |
| `StatusSnapshot__FilePath` | `/var/lib/stonk-worker/status/status.enc.json` | 파일. 그 폴더는 워커가 만듭니다(0750). 그 위 폴더(`StateDirectory`)는 만들지 않습니다 |
| `StatusSnapshot__IntervalMinutes` | `5` | 적어도 이만큼마다 새로 씁니다 (1~60) |
| `StatusSnapshot__RecentDays` | `60` | 일별 손익(차트와 표)에 가상 결과를 며칠 보일지 (0~60) |

언제 쓰는가: 워커가 시작할 때, `IntervalMinutes`마다, 장이 열리거나 닫힐 때(장 상태가 바뀔 때), 가상 하루 결과 파일이 새로 생길 때(장 마감 뒤 그날을 마감할 때), 워커가 멈출 때(마지막 보고). 30초마다 "쓸 때가 됐는지"만 봅니다 (시계와 폴더 목록 하나).

무엇을 읽는가 (**읽기만 합니다**. `OrderExecutor`, RiskGuard, DryRun 문, 장 마감 전 정리, 레시피 문은 건드리지 않습니다):

- DryRun과 킬 스위치: 시작할 때 정해진 설정.
- 장 상태: 장 운영 정보가 이미 안 것(`IMarketCalendar.GetDay`, 증권사를 부르지 않음).
- 레시피: 레시피 파일을 워커와 같은 검사(`RecipeFile`)로, `recipe check`처럼. **DryRun이 꺼져 있으면 매매 규칙처럼 읽지도 않습니다.**
- 가상 계좌(DryRun): 디스크의 `virtual-state.json`과 `virtual-result-*.json`. 가상 계좌는 파일을 통째로 바꿔 쓰므로(임시 파일 → 이름 바꾸기) 반쯤 쓴 파일을 읽지 않습니다. 살아 있는 가상 계좌 객체와 그 잠금은 쓰지 않습니다.
- 종목 이름: 감시 종목 피드 파일(`StatusStockNames`). 그 파일이 바뀌었을 때만 다시 읽습니다. 증권사를 부르지 않습니다.
- 실제 주문(DryRun 꺼짐): 주문 기록(`OrderLedger`)이 가진 오늘의 주문과 보유의 복사본. 그 잠금은 목록 하나를 복사하는 동안만 잡습니다.

매매 루프를 막거나 늦추지 않는 방법: 따로 된 작업(`StatusSnapshotService`)이 돌고, 매매 루프는 그것을 기다리지 않습니다. 키를 만드는 일(일부러 느림, 한 번에 1초 안쪽)은 스레드 풀의 자기 스레드에서 합니다. 디스크만 쓰고 네트워크를 쓰지 않습니다. 어떤 실패도 로그 한 줄로 끝나고 다음 간격에 다시 합니다.

파일은 같은 폴더의 `.status.enc.json.tmp`로 다 쓴 뒤 이름을 바꿉니다. 권한: 폴더 `0750`, 파일 `0640`, 둘 다 `stonk:stonk`. 올리는 유닛이 `stonk` 그룹으로 이것만 읽습니다.

로그 (`journalctl -u stonk-worker`):

```text
Status snapshot is on: an encrypted status file is written to /var/lib/stonk-worker/status/status.enc.json every 5 minute(s) and when the market opens or closes. Publishing it is a separate unit (docs/dashboard.md).
Status snapshot is on but nothing is written: StatusSnapshot:Passphrase is shorter than 20 characters (...). The trading loop is not affected.
Status snapshot: could not write ... Trying again at the next tick. The trading loop is not affected.
```

## 서버: 올리는 쪽 (stonk-status-publish)

`deploy/linux`에 있고 `install.sh`가 설치합니다.

| 파일 | 하는 일 |
| --- | --- |
| `/usr/local/bin/stonk-status-publish` | 상태 파일을 한 번 올립니다 (아래) |
| `stonk-status-publish.service` | 위 스크립트를 `stonk-status` 계정으로, 가장 낮은 CPU·디스크 우선순위와 4분 제한으로 돌립니다. 워커의 유닛과 어떤 의존도 없습니다. 워커의 상태 폴더 가운데 `status/` 하나만 읽기 전용으로 보이고(`TemporaryFileSystem` + `BindReadOnlyPaths`), `/etc/stonk`, `/opt/stonk`, 가격 묶음 쪽의 설정과 rclone 로그인은 보이지 않습니다 |
| `stonk-status-publish.timer` | 5분마다 (매 0, 5, 10…분 30초쯤) |
| `/etc/stonk-status/status.env` | 상태 저장소(`owner/name`)와 토큰 (root, 0600). 워커의 `stonk.env`와 다른 파일입니다 |
| `/var/lib/stonk-status/last-published` | 마지막으로 올린 파일의 SHA-256 (`stonk-status`, 0700 폴더) |

한 번 돌 때 하는 일:

1. 설정이 없으면 `not configured`, 파일이 아직 없으면 `no status file … yet`을 한 줄 남기고 성공으로 끝납니다.
2. 파일을 복사해 와서 **암호화된 상태 파일의 모양인지** 봅니다 (정해진 여덟 칸, `stonk-status-encrypted`). 아니면(예: 암호화되지 않은 파일) **올리지 않고** 실패로 끝납니다. 1MB를 넘는 파일도 올리지 않습니다.
3. 지난번에 올린 것과 같은 바이트면 `unchanged`로 끝납니다 (GitHub에 요청하지 않음).
4. GitHub API(`curl`): 브랜치의 지금 커밋을 읽고 → 그 커밋의 파일(README)에 상태 파일을 더한 트리를 만들고 → **부모가 없는** 커밋을 만들고 → 브랜치를 그 커밋으로 옮깁니다(`force`). 그래서 상태 저장소의 브랜치에는 언제나 **커밋이 하나**뿐이고, 저장소가 끝없이 커지지 않습니다. 옛 커밋은 GitHub가 정리합니다.
5. 토큰은 `curl`의 표준 입력으로 넘깁니다. 명령줄(다른 계정이 볼 수 있는 곳)에도, 로그에도, 파일에도 쓰지 않습니다.

로그 (`journalctl -u stonk-status-publish`):

| 줄 | 뜻 | 유닛 |
| --- | --- | --- |
| `not configured …` | `status.env`에 저장소나 토큰이 없음 | 성공 |
| `no status file at … yet …` | 워커가 아직 쓰지 않음 (`StatusSnapshot__Enabled`) | 성공 |
| `unchanged since the last publish …` | 같은 파일 | 성공 |
| `published status.enc.json to <저장소> (<브랜치>, commit …, N bytes).` | 올림 | 성공 |
| `refused: … is not an encrypted status file …` | 암호화된 파일이 아님. 올리지 않음 | 실패 |
| `publish failed at <단계> (HTTP <코드>: <GitHub의 메시지>) …` | 토큰, 권한, 네트워크 등. 다음 실행이 다시 함 | 실패 |

## 페이지 (site/)

| 파일 | 하는 일 |
| --- | --- |
| `site/index.html`, `style.css` | 페이지. 콘텐츠 보안 정책(CSP)으로 이 사이트의 스크립트와 스타일만 돌고, 밖으로 나가는 요청은 상태 파일을 받는 GET(`https:`)뿐입니다 |
| `site/config.js` | **상태 저장소의 위치를 정하는 한 곳** (`STATUS_REPOSITORY`, `STATUS_BRANCH`, `STATUS_PATH`). 파일은 `https://raw.githubusercontent.com/<저장소>/<브랜치>/<파일>`에서 받습니다 |
| `site/status-crypto.js` | 푸는 코드 (WebCrypto만) |
| `site/status-view.js` | 화면과 차트(SVG). 파일의 값은 모두 글자(`textContent`)로만 넣습니다 |
| `site/app.js` | 받기, 암호, 저장, 1분마다 다시 받기, 화면 폭이 바뀌면 차트 다시 그리기 |
| `site/tests/`, `site/dev/` | 시험과 미리 보기 도구. 배포하지 않습니다 |

`raw.githubusercontent.com`은 공개 저장소의 파일을 몇 분 캐시합니다. 그래서 페이지의 "최근 업데이트"는 실제보다 몇 분 늦을 수 있고, "서버 응답 없음"의 기준(간격 2번 + 10분)에 그만큼을 넣었습니다.

배포: `.github/workflows/pages.yml`. `site/`가 바뀐 `main`의 푸시(또는 손으로 실행)에서 페이지를 시험하고, 페이지 파일만 모아 GitHub Pages로 올립니다. 풀 리퀘스트에서는 시험하고 묶기만 합니다.

## 한 번 해야 하는 일

사람이 할 일입니다. 순서대로 합니다. 암호와 토큰은 어디에도 적지 마십시오.

### GitHub에서

1. **상태 저장소**(`seokhoyoun/stonk-status`, 공개, README 하나): 이미 있습니다. 그 브랜치(`main`)에 **브랜치 보호 규칙을 걸지 않습니다** (올리는 유닛이 매번 브랜치를 강제로 옮깁니다). 다른 파일을 두지 않습니다.
2. **토큰 만들기**: GitHub → Settings → Developer settings → Personal access tokens → **Fine-grained tokens** → Generate new token.
   - Resource owner: 자기 계정. Expiration: 원하는 기간 (끝나기 전에 새로 만들어 `status.env`를 바꿉니다).
   - Repository access: **Only select repositories** → `stonk-status` 하나.
   - Permissions → Repository permissions → **Contents: Read and write**. 다른 권한은 주지 않습니다 (Metadata: Read-only는 저절로 붙습니다).
   - 만든 토큰은 바로 아래 서버의 `status.env`에만 붙여 넣습니다.
3. **이 저장소(stonk)의 Pages 켜기**: Settings → Pages → Build and deployment → Source: **GitHub Actions**. 그다음 Actions → Pages → Run workflow(main)로 한 번 돌리거나, `site/`를 바꾸는 다음 병합을 기다립니다. 페이지 주소는 `https://seokhoyoun.github.io/stonk/`입니다.

### 서버에서

1. **새 스크립트와 유닛을 설치합니다.** `install.sh`를 다시 돌립니다 (안전합니다. 있는 `stonk.env`, `sync.env`, `status.env`는 그대로 둡니다). `stonk-status` 계정과 `/etc/stonk-status/status.env`가 생기고, 타이머는 아직 켜지지 않습니다.

   ```bash
   git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
   ```

2. **암호를 만들고 워커의 상태 쓰기를 켭니다.** 암호는 소유자의 비밀번호 관리자에도 넣어 둡니다(페이지에 넣을 것). 워커가 이 기능이 있는 릴리스(이 변경이 든 첫 릴리스 이후)여야 합니다.

   ```bash
   openssl rand -base64 32          # 나온 한 줄이 암호
   sudoedit /etc/stonk/stonk.env
   #   StatusSnapshot__Enabled=true
   #   StatusSnapshot__Passphrase=<위의 한 줄>
   sudo systemctl restart stonk-worker          # 장 밖에서
   journalctl -u stonk-worker -n 50 --no-pager | grep 'Status snapshot'
   sudo ls -l /var/lib/stonk-worker/status/
   ```

   `Status snapshot is on: …`이 보이고 `status.enc.json`이 생기면 됩니다.

3. **올리는 쪽의 저장소와 토큰을 적습니다.**

   ```bash
   sudoedit /etc/stonk-status/status.env
   #   STONK_STATUS_REPO=seokhoyoun/stonk-status
   #   STONK_STATUS_TOKEN=<GitHub에서 만든 토큰>
   ```

4. **타이머를 켜고 한 번 돌려 봅니다.** `install.sh`를 다시 돌리면 설정된 것을 보고 타이머를 켭니다. 손으로 켜도 됩니다.

   ```bash
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch     # 또는: sudo systemctl enable --now stonk-status-publish.timer
   sudo systemctl start stonk-status-publish.service
   journalctl -u stonk-status-publish -n 20 --no-pager
   systemctl list-timers stonk-status-publish.timer
   ```

   `published status.enc.json to seokhoyoun/stonk-status (main, commit …)`이 보이면 됩니다. 상태 저장소에 `status.enc.json`이 생기고 커밋은 하나뿐입니다.

5. **페이지를 열고** 암호를 넣습니다. 매매 방식, 최근 업데이트(몇 분 전, 서버 정상), 레시피가 보이면 끝입니다.

끄려면: `sudo systemctl disable --now stonk-status-publish.timer`(올리기만 멈춤), `StatusSnapshot__Enabled=false`와 워커 재시작(상태 쓰기도 멈춤). 상태 저장소의 파일을 지우려면 GitHub에서 그 파일을 지웁니다. 어느 쪽도 매매에 영향이 없습니다.

## 미리 보기 (지어낸 데이터)

서버 없이 페이지를 볼 수 있습니다. 데이터는 `site/dev/sample-snapshot.js`의 **지어낸 값**(지어낸 30일의 일별 결과 포함, 차트가 보이도록)이고, 암호도 아무것이나 지어서 씁니다. 저장소 폴더에서 (node 20 이상, python 3):

```bash
STONK_STATUS_PASSPHRASE='made-up preview passphrase 123' node site/dev/make-sample.js site/sample.enc.json
python3 -m http.server 8000 --directory site
# 브라우저: http://localhost:8000/?file=sample.enc.json  → 암호 칸에 위와 같은 지어낸 암호
```

- `--live`(실제 주문 모드, 일별 손익 비어 있음), `--stale`(95분 전 업데이트), `--stopping`(프로그램이 종료하며 남긴 업데이트)을 붙이면 그 모습을 봅니다.
- 암호 없이 화면만 보려면 `http://localhost:8000/dev/preview.html` (지어낸 데이터를 바로 그림. `?live`, `?stale`, `?stopping`, `?killed`를 붙여 그 모습). 화면 확인과 스크린숏용이고 배포하지 않습니다.
- `?file=`은 같은 폴더의 `.json` 파일 이름만 받습니다. 없으면 `config.js`의 상태 저장소에서 받습니다.
- `site/*.enc.json`은 `.gitignore`가 막습니다.

## 확인한 것과 확인하지 못한 것

확인한 것:

- `tests/Stonk.Tests/Status/StatusSnapshotTests.cs`: 키, 시크릿, 계좌, 암호, 주소 설정의 값이 상태에 없음 (DryRun 켜짐과 꺼짐), 칸 이름이 허락된 목록 안, 가상 하루(주문, 체결, 보유, 지난 결과)가 맞게 들어감, 일별 목록은 기본 60일까지 최신부터, 종목 이름은 지어낸 피드에서 오고 피드가 없거나 꺼져 있으면 `null`, DryRun이 꺼져 있으면 레시피와 가상 기록을 읽지 않음, 쓸 날이 아닌 레시피의 까닭, 시작·장 상태 변화·간격에만 씀, 임시 파일이 남지 않음, 권한 0640/0750(리눅스), 기본으로 꺼짐, 짧은 암호는 쓰지 않음, 쓰지 못하는 폴더는 로그 한 줄이고 작업은 계속됨.
- **워커가 암호화한 파일을 페이지의 코드(`site/status-crypto.js`)가 node에서 풂** (같은 시험, CI에서는 node가 없으면 실패). 틀린 암호는 `wrong-passphrase`로 깔끔히 실패.
- `site/tests/` (node, CI와 Pages 워크플로): 풀기, 매번 새 salt와 nonce, 틀린 암호, 한글 암호의 NFC, 바뀐 바이트, 형식이 틀린 파일, 암호화되지 않은 파일, 오래됨 판단, 화면 순서(매매 방식, 서버 상태, 보유 종목, 주문, 체결, 일별 손익, 시장 정보, 레시피), 당일 실현손익이 한 단계 큰 값, 넓은 화면의 두 쌍 표와 휴대전화의 한 쌍 표, 휴대전화의 보유 종목 칸 순서, 파일의 글자가 마크업이 되지 않음, 이름 옆의 코드와 이름이 없을 때 코드만, 상자·배지 없이 가상/실제를 글자로, 숫자 칸의 오른쪽 정렬, 상태를 쓴 계기와 "보고" 같은 말이 보이지 않음, 시장 정보·레시피·보유 종목이 라벨|값 표, 전략 유형과 설정값의 한국어 이름, 평가금액·평가손익·수익률 계산과 현재가가 없을 때 `-`, 차트(하루 한 점과 막대, 이익 빨강·손실 파랑, 0 선, 날짜 순서, 눈금 수, 단위, 인라인 스타일·그라데이션·애니메이션 없음, 가리키거나 누르면 그날 값, 두 차트가 같은 날로 따라감, 화살표·Home·End, 이틀 미만이면 안내 문구). `page-style.test.js`: 그림자·둥근 모서리·그라데이션·밖의 글꼴이 없음, 칸마다 테두리, 동작 줄이기, 키보드 테두리, 단추가 맨 위 줄에 있음, CSP 그대로.
- `tests/deploy/test-status-publish.sh` (가짜 GitHub API, 진짜 curl): 설정 없음, 파일 없음, 암호화되지 않은 파일과 큰 파일은 보내지 않음, 올린 파일이 워커의 파일 그대로, 부모 없는 커밋과 강제 이동, README가 남음, 바뀌지 않은 파일은 요청 없이 끝, 실패는 한 줄과 실패 코드, 다음 실행이 다시 올림, 틀린 토큰, 토큰이 명령줄·출력·파일에 없음.
- `tests/deploy/test-systemd.sh` (CI의 진짜 systemd): 계정과 `status.env` 권한, 설정 전에는 타이머가 꺼짐, 유닛의 격리 안에서 상태 파일은 읽고 워커의 다른 파일, `stonk.env`, `sync.env`는 못 봄, 실패하면 유닛만 실패하고 워커는 재시작되지 않음, 설정한 뒤에만 `install.sh`가 타이머를 켬.

확인하지 못한 것:

- **진짜 GitHub API와 진짜 토큰으로 올려 보지 않았습니다.** 부모 없는 커밋과 강제 이동은 GitHub의 Git Database API 문서를 따른 것입니다. 처음 할 때 `journalctl -u stonk-status-publish`와 상태 저장소의 커밋 수(하나)로 확인합니다. 옛 커밋이 GitHub에서 언제 지워지는지는 GitHub가 정합니다.
- **진짜 GitHub Pages에 배포해 보지 않았습니다** (Pages는 병합 뒤 소유자가 켭니다). `raw.githubusercontent.com`의 캐시 시간과 CORS 허용은 GitHub의 지금 동작을 따른 것입니다.
- 서버(ARM, 오라클 클라우드)에서 PBKDF2 600,000번이 얼마나 걸리는지 재지 않았습니다. 보통 1초보다 훨씬 짧고, 매매 루프와 다른 스레드에서 돕니다.
- 실제 휴대전화 브라우저에서 보지 않았습니다. 좁은 화면 배치는 CSS로만 맞췄고, 헤드리스 Edge로 지어낸 데이터의 화면을 폭 1440과 375(터치 흉내)에서 보았고, 진짜 페이지(지어낸 암호화 파일)에서 새로고침 때 페이지가 밀리지 않는 것과 차트의 포커스와 날이 남는 것을 확인했습니다. 휴대전화에서 누르기로 차트 값이 바뀌는 것은 시험(가짜 DOM의 이벤트)으로만 확인했습니다. 맑은 고딕이 없는 기기(맥, 휴대전화)에서는 기기의 기본 고딕으로 보입니다.
