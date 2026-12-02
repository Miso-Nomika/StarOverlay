# 플러그인 만들기

`StarOverlay.HelloPlugin/`은 가장 작은 예제입니다. 창에 글 한 줄(현재 시각 또는 "안녕하세요")과 설정 토글 하나("시각 표시")만 있습니다.
배포하는 플러그인 8개의 소스는 `plugins/`에 있습니다(이들은 내부 어셈블리도 쓰므로, 직접 만들 때는 이 예제처럼 `StarOverlay.Framework`만 참조하세요).

## 준비물

- .NET 9 SDK (플러그인은 `net9.0` 클래스 라이브러리)
- Star Overlay가 설치된 PC (참조할 `StarOverlay.Framework.dll`이 설치 폴더에 있음)

## 프로젝트 만들기

```
dotnet new classlib -n MyPlugin -f net9.0
```

csproj에 Framework DLL을 참조합니다. `Private=false`로 두어 빌드 결과에 복사되지 않게 합니다(게임 쪽 서비스가 자기 것을 씁니다).

```xml
<ItemGroup>
  <Reference Include="StarOverlay.Framework">
    <HintPath>$(LOCALAPPDATA)\StarOverlay\app\<빌드 id>\host\StarOverlay.Framework.dll</HintPath>
    <Private>false</Private>
  </Reference>
</ItemGroup>
```

`<빌드 id>`는 `%LOCALAPPDATA%\StarOverlay\app\` 아래 폴더 이름입니다(설치·업데이트마다 새로 생기므로 가장 최근 것). 저장소 안에서는 예제처럼 `src\StarOverlay.Framework` 프로젝트를 참조하면 됩니다.

클래스 하나가 `IPlugin`을 구현하면 됩니다: `Info`(ID·이름·버전), `Load`(창·설정 등록), `Unload`(정리).

## 만들 수 있는 것

- 창(`context.Ui`): 라벨 `AddLabel`, 목록 `AddList`, 미터 `AddMeter`, 아이콘 `AddIcons`, 채팅 `AddChat`, 편집기 `AddEditor`, 증감 줄 `AddStepper`, 전투 기록 `AddEncounterLog`. 처음 크기는 `SetDefaultSize`(화면 대비 0~1)
- 설정 항목(`context.Controls`): 토글 `AddToggle`, 글·숫자 `AddText`, 선택 `AddChoice`, 묶음 `AddGroup`, 버튼 `AddButton` 등. 값은 `context.Settings.Get/Set`
- 게임 데이터 읽기: 전투 `LiveCombat`, 채팅 `LiveChat`, 버프 `BuffBook`, 아이템 `ItemBook`, 스킬 `SkillBook`, 직업 색 `ProfessionColors`, 이매진 `ImagineCatalog`, 세부직업 `SpecBook` 등

- 게임 조작(`context.Game`): `await context.Game.RunLua("return tostring(1 + 1)")`은 게임 안 Lua에서 코드를 실행하고 돌려준 값을 글자로 받습니다(아무것도 돌려주지 않으면 빈 글자). `await context.Game.Run("preset.apply", "mind:2")`처럼 이름 붙은 조작도 부를 수 있습니다: `preset.apply`(`mind:<번호>`/`char:<번호>` 프리셋 적용), `party.accept`·`party.reject`(가입 신청 ID), `map.open-position`(`<채널>|<메시지 ID>|<몇 번째 위치>`, 채팅의 위치 공유를 지도에서 엶). 결과는 `GameResult(Ok, Result)`이며 예외를 던지지 않습니다. 게임 미연결·Lua 준비 전·5초 시간 초과·알 수 없는 이름·Lua 오류는 `Ok = false`와 이유로 돌아오고, 플러그인을 끄면 기다리던 요청은 "취소됨"으로 끝납니다. 스킬 누르기·대상 바꾸기는 공개하지 않습니다.

## 넣기와 켜기

1. `dotnet build -c Release`로 빌드합니다.
2. 앱의 플러그인 화면에서 "보관함에 추가"로 빌드된 `.dll`을 고른 뒤 "활성화"합니다.
   직접 넣으려면 `%LOCALAPPDATA%\StarOverlay\mods\bpsr\plugins\<플러그인 ID>\`에 `.dll`(그리고 쓰는 경우 `assets\` 폴더)을 복사합니다. 폴더 이름은 `Info`의 ID와 같게 합니다.
3. 게임 안 시스템 창에서 켜고 끕니다. 설정값은 `%LOCALAPPDATA%\StarOverlay\mods\bpsr\config\<플러그인 ID>.json`에 저장됩니다.
