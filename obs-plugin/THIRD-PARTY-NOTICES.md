# Third-party components

- OBS Studio APIs and headers: OBS Project, GPL-2.0-or-later. https://github.com/obsproject/obs-studio
- Qt: The Qt Company and contributors. The plugin dynamically uses the Qt libraries distributed with OBS; no Qt runtime is included in this ZIP. https://www.qt.io/licensing/
- .NET runtime and libraries: Microsoft and .NET contributors, MIT and the notices in the .NET runtime distribution. NativeAOT statically links runtime components into `titler-engine.dll`. https://github.com/dotnet/runtime/blob/main/LICENSE.TXT and https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT
- System.Security.Cryptography.ProtectedData: Microsoft, MIT. https://www.nuget.org/packages/System.Security.Cryptography.ProtectedData

The automation core and its regression tests were copied from the local TwitchAutoTitler companion working tree on 24 September 2026. The plugin's source-generated serializers, native bridge and OBS provider are maintained independently here.

Build-only dependencies (not shipped in the plugin): Microsoft Visual C++ tools and Windows SDK, CMake, Ninja, .NET SDK, OBS headers and Qt development files. Their upstream licenses apply.
