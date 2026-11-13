"""Install the comparison command and wire it into Build Manager's Recover action."""
import argparse
import hashlib
from pathlib import Path
import re
import shutil

CLI_MARKER = "if (args.Length > 0 && args[0] == \"--compare-hlsl\")"
SERVICE_MARKER = 'Path.Combine(outputRoot, "xbox-hlsl-comparison")'
HOOK = '''        if (scanEntries.Any(e => e.Kind == "UnsupportedXboxEffect"))
        {
            string toolsDirectory = Path.GetFullPath(Path.Combine(
                Path.GetDirectoryName(decompilerProject)!, ".."));
            string nativeInput = Path.Combine(outputRoot, "xbox-native-inspection");
            if (Directory.Exists(nativeInput))
            {
                int comparisonExit = await ProcessRunner.RunAsync("dotnet",
                    [decompilerDll, "--compare-hlsl", nativeInput,
                        Path.Combine(outputRoot, "xbox-hlsl-comparison"), toolsDirectory],
                    Path.GetDirectoryName(decompilerProject)!, line => log(line), token);
                if (comparisonExit != 0)
                    log($"[HLSL] Comparison exited with code {comparisonExit}.");
            }
        }

'''


def patch_program(text):
    if CLI_MARKER in text:
        return text
    # Insert the new command before the first existing top-level CLI dispatch.
    match = re.search(r"(?m)^if \(args\.Length", text)
    if not match:
        raise ValueError("Could not find top-level argument dispatch in Program.cs")
    command = CLI_MARKER + '''
{
    try { return await ExternalHlslComparison.RunAsync(args); }
    catch (System.Exception ex)
    {
        System.Console.Error.WriteLine("[HLSL] " + ex.GetBaseException().Message);
        return 2;
    }
}

'''
    return text[:match.start()] + command + text[match.start():]


def patch_recovery(text):
    if SERVICE_MARKER in text:
        return text
    # Keep the built-in audit intact. Run the external pass before the Windows-only early return.
    matches = list(re.finditer(
        r"(?m)^        await WriteShaderReadinessAsync\(content, outputRoot, scanEntries, log, token\);",
        text,
    ))
    if len(matches) != 1:
        raise ValueError("Expected one WriteShaderReadinessAsync call in ShaderRecovery.cs")
    index = matches[0].start()
    return text[:index] + HOOK + text[index:]


def patch_project(text):
    if 'Include="ExternalHlslComparison.cs"' in text:
        return text
    position = text.rfind("</Project>")
    if position < 0:
        raise ValueError("Could not find closing Project element")
    # Explicitly include the helper whether or not SDK compile globs are enabled.
    item_group = """  <ItemGroup>
    <Compile Remove="ExternalHlslComparison.cs" />
    <Compile Include="ExternalHlslComparison.cs" />
  </ItemGroup>
"""
    return text[:position] + item_group + text[position:]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path, help="Indie-Games-Core source directory")
    parser.add_argument("--apply", action="store_true", help="Write changes after verifying both file layouts")
    args = parser.parse_args()
    tool = args.root / "tools" / "XnaEffectDecompiler"
    program = tool / "Program.cs"
    project = tool / "XnaEffectDecompiler.csproj"
    service = args.root / "IndieGames.BuildManager" / "Services" / "ShaderRecovery.cs"
    helper = tool / "ExternalHlslComparison.cs"
    helper_data = Path(__file__).with_name(helper.name).read_bytes()
    installed = helper.read_bytes() if helper.exists() else None
    if installed is not None and installed != helper_data:
        normalized = installed.decode("utf-8-sig").replace("\r\n", "\n").encode("utf-8")
        if hashlib.sha256(normalized).hexdigest() != "0cbd9ffaaef98170ea6a8ffafe1a067f0ab7ef700c9658c68671ddd704b8e206":
            parser.error(f"Existing helper differs from the previous release: {helper}")
    changes = []
    for path, patch in [(program, patch_program), (project, patch_project), (service, patch_recovery)]:
        original = path.read_bytes()
        bom = original.startswith(b"\xef\xbb\xbf")
        text = original.decode("utf-8-sig")
        newline = "\r\n" if "\r\n" in text else "\n"
        updated = patch(text.replace("\r\n", "\n")).replace("\n", newline)
        data = updated.encode("utf-8-sig" if bom else "utf-8")
        if data != original:
            changes.append((path, data))
    if installed != helper_data:
        changes.append((helper, helper_data))
    for path, data in changes:
        print(("Writing " if args.apply else "Would write ") + str(path))
        if args.apply:
            backup = path.with_name(path.name + ".hlsl-comparison.bak")
            if path.exists() and not backup.exists():
                shutil.copy2(path, backup)
            temporary = path.with_name(path.name + ".hlsl-comparison.tmp")
            temporary.write_bytes(data)
            temporary.replace(path)
    if not changes:
        print("Comparison integration already installed.")


if __name__ == "__main__":
    main()
