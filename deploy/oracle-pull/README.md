# stonk Oracle pull 배포 패키지

`seokhoyoun/stonk`의 `docs/release.md`가 말하는 pull 방식에서, 저장소에 아직 없다고
적힌 서버 쪽 조각(주기적 확인·장중 교체 금지·되돌리기)을 채운 것이다.
GitHub Actions는 릴리스만 올리고, 서버가 스스로 당겨 간다.
**Actions에 서버 주소·SSH 키를 넣을 필요가 없고, 서버 인바운드 포트도 안 연다.**
저장소가 공개라 서버에 GitHub 토큰도 필요 없다.

## 구성

- `scripts/stonk-update.sh` — 10분마다 최신 릴리스 확인 → 체크섬 검증 →
  버전 폴더에 풀기 → `--version` 확인 → `current` 링크 교체 → 재시작.
  장중(평일 08:50–15:40 KST)에는 교체를 미루고, 재시작 실패 시 이전 버전으로 되돌린다.
  오래된 버전은 최신 3개만 남긴다.
- `scripts/install.sh` — Oracle 서버에서 한 번만 실행하는 설치 스크립트(멱등).
  `stonk` 시스템 사용자, `/opt/stonk`, `/etc/stonk/stonk.env`(600, 모의투자+DryRun,
  키 빈 값), systemd 유닛 3개를 만든다. 기존 env 파일은 건드리지 않는다.
- `systemd/stonk.service` — 워커 본체. 자동 재시작, `ProtectSystem=strict` 등 하드닝.
- `systemd/stonk-update.{service,timer}` — 10분 주기 업데이트 확인.
- `stonk.env.example` — 서버에서 직접 채울 설정 양식. 키는 채팅·GitHub에 넣지 않는다.
- `tests/test-update.sh` — 가짜 릴리스로 첫 설치/무변경/장중 연기/장후 교체/
  체크섬 거부 5가지를 검증한다. (2026-12-16 실행, 전부 통과)

## 쓰는 법

1. main에 병합된 커밋에 `v0.1.0` 태그를 푸시하면 Actions가 릴리스를 만든다.
   (아직 릴리스가 없으면 타이머가 첫 릴리스를 기다린다.)
2. 저장소의 `deploy/oracle-pull` 폴더를 Oracle 서버로 복사해 `sudo bash scripts/install.sh`.
3. KIS 모의투자 키가 준비되면 서버에서 `/etc/stonk/stonk.env`를 직접 편집하고
   `sudo systemctl restart stonk`. 키가 없어도 워커는 경고만 남기고 돈다.

## 남은 것

- 말파이트 피드 동기화: 번들 기본 피드 경로는 뮤즈 PC 기준이라 env에서
  `/var/lib/stonk/feeds/magic-formula/latest.json`으로 바꿔 뒀다.
  그 파일을 서버로 주기적으로 복사하는 동기화는 아직 없다.
  피드가 없으면 워커는 감시 종목 폴백(005930)으로 돈다.
- Oracle 서버 설치는 아직 하지 않았다. 설치하면 이 폴더를 서버로 복사해
  `sudo bash scripts/install.sh`를 실행한다.
