Startup Object Repair - Build Manager integration

1. Back up existing IndieGames.BuildManager/RepairCenterWindow.cs and MainWindow.xaml.cs.
2. Replace those files with the two included C# files.
3. Copy both .ps1 files into IndieGames.BuildManager/scripts/.
4. Ensure the csproj publishes scripts/**/*.ps1 (and scripts are copied to output).
5. Publish and deploy Build Manager.
6. Select Murder Miners -> Repair Center -> Project & SDK -> Startup Object Repair -> Preview Selected, then Apply Repairs.

The new fixer is suggested for CS1558 build errors. It runs via a PowerShell function adapter, preserving the existing Repair Center dispatch and -WhatIf behavior. It uses AppContext.BaseDirectory/scripts for portable resolution.

Note: The PowerShell script uses a conservative regex-based entry-point scan. Review the preview; it skips ambiguous Main candidates.
