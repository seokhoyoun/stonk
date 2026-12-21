# 릴리스와 배포 (pull 방식)

GitHub Actions(`.github/workflows/release.yml`)는 **빌드해서 GitHub Release에 올리는 것까지만** 한다. 서버에 접속하지 않고, 서버의 비밀값을 GitHub에 두지 않는다. 서버는 주기적으로 최신 릴리스를 확인해 스스로 내려받아 교체한다. 그래서 **릴리스를 내는 것이 곧 배포**다. 기본 설정에서는 장중에도 교체한다 (교체는 매매 프로그램의 재시작이다. [server-setup.md](server-setup.md)의 "장중 교체와 교체 금지 시간").

## 릴리스 내는 법

`main`에 병합된 커밋에 `v` 태그를 붙여 푸시한다.

```bash
git switch main && git pull --ff-only
git tag -a v0.1.0 -m "v0.1.0"
git push origin v0.1.0
```

- 태그 형식: `vMAJOR.MINOR.PATCH` (예: `v1.2.3`). 정식 릴리스가 되고 "Latest"로 표시된다.
- `v1.2.3-rc.1`처럼 `-`가 붙으면 **프리릴리스**가 된다. GitHub의 "latest release"에 잡히지 않으므로 서버가 당겨 가지 않는다 (시험용).
- 태그가 가리키는 커밋이 `main`에 없으면 워크플로가 실패하고 릴리스를 만들지 않는다.
- 릴리스 전에 같은 커밋에서 빌드와 전체 시험을 다시 돌리고, 통과해야 올린다.
- 같은 태그의 릴리스가 이미 있으면 실패한다 (이미 배포된 릴리스를 덮어쓰지 않는다). 다시 내려면 새 버전 번호를 쓴다. 태그를 옮기지 않는다.

풀 리퀘스트마다 같은 게시·묶기·`--version` 실행 검사가 돌지만 릴리스는 만들지 않는다 (묶음은 Actions 산출물로 3일 보관).

## 릴리스의 구성

대상(`rid`)마다 하나씩, 이름이 버전과 대상으로 정해진다. 서버용 워커와 연구용 PC 도구, 두 가지가 같은 릴리스에 올라간다.

| 파일 | 내용 |
| --- | --- |
| `stonk-worker-<tag>-linux-x64.tar.gz` | x86_64 서버용 묶음 |
| `stonk-worker-<tag>-linux-arm64.tar.gz` | ARM64 서버용 묶음 (예: Oracle Cloud Ampere) |
| `stonk-research-<tag>-win-x64.zip` | 연구용 PC 도구, 윈도우 ([아래](#연구용-pc-도구)) |
| `stonk-research-<tag>-linux-x64.tar.gz` | 연구용 PC 도구, 리눅스 |
| `<위 파일>.sha256` | 해당 파일의 SHA-256 (`sha256sum -c` 형식) |
| `SHA256SUMS` | 모든 파일의 SHA-256 |

묶음 안에는 최상위 폴더 하나와 파일 세 개만 있다 (`scripts/package-release.sh`가 허용 목록으로 검사한다).

```text
stonk-worker-v1.2.3-linux-x64/
├── Stonk.Worker       # 자체 포함 단일 실행 파일 (.NET 런타임 설치 불필요)
├── appsettings.json   # 기본 설정: 주문 미전송(Trading:DryRun=true), 토스증권 키 빈 값
└── BUILD_INFO         # version=, tag=, commit=, rid=
```

- 들어가지 않는 것: `appsettings.Local.json`, `appsettings.Development.json`, `.env`, User Secrets, `launchSettings.json`, 디버그 심볼. 허용 목록 밖의 파일이 게시 결과에 있거나 `appsettings.json`의 기본값이 안전하지 않으면 묶기가 실패한다.
- 각 묶음에는 빌드 출처 증명(attestation)이 붙는다. `gh attestation verify <파일> --repo seokhoyoun/stonk`로 이 저장소의 릴리스 워크플로가 만든 파일인지 확인할 수 있다.
- 대상을 더하려면 `release.yml`의 `matrix.include`에 `rid`와 같은 아키텍처의 러너를 한 줄 더한다 (워커). 연구용 PC 도구의 대상은 `scripts/package-research.sh`와 `package-research` 작업의 `matrix.rid`에 더한다.

## 연구용 PC 도구

`stonk-research`는 연구용 PC에서 쓰는 도구다: 시세 받기(`sync`), 규칙 찾기(`search`), 돌려 보기(`run`), 레시피 검사(`recipe verify`), 기준을 넘지 못한 후보의 가상 체결 시험 레시피와 `no-trade` 레시피 쓰기(`recipe from-ranking`, `recipe no-trade`)와 지금까지의 백테스트 명령 전부(`import-days`, `verify-bundle`, `generate-synthetic`, `strategies`). 소스의 `src/Stonk.Backtest.Cli`를 그대로 묶은 것이라 `dotnet run --project src/Stonk.Backtest.Cli --`로 돌리는 것과 명령과 옵션이 같다.

- **.NET 설치가 필요 없다** (자체 포함 단일 실행 파일). 증권사 코드가 들어 있지 않고, 증권사 키를 쓰지도 않는다. 네트워크는 `sync`가 부르는 rclone과 아래의 새 릴리스 확인뿐이다.
- 묶음 안: 최상위 폴더 하나에 `stonk-research`(윈도우는 `stonk-research.exe`)와 `BUILD_INFO`만 있다 (`scripts/package-research.sh`가 허용 목록으로 검사한다).
- 받는 법: 릴리스 페이지에서 내 운영체제의 파일을 받고, `.sha256`(또는 `SHA256SUMS`)과 맞는지 본다. `gh attestation verify <파일> --repo seokhoyoun/stonk`도 된다. 풀어서 실행 파일을 쓰기 편한 곳에 둔다. 윈도우 실행 파일은 서명하지 않아 처음에 SmartScreen 경고가 나올 수 있다.
- 쓰는 법: [data-sync.md의 "연구용 PC: 받고 맞추기"](data-sync.md#연구용-pc-받고-맞추기)(`stonk-research sync`), 그다음 [rule-search.md](rule-search.md)(`stonk-research search`).
- 버전: `stonk-research --version` → `1.2.3+<커밋 SHA>`.
- **새 릴리스 안내**: 시작할 때 `https://api.github.com/repos/seokhoyoun/stonk/releases/latest` 하나를 인증 없이 3초 안에 묻고, 더 새 버전이 있으면 명령이 끝난 뒤 한 줄로 알린다. 스스로 내려받거나 바꾸지 않는다. 실패해도 명령 결과는 달라지지 않는다. 끄기: `--no-update-check`, 환경변수 `STONK_RESEARCH_NO_UPDATE_CHECK=1`, 설정 파일의 `"checkForUpdates": false`.
- 이 도구는 서버의 자동 업데이트(`deploy/linux`)와 무관하다: 서버는 `stonk-worker-*` 파일만 본다.
- CI: `release.yml`의 `package-research` 작업이 풀 리퀘스트마다 두 대상을 모두 게시·묶고, 리눅스 묶음은 리눅스 러너에서, 윈도우 묶음은 윈도우 러너에서 풀어 `--version`을 실행해 본다.

## 버전 확인

- 워커 실행 파일: `./Stonk.Worker --version` → `1.2.3+<커밋 SHA>`. 호스트를 띄우지 않고 바로 끝난다 (설정을 읽지 않고, 증권사에 접속하지 않는다).
- 묶음: `BUILD_INFO`의 `tag=` 줄.
- 실행 중인 워커: 시작 로그 `Stonk TradingHostedService started. Version=1.2.3, Commit=<SHA>, Mode=...`
- 최신 릴리스: `https://api.github.com/repos/seokhoyoun/stonk/releases/latest`의 `tag_name` (프리릴리스 제외).

## 서버가 당겨 갈 때 지켜야 할 것

1. **내 대상 고르기**: `uname -m`이 `x86_64`면 `linux-x64`, `aarch64`면 `linux-arm64`.
2. **버전 비교**: 최신 릴리스의 `tag_name`과 지금 설치된 `BUILD_INFO`의 `tag=`(또는 `--version`)이 같으면 아무것도 하지 않는다.
3. **내려받기**: `https://github.com/seokhoyoun/stonk/releases/download/<tag>/stonk-worker-<tag>-<rid>.tar.gz`와 같은 이름의 `.sha256`.
4. **체크섬 확인**: `sha256sum -c stonk-worker-<tag>-<rid>.tar.gz.sha256`이 실패하면 교체하지 않는다. (가능하면 `gh attestation verify`도.)
5. **설정을 덮어쓰지 않는 배치**: 실행 중인 폴더 위에 풀지 않는다. 버전마다 새 폴더에 풀고, 링크를 바꿔 교체한다.

   ```text
   /opt/stonk/releases/v1.2.3/      # 묶음을 푼 폴더 (버전마다 새로)
   /opt/stonk/current -> releases/v1.2.3
   /etc/stonk/stonk.env             # 비밀값과 서버 설정 (권한 600, 묶음 밖)
   ```

   - 비밀값(`TOSS_CLIENT_ID`, `TOSS_CLIENT_SECRET`)은 묶음 밖의 환경 파일로 넣는다 (systemd라면 `EnvironmentFile=/etc/stonk/stonk.env`, `WorkingDirectory=/opt/stonk/current`).
   - 서버 설정도 환경 파일에 `Risk__MaxDailyLoss=...`처럼 계층형 이름으로 넣는다. 워커는 작업 폴더(콘텐츠 루트)에서 `appsettings.Local.json`도 읽지만, `deploy/linux`의 자동 업데이트 스크립트는 새 버전 폴더에 그 파일을 만들지 않으므로 쓰지 않는다. 묶음에는 그 이름의 파일이 없으므로 풀기가 서버 설정을 덮어쓰는 일은 없다.
   - `DOTNET_ENVIRONMENT`를 `Development`로 두지 않는다 (개발용 설정과 User Secrets를 읽게 된다).
6. **되돌리기**: 직전 버전 폴더를 몇 개 남겨 두고 `current` 링크를 되돌린다.
7. **서버 요구 사항**: glibc 기반 리눅스, ICU(`libicu`), 시간대 데이터(`tzdata`, `Asia/Seoul`).

이 순서를 그대로 하는 자동 업데이트 스크립트(15분마다 확인, 기본은 장중에도 바로 교체하고 원하면 교체 금지 시간을 켤 수 있음, 재시작 뒤 확인과 자동 되돌리기)와 systemd 유닛, 설치 스크립트가 `deploy/linux/`에 있다. 설치와 운영은 [server-setup.md](server-setup.md)를 따른다.
