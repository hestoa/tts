# TTS

CS2 ModSharp 플러그인. `!tts <문장>`과 `!yt <유튜브 주소>`를 보이스 채널로 재생한다.

- 명령어, 콘바, API : [정리.md](정리.md)
- 빌드 : `dotnet build TTS.csproj -c Release` (.NET 10)
- 필요 : ModSharp, 그리고 `sharp/modules/TTS/bin`에 yt-dlp, ffmpeg, deno
- 라이선스 : [AGPL-3.0-or-later](LICENSE). `EdgeTtsClient.cs`, `EdgeTtsDrm.cs`는 [edge-tts](https://github.com/rany2/edge-tts)(LGPL-3.0)를 옮긴 코드
