# Build Manager permanent content deployment fix

Based on the uploaded `BuildManager.Layout(8).targets` and the earlier `BuildManager.Layout.ContentFix.targets`.

- Retains existing assembly, XNA patching, and Content tree deployment.
- Adds `BuildManagerDeployLooseXnbTrees` after Build to discover `.xnb` under root-level sibling directories such as `MiniGame1` and `MiniGame2`.
- Deploys `MiniGame1/enn1.xnb` to `Content/MiniGame1/enn1.xnb` and `MiniGame2/enn1.xnb` to `Content/MiniGame2/enn1.xnb` without overwriting one with the other.
- Excludes `Content`, build outputs and common generated folders. Does not modify game `.csproj` files.
- Default on; disable per build using `-p:BuildManagerDeployLooseXnb=false`.

Install: preview with `powershell -File .\Install-BuildManager-PermanentContent.ps1 -WhatIf`, then rerun without `-WhatIf`. It backs up and replaces all scripts/BuildManager.Layout.targets copies found under the repo root. Stop Build Manager before installing; rebuild or relaunch it afterwards if it bundles scripts into its output.

Important: This is a safe fallback for XNB files, not a general code-aware path mapper. It does not relocate non-XNB resources from outside Content. If a game deliberately needs root-level XNB paths, the normal project copy rules should still provide those, and the additional Content copy can be disabled per build.
