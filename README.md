# Wallpaper

Windows 바탕화면에 Direct3D 11 움직이는 배경과 데스크톱 위젯을 띄우는 단일 실행파일 앱입니다.

## 주요 기능

- **움직이는 배경 (Direct3D 11)**
  - 24종 HLSL 셰이더 레이어와 16종 기본 장면(JSON + HLSL) 제공, 코드 수정 없이 장면·레이어 추가 가능
  - 다중 모니터 2세트 자동 연동: 메인·좌우 옆 모니터 이어짐, 아래 서브 모니터 이어짐(`continue`) 또는 수면 반사(`mirror`)
  - 프레임 제한(15~144 FPS/주사율), 렌더 해상도, 효과 품질, 창 가림·배터리 시 자동 일시정지
- **바탕화면 위젯**
  - **플립 시계 & 월간 달력**: 24/12시간·초 표시·넘김 애니메이션·색상·주 시작 요일 설정
  - **하드웨어 상태 (내 PC · 리눅스 SSH)**: CPU/GPU · RAM/VRAM · 다운로드/업로드(`bps`~`Gbps`) 3단 시계열 그래프(최근 약 5분 추이), 다중 GPU 색상 막대·다중 선 표시, 2단계 경유 SSH 지원
  - **메모장**: 바탕화면 빈 영역에서 더블클릭해 즉시 여러 줄 편집, 자유 크기 조절·자동 저장
  - **스크립트 위젯 (WPF XAML)**: `widget.json` + `widget.xaml`로 사용자 위젯 제작, 설정값(`params`)과 메모리 전용 실시간 값(`data`) 분리 지원
- **레이아웃 편집 & 바탕화면 통합**
  - 공용 위젯 목록 + 모니터별 위치·배율 저장, 스냅·등간격·여백 정렬 가이드 표시
  - 바탕화면 파일 아이콘 아래 배치, 마우스 클릭 통과(메모 더블클릭 제외), 위젯 간 그림자 겹침 자연 합성
- **로컬 MCP 서버 (18개 도구)**
  - 루프백(`127.0.0.1`) Streamable HTTP + Bearer 토큰 인증
  - AI 클라이언트에서 배경 장면 제작·미리보기·적용, 위젯 생성·수정·배치, 메모 읽기/쓰기, PC 상태 조회, 디스크 저장 없는 실시간 값 갱신(`widget_data`)
- **단일 실행파일 & 수동 업데이트**
  - .NET 10 런타임 포함 단일 `Wallpaper.exe`(x64)로 별도 설치 없이 실행
  - 설정 창 **정보** 탭에서 GitHub Releases 확인 및 SHA-256 검증 자가 업데이트

## 시작하기

### 실행
[Releases](https://github.com/bae4969/Wallpaper/releases)에서 `Wallpaper.exe`를 내려받아 실행합니다. 실행 후 작업 표시줄 트레이 아이콘의 **설정**에서 배경·위젯·성능을 관리할 수 있습니다.

### 소스 빌드
.NET 10 SDK가 설치된 Windows(x64)에서 실행합니다.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Wallpaper\build.ps1
```

빌드 결과물은 `build/Wallpaper.exe`에 생성됩니다.

## 자세한 문서

- [상세 사용법 · 설정 · MCP 도구 안내](Wallpaper/README.md)
- [배경 장면 · HLSL 레이어 · XAML 위젯 작성 안내](Wallpaper/Wallpapers/AUTHORING.md)
