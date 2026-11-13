RoundLine Playground — Export Studio patch

Copy both .cs files in ShaderDemo.Browser/ into:
C:\source\Indie-Games-Core\tools\FnaShaderDemo\ShaderDemo.Browser\

Changes:
- Export Studio window with FPS, size, PNG/GIF/MP4, folder, progress and cancellation.
- Detect FFmpeg, choose ffmpeg.exe, or install using winget after confirmation.
- Render frames with UI dispatcher yielding and background PNG encoding.
- Hold/Fade +/- steppers, updating selected cue timing.
- Scene files displays saved-file status and location.
- Preserves cue preview and canvas-fit behaviour.

Requires Windows, WPF and .NET 10 (existing Browser project).
Build on Windows with dotnet build ShaderDemo.Browser.csproj.
No recovered FXB execution is enabled.
