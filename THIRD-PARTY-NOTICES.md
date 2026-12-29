# DK-VM-Manager 0.2.0 r4 · 제삼자 구성요소

대상은 Windows x64, 자체 포함 빌드 0.2.0이다. 사용자의 VM 이미지, VMware 프로그램 및 인증 정보는 배포하지 않는다. 이 문서는 제삼자 구성요소에만 적용하며 DK-VM-Manager 자체의 이용허락 조건을 정하지 않는다.

|구성요소|버전|저작권·라이선스|포함 고지 폴더|
|---|---|---|---|
|[ModelContextProtocol.Core](https://www.nuget.org/packages/ModelContextProtocol.Core/2.5.0)|2.5.0|© Model Context Protocol a Series of LF Projects, LLC. 패키지 Apache-2.0, 원본에 잔존 MIT 고지 병기|notices/SDK/MCP|
|[Microsoft.Extensions.AI.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.AI.Abstractions/11.1.0)|11.1.0|© Microsoft Corporation. All rights reserved. MIT|notices/SDK/Extensions|
|[Microsoft.Extensions.Logging.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.Logging.Abstractions/11.0.1), [Microsoft.Extensions.DependencyInjection.Abstractions](https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection.Abstractions/11.0.1), [System.Diagnostics.DiagnosticSource](https://www.nuget.org/packages/System.Diagnostics.DiagnosticSource/11.0.1)|11.0.1|© Microsoft Corporation. All rights reserved. MIT|notices/SDK/RuntimePackages|
|[Microsoft.NETCore.App.Runtime.win-x64](https://www.nuget.org/packages/Microsoft.NETCore.App.Runtime.win-x64/10.0.15)|10.0.15|© Microsoft Corporation. All rights reserved. MIT 및 동봉 고지|notices/Dotnet/Runtime-*|
|[Microsoft.WindowsDesktop.App.Runtime.win-x64](https://www.nuget.org/packages/Microsoft.WindowsDesktop.App.Runtime.win-x64/10.0.15)|10.0.15|© Microsoft Corporation. All rights reserved. MIT 및 동봉 고지|notices/Dotnet/Desktop-*, wpf-*, winforms-*|

2026-12-28 확인. SDK 패키지의 원본 라이선스와 관련 고지를 각 폴더에 동봉한다. 변경 또는 소스 포팅 없이 NuGet 바이너리를 사용한다. VMware 연동은 사용자가 별도로 설치한 Workstation의 도구를 호출한다. vmware-mcp 소스나 바이너리를 사용하지 않았다.

.NET 라이선스와 런타임 고지는 설치된 두 공식 런타임 팩에서 가져왔다. Windows Desktop 패키지에 없는 WPF와 WinForms 고지는 해당 nuspec이 지정한 [dotnet/dotnet 커밋](https://github.com/dotnet/dotnet/tree/8e0f8ed2312954727f8919d7d1c2f78b483b4ee7/src)에서 확인했다. 각 원문의 Git blob은 c2ce2452c1dd7ff03eb862e1d8cd8f6117cee05b와 d8d1743824a0ab5bdc7d45623ebee5e71cf59da1이다. 실행 파일과 네이티브 구성요소의 전체 목록은 같은 폴더의 SHA256SUMS.txt 및 두 deps.json에 포함된다.
