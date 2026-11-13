Audio colour enhancement

1. Back up and replace IndieGames.BuildManager\MainWindow.xaml.cs with this file.
2. Back up and replace C:\PycharmProjects\x360-game-manager\src\scripts\Convert-XnbAudio.ps1.
3. Rebuild and deploy Build Manager with bm.ps1.

Console colours are applied by Build Manager (not by PowerShell host colour codes).
The script ensures its report directory exists before Export-Csv.
These files have not been compiled or run in Windows in this environment.
