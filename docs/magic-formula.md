# 마법공식 피드를 서버에서 만들기 (stonk-magic-formula)

매매 프로그램이 감시 종목으로 쓰는 피드(`/var/lib/stonk/feeds/magic-formula/latest.json`, 형식은 [malphite-feed-spec.md](malphite-feed-spec.md))를 다른 PC의 봇이 아니라 서버가 스스로 만듭니다 ([이슈 #28](https://github.com/seokhoyoun/stonk/issues/28)). 평일 장 마감 뒤 세 곳에서 숫자를 모으고, 서로 맞춰 보고, 원론적 마법공식(셀프펀드 BoardID=4196)으로 순위를 매겨 피드를 바꿉니다. 매매 프로그램과는 따로 도는 유닛이고, 소유자가 켜기 전에는 꺼져 있습니다.

- [한눈에](#한눈에)
- [어디서 무엇을 받는가](#어디서-무엇을-받는가)
- [계산](#계산)
- [교차 보정](#교차-보정)
- [피드 쓰기](#피드-쓰기)
- [휴장일과 나쁜 날](#휴장일과-나쁜-날)
- [세 곳에 대한 예의, 그리고 비공식 페이지](#세-곳에-대한-예의-그리고-비공식-페이지)
- [성적표와 업로드](#성적표와-업로드)
- [서버: 유닛과 계정](#서버-유닛과-계정)
- [서버에서 한 번 해야 하는 일](#서버에서-한-번-해야-하는-일)
- [로그](#로그)
- [확인한 것과 확인하지 못한 것](#확인한-것과-확인하지-못한-것)

## 한눈에

```text
평일 16:00 (한국 시간)
stonk-magic-formula.service (계정 stonk-screener)
  /opt/stonk/current/Stonk.Worker magic-formula run
    네이버 금융 목록 → 휴장일 확인 → 업종 → WiseReport·다음·야후 → 공식 → 순위 → 검사
      ├─ 좋은 날: /var/lib/stonk/feeds/magic-formula/latest.json, history/YYYY-MM-DD.json  ──> 매매 프로그램이 읽음
      ├─ 휴장일, 장 마감 전: 아무것도 바꾸지 않음
      └─ 나쁜 날: 아무것도 바꾸지 않음, 까닭을 로그와 성적표에
    /var/lib/stonk-screener/reports/magic-formula-YYYY-MM-DD.md  (성적표)

평일 16:50, 19:50
stonk-magic-formula-upload.service (계정 stonk-sync, #23의 rclone 로그인)
  rclone copy 성적표 → <remote>:<folder>/magic-formula/
```

- **증권사를 부르지 않습니다.** 토스증권은 클라이언트마다 유효한 토큰을 하나만 허용하므로, 다른 프로그램이 토큰을 받으면 매매 프로그램이 끊깁니다. 이 명령은 증권사 코드가 든 프로젝트를 참조하지 않는 `Stonk.Screener`에 있고(시험이 확인합니다), 네 개의 주소(`m.stock.naver.com`, `navercomp.wisereport.co.kr`, `finance.daum.net`, `query1.finance.yahoo.com`) 밖으로는 요청을 보내지 못합니다. 휴장일도 증권사가 아니라 세 곳이 말하는 마지막 거래일로 압니다.
- **매매 프로그램과 따로입니다.** 같은 실행 파일의 `magic-formula run` 명령이지만, 매매 프로그램이 무엇을 만들기 전에 갈라져 나가므로 워커의 설정(`/etc/stonk/stonk.env`)을 읽지 않고(유닛에서 보이지도 않습니다), 워커를 시작하거나 멈추거나 재시작하지 않습니다. 실패는 로그 한 줄이고, 그때는 있던 `latest.json`이 그대로 남습니다.
- **기본으로 꺼져 있습니다.** `install.sh`는 유닛을 깔기만 하고 타이머를 켜지 않습니다. 사람이 한 번 켭니다 ([아래](#서버에서-한-번-해야-하는-일)).
- **구글 API 코드도, 구글 인증 정보도 이 저장소에 없습니다.** 성적표는 #23의 `stonk-sync` 계정과 그 rclone 로그인(`/var/lib/stonk-sync/rclone.conf`)을 그대로 쓰는 별도 유닛이 올립니다. 피드를 만드는 계정은 그 로그인을 볼 수 없습니다.

## 어디서 무엇을 받는가

| 곳 | 주소 (모두 공식 API가 아닌 웹 페이지가 쓰는 주소) | 받는 것 |
| --- | --- | --- |
| 네이버 금융 | `m.stock.naver.com/api/stocks/marketValue/{KOSPI,KOSDAQ}` | 코스피·코스닥의 모든 주식(보통주와 우선주): 코드, 이름, 시가총액, 종가, 등락률, 마지막 거래 시각. `stockEndType == "stock"`만 (ETF, ETN 등은 뺌) |
| 네이버 금융 | `m.stock.naver.com/api/stocks/industry`, `.../industry/{번호}` | 업종 목록과 업종마다의 종목 (금융업 제외와 피드의 `sector`) |
| WiseReport (네이버 기업정보) | `navercomp.wisereport.co.kr/v2/company/c1030001.aspx` (페이지 키와 세션), `.../cF3002.aspx?frq=1&rpt=0` / `rpt=1` | K-IFRS 분기 손익계산서와 재무상태표의 세부 계정 (억 원). `(E)`가 붙은 추정 분기는 뺌 |
| 다음 금융 | `finance.daum.net/api/quotes/A{코드}`, `.../api/quote/A{코드}/financials` | 현재가, 원 단위 시가총액, 상장 주식 수, 거래일; 최근 4분기 영업이익 |
| Yahoo Finance | `query1.finance.yahoo.com/v8/finance/chart/{코드}.KS` (코스닥은 `.KQ`), `/ws/fundamentals-timeseries/...` | 가격과 거래일; 분기 `OperatingIncome`, `CurrentAssets`, `CurrentLiabilities`, `CurrentDebt`, `CashCashEquivalentsAndShortTermInvestments`, `NetPPE`, `TotalDebt`, `MinorityInterest` (원화만) |

종목마다 WiseReport 3번, 다음 2번, 야후 2번을 부릅니다. 대상이 400여 개이면 3천 번쯤이고, 개발 PC에서 7분쯤 걸렸습니다.

## 계산

**대상**: 코스피·코스닥 보통주 가운데 시가총액(보통주만) 5,000억 원 이상. 우선주는 코드의 앞 다섯 자리가 같은 보통주(마지막 자리 `0`)의 EV에 시가총액을 더하고 순위에서는 뺍니다 (`005935` → `005930`, `0126Z5` → `0126Z0`). 우선주의 시가총액은 네이버 목록의 값입니다.

**뺄 것** (뺀 수는 성적표에 까닭별로 남습니다):

| 까닭 | 어떻게 아는가 |
| --- | --- |
| 금융·특수 업종 | 네이버 업종이 은행, 증권, 손해보험, 생명보험, 카드, 창업투자, 기타금융, 또는 이름에 `금융지주`. 이 회사들은 재무제표를 받지 않습니다 |
| 스팩·리츠·인프라·신탁 | 이름에 `스팩`·`기업인수목적`이 있거나, 이름이 `리츠`·`인프라`·`신탁`으로 끝남 (끝말만 봅니다. 이름 가운데에 "인프라"가 든 제조업체는 남습니다) |
| 유동/비유동 미구분 재무제표 | WiseReport 재무상태표의 최근 분기에 `유동자산` 또는 `유동부채`가 없음 |
| 최근 4분기 실적 누락 | WiseReport의 최근 확정 분기로 끝나는 연속 4분기의 영업이익 중 하나라도 없음 |
| 주가를 정하지 못함 | 아래 교차 보정에서 네이버와 다음이 2% 넘게 어긋나고 야후 값이 없음 |
| `조정 EBIT <= 0`, `투입유형자본 <= 0`, `EV <= 0` | 아래 식 |

**식** (모두 원 단위, 재무상태표는 WiseReport의 최근 확정 분기):

| 항목 | 식 |
| --- | --- |
| 조정 EBIT (TTM) | 최근 4개 확정 분기 영업이익의 소스 간 중앙값 − 그 4분기의 (매출액 안의 지분법이익 + 매출액 안의 금융수익) + 매출원가 안의 지분법손실. 뒤의 조정은 지주사가 매출과 원가에 넣는 항목이고 WiseReport에서만 받습니다. **매출액 안의 금융수익은 지주사일 때만 뺍니다**: [지주회사 표](#지주회사-표)에 종목코드가 있거나, 그 4분기에 WiseReport의 매출액 안의 지분법이익이나 매출원가 안의 지분법손실이 0이 아닌 분기가 있거나, 회사 이름에 `홀딩스`나 `지주`가 있을 때입니다. WiseReport가 지주사가 아닌 회사(예: 조선사)의 영업외 금융수익을 몇 분기 매출액 아래에 넣어 둔 일이 있어, 그것을 빼면 영업회사의 EBIT이 크게 작아졌습니다 (stonk#56). 빼지 않은 회사 수는 성적표의 교차검증 표에 적습니다 |
| 영업유동자산 | 유동자산 − 현금및현금성자산 − 단기금융자산 − 당기손익·기타포괄손익 공정가치측정 금융자산 − 상각후원가측정 유가증권·금융자산 − 매각예정자산 |
| 영업유동부채 | 유동부채 − 단기사채 − 단기차입금 − 유동성장기부채 − 유동금융부채 − 당기손익 공정가치측정·상각후원가측정 금융부채 − 매각예정부채 |
| 순운전자본 (NWC) | `max(0, 영업유동자산 − 영업유동부채)` |
| 순고정자산 | 유형자산 + 장기매출채권및기타채권 + 기타비유동자산 − 비이자부 비유동부채(장기매입채무, 비유동 종업원급여충당부채, 장기충당부채, 장기 법인세부채, 계약·환불·배출부채, 기타비유동부채). 무형자산(영업권, 개발비 등), 투자자산, 투자부동산, 이연법인세 자산과 부채는 넣지 않습니다 |
| 투입유형자본 | NWC + 순고정자산 |
| 순이자부담부채 | (단기사채, 단기차입금, 유동성장기부채, 유동금융부채, 사채, 장기차입금, 비유동금융부채, 공정가치·상각후원가측정 금융부채) − (현금성자산과 위의 단기 금융자산). 현금이 더 많으면 음수입니다 |
| 기업가치 (EV) | 시가총액(보통주) + 우선주 시가총액 + 비지배주주지분 + 순이자부담부채 |
| 자본수익률 (ROC) | 조정 EBIT ÷ 투입유형자본 × 100 (%) |
| 이익수익률 (EY) | 조정 EBIT ÷ EV × 100 (%) |

**순위**: ROC가 높은 순서의 순위(`rocRank`)와 EY가 높은 순서의 순위(`eyRank`)를 더한 `combinedScore`가 낮은 회사가 앞입니다. 합이 같으면 EY가 높은 쪽, 그다음 시가총액이 큰 쪽, 그다음 코드 순서입니다(소스가 답한 순서에 따라 바뀌지 않게). ROC나 EY가 똑같은 회사는 같은 순위를 받습니다(1, 2, 2, 4). 피드에는 순위에 든 모든 회사가 들어갑니다. 매매 프로그램은 그 가운데 앞의 `TopN`(기본 30)으로 매매하고, 앞의 `MarketData:RecordTopN`(기본 200)의 분봉을 기록합니다 ([market-data.md](market-data.md#감시-종목과-피드)). 피드의 `rocPercent`·`eyPercent`는 소수 둘째 자리로 반올림한 값이고, 순위는 반올림 전의 값으로 매깁니다.

### 지주회사 표

[`src/Stonk.Screener/Formula/holding-companies.csv`](../src/Stonk.Screener/Formula/holding-companies.csv)는 상장 지주회사의 종목코드 표입니다(`코드,이름,근거`, 실행 파일 안에 들어감). 근거는 둘입니다.

- `ftc`: 공정거래위원회가 해마다 공개하는 "공정거래법상 지주회사 목록" 가운데 상장한 일반지주회사. 금융지주는 금융 업종으로 따로 빠지므로 넣지 않습니다.
- `de-facto`: 그 목록에는 없지만 사실상 지주회사로 정한 회사(예: 자회사 주식가액 비중이 법정 기준 바로 아래인 그룹의 정점 회사). 대표가 정하고, 정한 날과 까닭을 그 줄 위의 주석에 적습니다.

판단에는 코드만 씁니다. 스크리너와 연구용 `mf-history build`는 같은 `CompanyScreen`에 그날의 종목코드를 넘기므로 같은 표로 같은 답을 냅니다. 표는 "오늘의 명단"이라, 지난날을 다시 만들 때 그 뒤에 지주회사가 된 회사도 지주회사로 봅니다(업종과 같은 한계).

**고르지 않은 길**: 별도 재무제표의 종속·관계기업 투자 비중으로 정하는 길은 쓰지 않습니다. 2025 사업연도 별도 재무상태표로 재어 보니 지주회사가 아닌 영업회사도 비중이 50%를 넘는 일이 흔해(자회사를 거느린 제조·게임·플랫폼 회사) 지주회사와 가를 선을 그을 수 없었고, 스크리너(WiseReport 별도)와 `build`(DART, 연결이 있으면 연결만 받음)가 같은 숫자를 받지도 못합니다.

**갱신하는 법** (공정위가 새 목록을 내면, 대개 해마다 6월 말):

1. 공정위 누리집의 보도자료 "공정거래법상 지주회사 및 CVC 현황 분석·공개"에서 별첨 "공정거래법상 지주회사 목록(…말 기준).xlsx"를 받습니다.
2. 일반지주회사 가운데 상장한 회사를 종목코드로 바꿉니다. 이름은 공정위가 한글로 적어(`에이치디현대`, `에스케이`) 네이버 종목명(`HD현대`, `SK`)과 다를 수 있으니 하나씩 확인하고, 이름이 바뀌어 맞추지 못한 회사는 PR에 적습니다.
3. `ftc` 줄을 새 목록으로 바꾸고 머리 주석의 기준일을 고칩니다. `de-facto` 줄은 그대로 두되, 공정위 목록에 들어간 회사는 `ftc`로 옮깁니다.
4. 시험(`HoldingCompanyList` 시험이 표를 읽음)을 돌리고, 성적표의 "지주사 조정이 들어간 회사" 수가 어떻게 바뀌는지 PR에 적습니다.

## 교차 보정

| 항목 | 규칙 |
| --- | --- |
| 주가, 시가총액 | 네이버가 기준입니다. 다음과 2% 안이면 네이버 값. 2%를 넘게 어긋나면 야후를 세 번째로 더해 셋의 중앙값. 야후의 시가총액은 야후 가격 × (네이버 시가총액 ÷ 네이버 종가)의 주식 수입니다. 어긋났는데 야후 값이 없으면 그 회사는 그날 뺍니다. 다음이 답하지 않으면 네이버 값만 씁니다 |
| 영업이익 TTM | WiseReport의 최근 확정 분기가 기준 분기입니다. 세 소스 가운데 **최근 분기가 바로 그 분기이고** 연속 4분기가 다 있는 소스만 모아 4분기 합의 중앙값을 씁니다(둘이면 평균). 더 오래된 분기나 더 새 분기로 끝나는 소스는 그날 그 회사에 쓰지 않습니다 |
| 재무상태표 | 순운전자본, 유형자산, 순이자부담부채, 비지배주주지분을 하나씩 봅니다. 야후의 최근 분기(`CurrentAssets`의 마지막 분기)가 WiseReport의 최근 분기와 같고, 두 값의 차이가 큰 쪽의 10% 이내이거나 10억 원 이하이면 둘의 평균, 아니면 WiseReport 값입니다. 다른 분기를 섞지 않습니다. 야후의 같은 항목: NWC = `max(0, (CurrentAssets − CashCashEquivalentsAndShortTermInvestments) − (CurrentLiabilities − CurrentDebt))`, 유형자산 = `NetPPE`, 순부채 = `TotalDebt − CashCashEquivalentsAndShortTermInvestments`, 비지배 = `MinorityInterest`. 순고정자산의 나머지 항목(장기매출채권, 기타비유동자산, 비이자부 비유동부채)은 야후에 없어 WiseReport 값입니다 |

개발 PC에서 돌려 본 날, WiseReport와 다음의 분기 영업이익은 손으로 본 표본에서 똑같았고, 야후의 `OperatingIncome`은 회사에 따라 정의가 달라 10% 넘게 다른 경우가 많았습니다. 중앙값이 그런 한 소스를 걸러 냅니다. 몇 개였는지는 성적표의 "교차검증"에 날마다 남습니다.

## 피드 쓰기

- 형식은 [malphite-feed-spec.md](malphite-feed-spec.md)의 `v1.0` 그대로입니다. `producer`는 `"stonk"`, `methodology`는 `"selffund-4196-classic-magic-formula"`, `sourceDocId`는 `stonk-magic-formula-YYYYMMDD-HHmm`, `marketFilter`는 코스피·코스닥, 5,000억 원, 우선주 제외, 금융 제외입니다. `asOfDate`는 그날(한국 날짜), `generatedAt`은 `+09:00`이 붙은 시각입니다.
- 먼저 `history/YYYY-MM-DD.json`, 그다음 `latest.json`을 씁니다. 파일마다 같은 폴더에 `<이름>.tmp.<pid>`로 다 쓰고 디스크에 내린 뒤, **매매 프로그램의 피드 읽기(`JsonMagicFormulaFeedProvider`)로 그 임시 파일을 읽어 봅니다.** 통과한 것만 이름을 바꿔(`rename(2)`) 덮습니다. 어디서 실패하든 임시 파일을 지우고 있던 파일을 그대로 둡니다. 그래서 매매 프로그램은 반쯤 쓴 파일이나 자기가 거절할 파일을 보지 않습니다.
- 같은 날 다시 돌리면 그날의 `history` 파일과 `latest.json`을 새 결과로 바꿉니다.
- 권한: 피드 폴더는 그대로 `root:stonk-feed` 2775입니다. 파일은 0664(그룹 `stonk-feed`는 setgid로 따라옴), `history/`는 처음 만들 때 2775입니다. 매매 프로그램(`stonk`, 그룹 밖)은 읽기만 합니다.
- 피드 폴더가 없으면 만들지 않고 나쁜 날로 끝냅니다 (`install.sh`가 만드는 폴더입니다).

## 휴장일과 나쁜 날

**아무것도 하지 않는 날** (`latest.json`을 건드리지 않고 끝 코드 0):

- 토요일, 일요일.
- 한국 시간 15:40 전 (그날의 종가가 아직 정해지지 않았습니다. 서버가 꺼져 있다 켜져 늦게 도는 타이머가 아침에 돌 때 이렇게 됩니다).
- **휴장일, 또는 그런지 의심스러운 날**: 네이버 목록의 시가총액 상위 10개 보통주의 마지막 거래일(가장 늦은 것)과, 다음 금융의 시가총액 1위 종목의 거래일이 **둘 다 오늘이어야** 거래일로 봅니다. 하나라도 오늘이 아니면 휴장일이거나 알 수 없는 날로 보고 그만둡니다. 증권사의 장 운영 정보는 쓰지 않습니다(위의 토큰 문제).

**주말·휴장일에 한 번 손으로 돌리기 (`--force`)**: `Stonk.Worker magic-formula run --force`(필요하면 `--feed-dir`, `--report-dir`와 함께)는 토요일·일요일 가드와 15:40 가드를 건너뜁니다. 타이머와 옵션 없는 실행은 그대로이고, 가드 메시지(`... is a weekend`)에 이 옵션 안내가 붙어 있습니다.

- **손으로 돌릴 때는 서비스 사용자(`stonk-screener`)로 돌립니다.** 예: `sudo -u stonk-screener /opt/stonk/current/Stonk.Worker magic-formula run --force --feed-dir /var/lib/stonk/feeds/magic-formula --report-dir /var/lib/stonk-screener/reports`. 그냥 `sudo`(root)로 돌리면 리포트 폴더와 성적표가 root 소유 0750으로 만들어져, 성적표를 올리는 `stonk-sync` 계정이 읽지 못해 업로드가 실패합니다. 이미 그렇게 돌렸다면 소유자를 되돌립니다: `sudo chown -R stonk-screener:stonk-screener /var/lib/stonk-screener/reports` 그리고 업로드를 다시 시작합니다(`sudo systemctl start stonk-magic-formula-upload.service`). 피드 폴더를 root로 만들었다면 그쪽도 같은 식으로 되돌립니다.

- **기준일은 가장 최근 거래일입니다.** 네이버 상위 10개의 마지막 거래일을 기준일로 삼고, 다음 금융의 1위 종목 거래일이 그날과 같을 때만 계산합니다(평일과 같은 확인). 그래서 토요일에 돌려도 피드의 `asOfDate`, `history/YYYY-MM-DD.json`, 성적표 이름과 제목은 그 금요일 날짜이고, 휴일 날짜로는 아무것도 만들어지지 않습니다. `generatedAt`(만든 시각)만 실제로 돌린 때입니다. 성적표에는 `기준일`과 `수동 강제 실행` 줄이 들어갑니다.
- **그 뒤는 평일과 같습니다.** 같은 나쁜 날 검사, 같은 피드 쓰기(그 기준일의 `history`와 `latest.json`을 같은 날 자료로 다시 씀), 같은 성적표 쓰기, 그리고 드라이브 업로드 유닛이 성적표 폴더를 올립니다. 기준일이 같은 성적표가 이미 있으면 덮어씁니다.
- 기준일이 오늘인데 15:40 전이면(평일 아침에 쓴 경우) 종가가 아직 정해지지 않았으므로 여전히 아무것도 하지 않습니다.

**나쁜 날** (`latest.json`을 건드리지 않고, 까닭을 로그와 성적표에 남기고 끝 코드 1, 유닛은 "failed"):

| 검사 | 문턱 |
| --- | --- |
| 네이버 목록 또는 업종이 한 페이지라도 답하지 않거나 모양이 바뀜 | 바로 나쁜 날 (업종을 모르면 금융회사가 섞일 수 있습니다) |
| 다음이 시가총액 1위 종목에 답하지 않음 | 바로 나쁜 날 (거래일을 확인할 수 없습니다) |
| 계산 대상(금융·특수 업종을 뺀 5,000억 원 이상 보통주) | 100개 미만 |
| WiseReport가 손익계산서와 재무상태표를 모두 준 회사 | 계산 대상의 90% 미만 |
| 다음이 시세를 준 회사 | 80% 미만 |
| 야후가 가격이나 재무를 준 회사 | 70% 미만 |
| 주가를 정하지 못해 뺀 회사 | 계산 대상의 5% 초과 |
| 순위에 든 회사 | 50개 미만 |
| 순위에 든 회사가 지금 놓인 `latest.json`의 종목 수에 비해 | 70% 미만 |
| 매매 프로그램의 피드 읽기가 새 파일을 거절, 또는 쓰기·이름 바꾸기 실패 | 바로 나쁜 날 |

문턱을 고른 근거: 개발 PC에서 돌린 2026-12-18에는 계산 대상 415개, 세 곳 모두 415개 전부에 답했고, 순위에 든 회사가 338개였습니다. 하루에 상장사 수가 몇십 개씩 바뀌지 않으므로 70%를 밑도는 날은 소스 쪽의 사고로 봅니다. 야후의 문턱이 가장 낮은 것은 야후가 세 번째(타이브레이커와 평균용)이고 가장 먼저 서버를 막을 곳이기 때문입니다. 문턱은 코드(`src/Stonk.Screener/ScreenerSettings.cs`)에 있고, 바꾸려면 릴리스가 필요합니다.

## 세 곳에 대한 예의, 그리고 비공식 페이지

- 한 곳(호스트)에 동시에 2개까지, 요청과 요청의 시작 사이에 0.3초 이상, 요청마다 20초 제한.
- 시간 초과, 연결 오류, 408, 429, 5xx는 2초, 4초, 8초(조금의 무작위를 더해) 뒤에 다시, 모두 네 번까지. 사이트가 `Retry-After`를 주면 그만큼(최대 30초) 기다립니다. 다른 답(403, 404 등)은 다시 하지 않습니다.
- 한 곳이 20번 잇달아 실패하면 그 실행에서는 그곳을 더 부르지 않습니다 (막은 사이트를 두드리지 않으려는 것입니다). 그러면 그곳의 응답률이 문턱 아래로 떨어져 나쁜 날이 됩니다.
- User-Agent는 흔한 브라우저의 것 하나이고, 사람 이름이나 메일 주소를 넣지 않습니다. 쿠키는 WiseReport의 회사 페이지가 준 세션만, 그 회사의 데이터 요청에만 씁니다.
- 하루 한 번, 평일 장 마감 뒤에만 돕니다.

**이 주소들은 공식 API가 아닙니다.** 네이버, WiseReport, 다음, 야후의 웹 페이지가 쓰는 주소라서, 예고 없이 모양이 바뀌거나 없어지거나, 클라우드 서버(Oracle Cloud 같은 곳)의 주소를 막을 수 있습니다. 개발 PC에서 돌린 날에도, 3천 번 남짓 부른 뒤 야후가 같은 PC의 다른 요청에 한동안 429(너무 많은 요청)로 답했습니다. 그때 이 프로그램은:

- 모양이 바뀐 답은 그 회사의 "답 없음"으로 셉니다 (목록과 업종은 그 자리에서 나쁜 날).
- 막혀서 답이 없으면 위의 재시도 뒤 "답 없음"입니다.
- 어느 쪽이든 응답률 문턱에 걸리면 나쁜 날이 되어 **있던 피드가 그대로 남고**, 매매 프로그램은 그 피드로 계속 돕니다. `asOfDate`가 5일보다 오래되면 매매 프로그램이 경고를 남깁니다 ([malphite-feed-spec.md](malphite-feed-spec.md)). 피드가 아예 없으면 매매 프로그램은 `Worker:WatchSymbols`로 돌아갑니다.
- 며칠 잇달아 나쁜 날이면 `journalctl -u stonk-magic-formula`의 까닭(어느 곳이 몇 개에 답했는지)을 보고 코드를 고쳐야 합니다. 서버의 주소가 막힌 것이면 이 서버에서는 그 곳을 쓸 수 없습니다.

## 성적표와 업로드

날마다(휴장일과 장 마감 전 실행은 빼고) `/var/lib/stonk-screener/reports/magic-formula-YYYY-MM-DD.md`를 씁니다. 나쁜 날에도 씁니다.

- 결과(피드를 바꿨는지, 아니면 왜 그대로 뒀는지)와 그 전 피드의 종목 수
- 단계별 수: 목록의 주식, 5,000억 원 이상 보통주, 계산 대상, 순위에 든 회사
- 소스별 응답: WiseReport, 다음(시세·분기 영업이익), 야후(시세·분기 재무)가 몇 개 회사에 답했는지
- 교차검증: 주가와 시가총액이 어떻게 정해졌는지, 영업이익 TTM에 몇 개 소스가 들어갔는지와 10% 넘게 다른 회사 수, 지주사 조정이 들어간 회사 수, 매출액 안의 금융수익을 지주사가 아니라 빼지 않은 회사 수, 재무상태표 네 항목이 평균인지 WiseReport 값인지(그 까닭별)
- 뺀 까닭별 회사 수
- 상위 30과 전체 순위 (코드, 이름, 시장, 업종, ROC, EY, 두 순위와 합, 시가총액)

**업로드는 이슈의 안 A입니다.** #23의 rclone 로그인을 그대로 씁니다: 같은 `stonk-sync` 계정, 같은 `/var/lib/stonk-sync/rclone.conf`, 같은 `/etc/stonk-sync/sync.env`의 원격 이름과 폴더. 로그인을 복사하지 않습니다. `stonk-magic-formula-upload.service`가 평일 16:50과 19:50에

```bash
rclone copy /var/lib/stonk-screener/reports <remote>:<folder>/magic-formula \
  --config /var/lib/stonk-sync/rclone.conf --include 'magic-formula-*.md' --max-depth 1 \
  --transfers 2 --checkers 4 --retries 3 --low-level-retries 5 --contimeout 30s --timeout 5m
```

를 돌립니다. `copy`이므로 원격의 것을 지우지 않습니다. 원격 이름이 없거나 rclone이나 로그인이 없거나 성적표 폴더가 아직 없으면 한 줄을 남기고 성공으로 끝나고, rclone이 실패하면 유닛이 실패로 끝나고 다음 실행에 다시 합니다. 원격 폴더는 [data-sync.md](data-sync.md#원격-폴더의-구조)의 폴더와 같은 곳이고, 공유하지 않습니다.

## 서버: 유닛과 계정

`deploy/linux`에 있고 `install.sh`가 설치합니다.

| 파일 | 하는 일 |
| --- | --- |
| `stonk-magic-formula.service` | `/opt/stonk/current/Stonk.Worker magic-formula run --feed-dir /var/lib/stonk/feeds/magic-formula --report-dir /var/lib/stonk-screener/reports`를 `stonk-screener` 계정으로 한 번 돌립니다. 피드 폴더에는 이 유닛에만 준 `stonk-feed` 그룹으로 씁니다. 쓸 수 있는 곳은 피드 폴더와 자기 폴더(`/var/lib/stonk-screener`, 0750)뿐이고, `/etc/stonk`, `/var/lib/stonk-worker`, `/var/lib/stonk-sync`, `/etc/stonk-sync`, `/etc/stonk-status`, `/var/lib/stonk-updater`, `/etc/stonk-updater`는 보이지 않습니다. `Nice=10`, 디스크 우선순위 idle, CPU 50%, 메모리 768MB, 60분 제한. 워커의 유닛과 어떤 의존도 없습니다 |
| `stonk-magic-formula.timer` | 평일 16:00 (한국 시간, 5분 안의 무작위 지연). 놓친 실행은 켜진 뒤 곧 하지만, 15:40 전이나 다른 날이면 아무것도 하지 않습니다. **`install.sh`는 켜지 않습니다** |
| `/usr/local/bin/stonk-magic-formula-upload` | 위의 `rclone copy`를 한 번 돌립니다 |
| `stonk-magic-formula-upload.service` | 그 스크립트를 `stonk-sync` 계정으로, 성적표를 읽을 `stonk-screener` 그룹만 더해 돌립니다. `stonk-data-sync`와 같은 낮은 우선순위, 15분 제한 |
| `stonk-magic-formula-upload.timer` | 평일 16:50, 19:50. `stonk-data-sync.timer`와 같은 조건(원격 이름과 rclone 로그인이 있을 때)에서 `install.sh`가 켭니다 |

## 서버에서 한 번 해야 하는 일

사람이 할 일입니다. 이 기능이 든 릴리스가 서버에 깔린 뒤(자동 업데이트가 `/opt/stonk/current`를 바꾼 뒤) 합니다.

1. **유닛을 설치합니다.** 이미 설치한 서버도 `install.sh`를 다시 돌립니다 (있는 설정 파일은 그대로 둡니다). `stonk-screener` 계정과 유닛들이 생기고, 타이머는 켜지지 않습니다. rclone이 이미 설정된 서버에서는 성적표 업로드 타이머가 함께 켜집니다.

   ```bash
   git clone --depth 1 https://github.com/seokhoyoun/stonk.git /tmp/stonk
   sudo /tmp/stonk/deploy/linux/install.sh --no-fetch
   ```

2. **다른 곳에서 피드를 보내고 있으면 멈춥니다.** 지금 뮤즈(또는 말파이트)가 같은 `latest.json`을 보내고 있다면, 두 곳이 같은 파일을 번갈아 덮게 됩니다. 이 유닛을 켜는 날 바깥에서 보내는 것을 끕니다. (보내는 쪽은 이 저장소 밖이라 여기서 끌 수 없습니다.)

3. **손으로 한 번 돌려 봅니다** (평일 15:40 뒤가 좋습니다. 그 전이면 "nothing to do"로 끝납니다).

   ```bash
   sudo systemctl start stonk-magic-formula.service      # 몇 분 걸립니다
   journalctl -u stonk-magic-formula -n 20
   ls -l /var/lib/stonk/feeds/magic-formula/ /var/lib/stonk/feeds/magic-formula/history/
   ```

   `stonk-magic-formula: published /var/lib/stonk/feeds/magic-formula/latest.json for YYYY-MM-DD: N companies ranked.`이 보이면 됩니다. "kept the feed in place (bad day)"이면 그 줄의 까닭을 봅니다 (서버의 주소가 어느 곳에 막혔는지 여기서 처음 압니다). 매매 프로그램은 파일이 바뀐 것을 보고 다시 읽습니다: `journalctl -u stonk-worker | grep 'Loaded Malphite Magic Formula watch universe'`.

4. **타이머를 켭니다.**

   ```bash
   sudo systemctl enable --now stonk-magic-formula.timer
   systemctl list-timers stonk-magic-formula.timer stonk-magic-formula-upload.timer
   ```

5. **성적표 업로드** (선택): [data-sync.md](data-sync.md#서버에서-한-번-해야-하는-일)의 rclone 로그인이 끝나 있으면 1에서 업로드 타이머가 이미 켜졌습니다. 확인: `sudo systemctl start stonk-magic-formula-upload.service && journalctl -u stonk-magic-formula-upload -n 5`. 로그인이 아직이면 그 문서대로 한 뒤 `install.sh`를 다시 돌립니다.

끄려면 `sudo systemctl disable --now stonk-magic-formula.timer`입니다. 있던 `latest.json`은 그대로 남고, 매매 프로그램은 그것을 계속 씁니다. 다시 `install.sh`를 돌려도 켜지지 않습니다(사람이 켠 것은 그대로 둡니다).

## 로그

`journalctl -u stonk-magic-formula`:

```text
stonk-magic-formula: 2774 listed shares, 458 common shares at or above 5,000억 KRW, 415 to screen; collecting from WiseReport, Daum and Yahoo.
stonk-magic-formula: requests: finance.daum.net 830 (0 failed), m.stock.naver.com 147 (0 failed), navercomp.wisereport.co.kr 1245 (0 failed), query1.finance.yahoo.com 830 (0 failed).
stonk-magic-formula: published /var/lib/stonk/feeds/magic-formula/latest.json for 2026-12-18: 338 companies ranked. Sources answered for WiseReport 415/415, Daum 415/415, Yahoo 415/415.
```

(개발 PC에서 돌린 날의 수입니다.) 그 밖의 끝 줄:

```text
stonk-magic-formula: nothing to do: Naver's last trade date is 2026-12-24, not 2026-12-25: not a trading day (or in doubt). The feed in place stays.
stonk-magic-formula: kept the feed in place (bad day): Yahoo answered for 12 of 415 companies (at least 70% needed). ... The trading worker is not affected.
```

## 확인한 것과 확인하지 못한 것

확인한 것:

- 손으로 쓴 가짜 응답(실제 응답의 모양, 지어낸 회사와 숫자)으로 하는 시험 (`tests/Stonk.Tests/Screener/`): 공식의 각 조각(NWC, 순고정자산, 우선주를 넣은 EV, ROC, EY, 지주사 조정), 순위와 동점 처리, 모든 제외 까닭, 교차 보정(중앙값, 2% 규칙과 야후 타이브레이커, 같은 분기만, 재무상태표 평균과 다른 분기·큰 차이), 원자적 쓰기(이름을 바꾸기 전에 실패하면 있던 파일 그대로, 임시 파일 없음, 매매 프로그램이 거절할 파일은 놓지 않음), 휴장일·주말·장 마감 전에 그대로 둠, 나쁜 날(목록·업종 실패, 소스별 응답률, 대상·순위 수, 지금 피드보다 크게 적음)에 그대로 둠, 쓴 피드를 `JsonMagicFormulaFeedProvider`가 읽음, 네 주소 밖(증권사 주소 포함)은 부르지 못함, 재시도와 간격, 이 프로젝트가 증권사 프로젝트를 참조하지 않음.
- 진짜 systemd에서 (`tests/deploy/test-systemd.sh`, CI): 계정과 권한, 유닛의 샌드박스(피드 폴더와 자기 폴더에만 쓰고, `stonk.env`·워커의 파일·rclone 로그인을 보지 못하고, 증권사 키가 들어오지 않음), 진짜 실행 파일이 그 샌드박스에서 돌고 네트워크가 막히면 피드를 그대로 둠, 워커가 재시작되지 않음, 성적표 업로드(가짜 rclone), `install.sh`가 피드를 만드는 유닛의 타이머를 켜지 않음.
- 개발 PC에서 진짜 네 곳에 한 번 (2026-12-18 장 마감 뒤): 위의 로그 줄과 같은 수. 실패한 요청 0, 7분. 손으로 본 표본에서 WiseReport와 다음의 분기 영업이익은 같았습니다. 받은 페이지와 결과는 저장소 밖에 두었다가 지웠습니다.

확인하지 못한 것:

- **서버(클라우드)의 주소에서 네 곳이 답하는지.** 개발 PC의 주소에서만 돌려 봤습니다. 위 3의 첫 실행에서 압니다.
- 휴장일에 네이버와 다음이 실제로 앞 거래일을 말하는지. 이 기능을 만든 날은 거래일이었습니다. 첫 휴장일의 로그를 봅니다.
- 순위 결과가 말파이트가 만들던 피드나 셀프펀드의 결과와 같은지. 견줄 자료가 이 저장소에 없습니다.
- 진짜 구글 드라이브로 성적표를 올리는 것 (가짜 rclone으로만 시험했습니다. #23과 같은 rclone 로그인을 씁니다).
